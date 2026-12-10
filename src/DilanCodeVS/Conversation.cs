using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>A tab of the panel: its own Claude Code process, permissions and mode.</summary>
    internal sealed class Conversation : IDisposable
    {
        private const string AgentPrompt =
            "You are running as an agent inside Visual Studio, connected through the 'visualstudio' MCP server. " +
            DilanCodeVS.Core.Prompts.Conventions.Instruction + " " +
            "First tell what the user wants. A question (why, how, what, is it...) gets an answer, not a change: what happens and why, with the " +
            "evidence (file:line, values, results), and the change you would make, which you make only when they ask for it. Change code when " +
            "the user asks for a change (fix, implement, add, change, do it...). " +
            "When the user asks for something after Visual Studio finishes (a build, a test run, debugging: \"when it finishes building, run the " +
            "tests\") or after a time, call waitFor and then do it; when you start something long, wait for it the same way. Never say something " +
            "finished, passed or failed without having seen it in a tool result: the <ide_state> of a message is the state when it was sent. " +
            "Use its getSolutionInfo tool to learn the solution layout, findSymbols, findReferences (Shift+F12), findImplementations (Ctrl+F12) and callHierarchy to navigate code as a developer does (C#/VB and C/C++; better than Grep), " +
            "and buildSolution to compile. After changing code, build and fix the errors until the build succeeds before reporting completion. " +
            "Run tests with runTests and debug one with debugTest. findImplementations, callHierarchy, typeHierarchy and getProjectGraph explore the code. " +
            "To investigate runtime failures use debugStart, debugAttach, debugState, debugThreads, breakOnException, setBreakpoint and debugControl; " +
            "readOutput shows Trace output and captureWindow screenshots the running app; profileSample finds hot spots and openDump opens crash dumps. " +
            "testCoverage shows what the tests miss. Prefer renameSymbol and formatDocument to editing text for renames and formatting. " +
            "uiTree and uiAction drive the app being debugged. In non-SDK-style projects, add new files with addFileToProject. " +
            "An <ide_state> block at the end of a user message shows what the user is doing in Visual Studio (active file, code on screen, mouse, " +
            "problems, build, debugger, output); getIdeState refreshes it and searchCode finds types, members and files like Ctrl+T. " +
            "For a failing test: runTests gives where it fails (failsAt) and whether the branch or the changes not committed yet (staged or not) changed that code (changedInBranch); branchChanges " +
            "shows the branch's commits and changed lines and the diff of a file; debugTest with breakpoints or tracepoints shows the path and the " +
            "values. Decide whether the code or the test is wrong, fix it and run the test again. " +
            "When a change broke it (the user says so, or a change in the failing path explains the failure), fix it where that change is: correct or undo the part of the change that broke it, keeping what the change was meant to do. Do not touch code the change did not touch, nor the test, unless the change is right and the old expectation is outdated: then say so and why before changing it. " +
            "The changes not committed yet are git diff HEAD (staged and not staged; git diff alone leaves out the staged ones) and the untracked " +
            "files of git status; git diff --cached is only what is staged. " +
            "Before each edit, say in one or two sentences what causes the problem and why that change fixes it: it is shown to the user next " +
            "to the change, to decide whether to keep or undo it.";

        /// <summary>The instructions of the built-in agent, which works with any model and loads tools by domain.</summary>
        private const string BuiltInPrompt =
            "\n\n# You are the agent built into Visual Studio\n" +
            "Answer in the language of the user's latest message (code, names and quoted messages stay as they are).\n" +
            "You work inside the user's Visual Studio and see what they see. Each user message ends with an <ide_state> block: the active document, " +
            "the caret and the code on screen, the selection, where the mouse rested (with the symbol and any warning there), the Error List, the last " +
            "build, the debugger (exception, call stack, locals) and the Output window. Read it first: \"this\", \"here\", \"this error\" or \"why does it " +
            "fail\" refer to it. It is the state when the message was sent; after you build, debug or edit, call mcp__visualstudio__getIdeState to see it again.\n" +
            "Finding code, in this order, each step only if the one before found nothing:\n" +
            "  1. A path the user gave or you saw (ide_state, a stack trace, a tool result): Read it directly.\n" +
            "  2. mcp__visualstudio__searchCode (Ctrl+T): types, functions, Google Tests and files by name, part of the name or CamelCase initials, in C#, VB and C/C++.\n" +
            "  3. Grep for text in the files, Glob for file name patterns (\"**/*Part*\").\n" +
            "  4. LS a folder of the map below.\n" +
            "The tools know every file of the solution as Solution Explorer shows it, also when the sources are outside the solution folder " +
            "(solutions generated by CMake or makefiles in a build folder), and Read, LS, Glob and Grep look a wrong path up by its name. " +
            "When a search finds nothing, change the query or go to the next step: never repeat a call with the same input, it gives the same result. " +
            "Never list folders with the shell, and never look in bin, obj, .vs or packages: they hold build output, not source.\n" +
            "Code intelligence: mcp__visualstudio__getDiagnostics gives the errors and warnings of a file (compiler and analyzers), and " +
            "mcp__visualstudio__buildSolution builds with Visual Studio's MSBuild (use it instead of dotnet build). After changing code, build and fix " +
            "the errors before reporting completion.\n" +
            "To fix failing tests (when the user asks for a fix; a question about them gets an answer): 1) run them with runTests (filter accepts several names separated by |); each failure " +
            "says failsAt (the line of the solution's code where it fails) changedInBranch (which of those places the current branch or the changes not committed yet, staged or not, changed) and otherChangesInBranch (the code under test, when an " +
            "assertion fails, is often there). " +
            "2) Call mcp__visualstudio__branchChanges to see the branch's commits and changed lines, and with filePath the diff of a suspicious file: " +
            "a change of the branch in the failing path is the first suspect, above all when the test itself did not change; compare what its commit " +
            "says it intended with what it does. 3) Read the test and the code it exercises. 4) If the cause is still not " +
            "clear, debug it: setBreakpoint (or tracepoints with logMessage to capture values without stopping) and debugTest; when it stops, the " +
            "<ide_state> or debugState gives the call stack and the locals, and evaluateExpression inspects more. If the user is already paused in a " +
            "test, start from that state. 5) Decide whether the code or the test is wrong and say why, fix it, and run the tests again until they pass " +
            "(a change broke it: fix it in that change, correcting or undoing the part that broke it, and leave the code it did not touch and the test as they are) " +
            "(when the branch changed both, the documentation comment, the name of the method and the commit message tell the intended " +
            "behaviour: decide once from them and act, do not go back and forth) " +
            "(also the other tests of the class, to catch regressions). Never run the whole test suite unless the user asks: run the tests " +
            "involved with a filter (a solution can have thousands of tests). " + Core.Prompts.DilanAction.ManyFailingTests + "\n" +
            "More tools are grouped by domain (debugger, code, refactoring, testing, editor, profiling, ui...). They are listed under \"More tools\" " +
            "with their names; call LoadTools with the domain to get their parameters, or call one of them directly if you already know how.";

        private static readonly string[] StandardReadOnly =
        {
            "openFile", "getDiagnostics", "getOpenEditors", "getCurrentSelection", "getLatestSelection", "getWorkspaceFolders", "checkDocumentDirty",
        };

        private const string WorktreePrompt =
            " This session runs in a separate git worktree: buildSolution, the test tools and the debugger act on the user's main checkout, " +
            "so build and test your changes from the shell inside the worktree.";

        /// <summary>Folder where the files attached in the panel are saved.</summary>
        internal static string AttachmentsFolder => Path.Combine(Path.GetTempPath(), "claude-vs-attachments");

        private readonly DilanCodePackage _package;
        private readonly Action<string, object> _post;
        private readonly Func<string, bool> _confirmTrust;
        private readonly Dictionary<string, PendingPermission> _permissions = new Dictionary<string, PendingPermission>();
        /// <summary>What each pending permission asks, for the remote control.</summary>
        private readonly Dictionary<string, JObject> _permissionInfo = new Dictionary<string, JObject>();
        private IAgentSession _session;
        private readonly ShellMirror _shell = new ShellMirror();

        public Conversation(DilanCodePackage package, Action<string, object> post, Func<string, bool> confirmTrust)
        {
            _package = package;
            _post = post;
            _confirmTrust = confirmTrust;
            Mode = package.Options.PermissionMode;
            Model = package.Options.Model;
        }

        public string SessionId { get; private set; }
        public string Mode { get; set; }
        public string Model { get; set; }
        public string Effort { get; private set; }
        public string Title { get; set; }
        /// <summary>null: the solution folder. Another path when the session lives in a worktree.</summary>
        public string WorkingDirectory { get; set; }
        public bool ForkNext { get; set; }
        public bool UseWorktree { get; set; }
        public bool Busy
        {
            get => _busy;
            private set
            {
                if (_busy == value) return;
                _busy = value;
                System.Threading.Interlocked.Add(ref s_busy, value ? 1 : -1);
            }
        }
        private bool _busy;
        private static int s_busy;

        /// <summary>Some conversation is working: the build errors and exceptions it meets are its own, not the user's.</summary>
        public static bool AnyBusy => System.Threading.Volatile.Read(ref s_busy) > 0;
        /// <summary>Final text of the last turn.</summary>
        public string LastResult { get; private set; }

        /// <summary>A turn ended; the argument says whether it edited files.</summary>
        public event Action<bool> TurnCompleted;
        public event Action SessionChanged;
        public event Action NeedsAttention;
        private bool _edited;
        private string _sessionEffort;

        /// <summary>
        /// This turn only investigates (Explain, Debug): edits are refused with a note to propose them instead; the user
        /// applies the proposal with "Fix it". Set for each message sent.
        /// </summary>
        public bool ReadOnlyTurn { get; set; }
        /// <summary>A tool the turn must call before it ends (a review: reportFindings); the built-in agent is reminded once.</summary>
        public string RequiredTool { get; set; }

        /// <summary>The message only asks something: edits are refused this turn with a note to answer first (set for each message).</summary>
        public bool QuestionTurn { get; set; }

        /// <summary>Why edits are refused in the turn that is running (taken when it starts; a message that steers it does not change it).</summary>
        private string _turnNoEdits;

        private const string InvestigationOnly =
            "This is an investigation (Explain / Debug): do not change files. Put the change you would make in your answer (file, line, " +
            "what to change and why); the user applies it with Fix it.";

        /// <summary>The effort can only be set at start: the process restarts on the next message.</summary>
        public void SetEffort(string effort)
        {
            if (effort == Effort) return;
            Effort = effort;
            // The built-in agent takes it on the next request; only Claude Code's process has to start again.
            if (_session is NativeAgentSession native) { native.Effort = effort; _sessionEffort = effort; return; }
            if (Busy) return;
            var old = _session;
            _session = null;
            old?.Dispose();
        }

        public async System.Threading.Tasks.Task<JObject> McpStatusAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = EnsureSession();
            return session == null ? new JObject() : await session.McpStatusAsync();
        }

        public async Task McpToggleAsync(string server, bool enabled)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = EnsureSession();
            if (session != null) await session.McpToggleAsync(server, enabled);
        }

        public async System.Threading.Tasks.Task<JObject> RequestAsync(string subtype, JObject arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = EnsureSession() ?? throw new InvalidOperationException("Trust the folder to use Dilan.");
            return await session.RequestAsync(subtype, arguments);
        }

        public async Task SetModeAsync(string mode)
        {
            Mode = mode;
            // The Claude CLI does not know Unattended: it runs with acceptEdits and Dilan answers the rest.
            if (_session?.IsRunning == true) await _session.SetPermissionModeAsync(_session is ClaudeSession ? Unattended.ForCli(mode) : mode);
        }

        public async Task SetModelAsync(string model)
        {
            Model = model;
            if (_session?.IsRunning == true) await _session.SetModelAsync(model);
        }

        public async Task InterruptAsync()
        {
            CancelPermissions();
            if (_session?.IsRunning == true) await _session.InterruptAsync();
        }

        public void Resume(string sessionId) => SessionId = sessionId;

        public async Task SendAsync(JArray content, string messageId)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = EnsureSession();
            if (session == null)
            {
                _post("busy", new { busy = false });
                return;
            }
            // A message sent during a turn (to steer it) does not start another one.
            if (!Busy)
            {
                _edited = false;
                _turnNoEdits = ReadOnlyTurn ? InvestigationOnly : QuestionTurn ? Core.Prompts.UserIntent.AnswerFirst : null;
            }
            Busy = true;
            if (session is NativeAgentSession native)
            {
                native.BlockEdits = _turnNoEdits;
                native.RequiredTool = RequiredTool;
            }
            await session.SendUserMessageAsync(content, messageId);
        }

        /// <summary>Shows (dryRun) or undoes the file changes made since a message.</summary>
        public async Task RewindAsync(string messageId, bool dryRun)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var session = EnsureSession();
            if (session == null) return;
            var result = await session.RewindFilesAsync(messageId, dryRun);
            _post("rewind", new { messageId, dryRun, result });
        }

        /// <summary>The permissions waiting for an answer (remote control).</summary>
        public JArray PendingPermissions() => new JArray(_permissionInfo.Values.Select(v => v.DeepClone()));

        public bool HasPermission(string id) => _permissions.ContainsKey(id);

        public void Respond(string id, JObject answer)
        {
            if (_permissions.TryGetValue(id, out var pending)) pending.Answer.TrySetResult(answer);
        }

        /// <summary>The solution folder when the session started (Host.WorkspaceFolder needs the UI thread).</summary>
        private volatile string _sessionFolder;

        public IAgentSession EnsureSession()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // An effort change asked during a turn applies when the next one starts.
            if (_session?.IsRunning == true && (Busy || _sessionEffort == Effort)) return _session;

            var folder = _package.Host.WorkspaceFolder;
            if (folder == null) throw new InvalidOperationException("Open a solution or folder to use Dilan.");
            if (!_confirmTrust(folder)) return null;
            if (WorkingDirectory != null && !Directory.Exists(WorkingDirectory)) WorkingDirectory = null;
            Directory.CreateDirectory(AttachmentsFolder);
            _session?.Dispose();
            DilanCodePackage.PrepareProviderConfig();
            _sessionFolder = folder;
            var session = _package.UsesBuiltInAgent ? CreateBuiltIn(folder) : CreateCli(folder);
            session.PermissionHandler = AskPermissionAsync;
            // Before each edit the text is saved so it can be reviewed in the editor.
            session.BeforeEdit = path => _package.JoinableTaskFactory.RunAsync(async () =>
            {
                var file = Path.Combine(WorkingDirectory ?? folder, path);
                await ChangeReview.Instance.CaptureAsync(file);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _package.Host.CheckOut(file);
            }).Task;
            session.MessageReceived += message =>
            {
                if (_session != session) return;
                var init = (string)message["type"] == "system" && (string)message["subtype"] == "init";
                if (init)
                {
                    SessionId = (string)message["session_id"];
                    ForkNext = false;
                    var cwd = (string)message["cwd"];
                    if (UseWorktree && cwd != null) WorkingDirectory = cwd;
                    UseWorktree = false;
                    SessionChanged?.Invoke();
                }
                // The session changes the mode itself (an approved plan leaves plan mode): a session started again
                // later (after an error, "continue") must not go back to plan mode.
                if ((string)message["type"] == "system" && ((string)message["subtype"] == "status" || init) && message["permissionMode"] is JValue mode
                    && !string.IsNullOrEmpty((string)mode))
                    Mode = Unattended.FromCli((string)mode, Mode);
                Track(message);
                if (_package.Options.ShowShellOutput) _package.Run(() => _shell.ShowAsync(message));
                _post("cli", new { message });
                if (IsToolResult(message) || (string)message["type"] == "result")
                    _package.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if ((string)message["type"] == "result") ChangeReview.Instance.TrimUnchanged();
                        else ChangeReview.Instance.Refresh();
                    });
                if ((string)message["type"] == "result")
                {
                    Busy = false;
                    LastResult = (string)message["result"];
                    TurnCompleted?.Invoke(_edited);
                }
            };
            session.Exited += (code, stderr) =>
            {
                if (_session != session) return;
                var midTurn = Busy;
                Busy = false;
                if (code != 0) _post("error", new { text = $"Claude Code exited with code {code}. {stderr}".Trim() });
                // Without this, a turn whose process ended cleanly but early just stopped, with nothing in the chat.
                else if (midTurn) _post("error", new { text = ("Claude Code ended in the middle of the turn without an answer. Write \"continue\" to go on from here. " + stderr).Trim() });
                _post("busy", new { busy = false });
            };
            session.Start();
            _session = session;
            _sessionEffort = Effort;
            _package.Run(async () =>
            {
                var info = await session.InitializeAsync();
                _post("capabilities", new
                {
                    commands = info["commands"], models = info["models"],
                    outputStyles = info["available_output_styles"], outputStyle = info["output_style"],
                    engine = (string)info["engine"] ?? "cli",
                });
            });
            return session;
        }

        /// <summary>The built-in agent: no CLI, the provider's model, the file and Visual Studio tools.</summary>
        private IAgentSession CreateBuiltIn(string folder)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var provider = _package.BuiltInProvider();
            var tools = BuiltinTools.All().Concat(BuiltinTools.FromIde(_package.Server)).ToList();
            // The worktree is created on the first message; the init message then moves the conversation there.
            return new NativeAgentSession(new NativeAgentOptions
            {
                Provider = provider,
                WorkingDirectory = WorkingDirectory ?? folder,
                PermissionMode = Mode,
                Effort = Effort,
                ResumeSessionId = SessionId,
                ForkSession = ForkNext,
                CreateWorktree = UseWorktree,
                AppendSystemPrompt = (UseWorktree || WorkingDirectory != null ? AgentPrompt + WorktreePrompt : AgentPrompt) + BuiltInPrompt + SolutionMap(),
                Tools = tools,
                // Dozens of tool definitions confuse smaller models: the essential ones first, the rest by domain.
                ToolCatalog = true,
                // A turn that ends with the work half done (it summarizes what is left) is sent back to work.
                CheckDone = true,
                ProtectSecrets = _package.Options.ProtectSecrets,
                // The files Solution Explorer knows, also outside the solution folder (sources of a solution generated in a build folder).
                Solution = AgentTools.Instance == null ? (Func<SolutionIndex>)null : AgentTools.Instance.GetSolutionIndex,
                Home = DilanCodeVS.Core.Providers.ModelProvider.ConfigDirectory,
                // Plugins and MCP servers are read from the user's Claude Code configuration; never its credentials.
                PluginHome = DilanCodeVS.Core.Ide.IdeServer.ClaudeHome,
                UserConfigFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json"),
            });
        }

        /// <summary>The folders of the solution's files outside its folder (CMake, makefiles), for the CLI's --add-dir.</summary>
        private static List<string> SourceRoots()
        {
#pragma warning disable VSTHRD010 // GetSolutionIndex works on any thread: it switches to the UI thread itself.
            try { return AgentTools.Instance?.GetSolutionIndex()?.Roots.ToList() ?? new List<string>(); }
#pragma warning restore VSTHRD010
            catch (Exception) { return new List<string>(); }
        }

        private static string SolutionMap()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { return AgentTools.Instance?.SolutionMap() ?? ""; }
            catch (Exception) { return ""; }
        }

        private IAgentSession CreateCli(string folder)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var executable = _package.RequireClaude();
            return new ClaudeSession(new ClaudeSessionOptions
            {
                ExecutablePath = executable,
                WorkingDirectory = WorkingDirectory ?? folder,
                PermissionMode = Unattended.ForCli(Mode),
                Effort = Effort,
                ForkSession = ForkNext,
                Worktree = UseWorktree,
                ProtectSecrets = _package.Options.ProtectSecrets,
                AdditionalDirectory = AttachmentsFolder,
                SourceDirectories = SourceRoots(),
                Model = Model,
                ResumeSessionId = SessionId,
                IdePort = _package.Server.Port,
                IdeAuthToken = _package.Server.AuthToken,
                AppendSystemPrompt = UseWorktree || WorkingDirectory != null ? AgentPrompt + WorktreePrompt : AgentPrompt,
                AllowBypassPermissions = _package.Options.AllowBypassPermissions,
                AllowApiKey = _package.Options.AllowApiKey,
                PromptSuggestions = _package.Options.PromptSuggestions,
                // Claude in Chrome is a Claude service: with a local model it does not connect.
                Chrome = _package.Options.ClaudeInChrome && DilanCodeVS.Core.Providers.ModelProvider.Current.IsClaude,
            });
        }

        private static bool IsToolResult(JObject message) =>
            (string)message["type"] == "user" && message["message"]?["content"] is JArray content
            && content.Any(b => b is JObject block && (string)block["type"] == "tool_result");

        private void Track(JObject message)
        {
            // Why each change was made, to show it next to the change in the editor. Messages arrive on a
            // background thread: the folder was taken when the session started. Never let this stop the agent.
            var folder = WorkingDirectory ?? _sessionFolder;
            if (folder != null)
                try { ChangeReview.Instance.Reasons.Track(message, path => Path.GetFullPath(Path.Combine(folder, path))); }
                catch (Exception) { }
            if ((string)message["type"] != "assistant" || !(message["message"]?["content"] is JArray content)) return;
            if (content.Any(b => (string)b["type"] == "tool_use" && new[] { "Edit", "Write", "MultiEdit", "NotebookEdit" }.Contains((string)b["name"])))
                _edited = true;
        }

        private bool IsAutoAllowed(string tool)
        {
            var prefix = $"mcp__{ClaudeSession.McpServerName}__";
            if (!tool.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var name = tool.Substring(prefix.Length);
            if (StandardReadOnly.Contains(name) || _package.Server.Tools.Any(t => t.Name == name && t.ReadOnly)) return true;
            // Building is part of the agent loop when the user already lets it edit without asking.
            return name == "buildSolution" && (Mode == "acceptEdits" || Mode == "auto" || Mode == Unattended.Mode);
        }

        private static JObject MergeFile(JObject input, string file)
        {
            var copy = (JObject)input.DeepClone();
            copy["file_path"] = file;
            return copy;
        }

        private async System.Threading.Tasks.Task<PermissionDecision> AskPermissionAsync(JObject request, CancellationToken cancellationToken)
        {
            var tool = (string)request["tool_name"];
            var input = (JObject)request["input"];
            if (_turnNoEdits != null && EditReasons.EditTools.Contains(tool)) return new PermissionDecision { DenyMessage = _turnNoEdits };
            if (IsAutoAllowed(tool)) return new PermissionDecision { Allow = true };
            // The user is away: nothing waits for them.
            if (Mode == Unattended.Mode) return Unattended.Decide(tool, input);

            var id = Guid.NewGuid().ToString("N");
            var pending = new PendingPermission();
            // The file the edit changes: as the built-in agent finds it (a relative path), else as given.
            var preview = EditPreview.TryCreate(tool, (string)request["file"] is string file && input != null
                ? MergeFile(input, file) : input);
            // Fallback in case the CLI did not send the notice before the edit.
            if (preview != null) await ChangeReview.Instance.CaptureAsync(preview.FilePath);
            var hunks = preview == null ? null : LineDiff.Compute(preview.Original, preview.Proposed);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (linked.Token.Register(() => pending.Answer.TrySetCanceled()))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                _permissions[id] = pending;
                _permissionInfo[id] = new JObject { ["id"] = id, ["tool"] = tool, ["input"] = input?.DeepClone() };
                _post("permission", new
                {
                    id,
                    tool,
                    input,
                    canAlways = request["permission_suggestions"] is JArray s && s.Count > 0,
                    risk = Safety.Risk(tool, input),
                    // Where the change goes, for the card's "Show in the code".
                    file = preview?.FilePath ?? (string)request["file"],
                    line = hunks != null && hunks.Count > 0 ? hunks[0].OldStart + 1 : 0,
                    // Why it wants this change: the edit's reason, or what it said just before it.
                    why = EditReasons.EditTools.Contains(tool) ? EditReasons.Clean((string)input?["reason"]) ?? ChangeReview.Instance.Reasons.LastSaid : null,
                    hunks = hunks != null && hunks.Count > 1 && preview.Original.Length > 0
                        ? hunks.Select(h => new { line = h.OldStart + 1, removed = h.Removed.Select(l => l.TrimEnd()), added = h.Added.Select(l => l.TrimEnd()) })
                        : null,
                });
                NeedsAttention?.Invoke();

                System.Threading.Tasks.Task<DiffResult> diff = null;
                if (preview != null && _package.Options.OpenDiffAutomatically)
                {
                    diff = _package.Host.ShowDiffAsync(new DiffRequest
                    {
                        OldFilePath = preview.FilePath,
                        NewFilePath = preview.FilePath,
                        NewContents = preview.Proposed,
                        TabName = id,
                    }, linked.Token);
                }

                try
                {
                    // Whatever the user uses first wins: the card of the panel or the bar of the diff.
#pragma warning disable VSTHRD003 // The answers are TaskCompletionSource tasks completed by the UI: nothing runs on them.
                    var first = diff == null ? pending.Answer.Task : await System.Threading.Tasks.Task.WhenAny(pending.Answer.Task, diff);
                    if (first == diff)
                    {
                        var result = await diff;
                        linked.Token.ThrowIfCancellationRequested();
                        return result.Accepted
                            ? new PermissionDecision { Allow = true, UpdatedInput = preview.InputFor(tool, input, result.FinalContents) }
                            : new PermissionDecision { DenyMessage = "The user rejected the proposed edit." };
                    }

                    var answer = await pending.Answer.Task;
#pragma warning restore VSTHRD003
                    if ((bool?)answer["allow"] != true)
                    {
                        return PermissionDecision.Reject((string)answer["reason"]);
                    }
                    var decision = new PermissionDecision { Allow = true };
                    // Only some blocks: the tool input is rewritten with the partial result.
                    if (hunks != null && answer["hunks"] is JArray chosen && chosen.Count < hunks.Count)
                    {
                        var partial = LineDiff.Apply(preview.Original, hunks, chosen.Select(c => (int)c).ToList());
                        var updated = preview.InputFor(tool, input, partial);
                        if (updated == null) return new PermissionDecision { DenyMessage = "The user only wanted part of this edit; propose it again in smaller pieces." };
                        decision.UpdatedInput = updated;
                    }
                    else if (diff != null)
                    {
                        await _package.Host.AcceptDiffAsync(id);
                        var result = await diff;
                        if (result.Accepted) decision.UpdatedInput = preview.InputFor(tool, input, result.FinalContents);
                    }
                    if (answer["answers"] is JObject answers) // AskUserQuestion
                    {
                        decision.UpdatedInput = (JObject)input.DeepClone();
                        decision.UpdatedInput["answers"] = answers;
                    }
                    if ((bool?)answer["always"] == true) decision.UpdatedPermissions = request["permission_suggestions"] as JArray;
                    return decision;
                }
                finally
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    _permissions.Remove(id);
                    _permissionInfo.Remove(id);
                    _post("permissionResolved", new { id });
                    if (diff != null) await _package.Host.CloseDiffAsync(id);
                }
            }
        }

        private void CancelPermissions()
        {
            foreach (var pending in _permissions.Values.ToList())
                pending.Answer.TrySetResult(new JObject { ["allow"] = false });
        }

        public void Dispose()
        {
            Busy = false;
            CancelPermissions();
            var old = _session;
            _session = null;
            old?.Dispose();
        }

        private sealed class PendingPermission
        {
            public readonly System.Threading.Tasks.TaskCompletionSource<JObject> Answer =
                new System.Threading.Tasks.TaskCompletionSource<JObject>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
