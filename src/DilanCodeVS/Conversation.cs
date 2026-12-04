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
            "You are running as an agent inside Visual Studio 2026, connected through the 'visualstudio' MCP server. " +
            "Use its getSolutionInfo tool to learn the solution layout, findSymbols/findReferences to navigate C#/VB code, " +
            "and buildSolution to compile. After changing code, build and fix the errors until the build succeeds before reporting completion. " +
            "Run tests with runTests and debug one with debugTest. findImplementations, callHierarchy, typeHierarchy and getProjectGraph explore the code. " +
            "To investigate runtime failures use debugStart, debugAttach, debugState, debugThreads, breakOnException, setBreakpoint and debugControl; " +
            "readOutput shows Trace output and captureWindow screenshots the running app; profileSample finds hot spots and openDump opens crash dumps. " +
            "testCoverage shows what the tests miss. Prefer renameSymbol and formatDocument to editing text for renames and formatting. " +
            "uiTree and uiAction drive the app being debugged. In non-SDK-style projects, add new files with addFileToProject. " +
            "An <ide_state> block at the end of a user message shows what the user is doing in Visual Studio (active file, code on screen, mouse, " +
            "problems, build, debugger, output); getIdeState refreshes it and searchCode finds types, members and files like Ctrl+T.";

        /// <summary>The instructions of the built-in agent, which works with any model and loads tools by domain.</summary>
        private const string BuiltInPrompt =
            "\n\n# You are the agent built into Visual Studio 2026\n" +
            "You work inside the user's Visual Studio and see what they see. Each user message ends with an <ide_state> block: the active document, " +
            "the caret and the code on screen, the selection, where the mouse rested (with the symbol and any warning there), the Error List, the last " +
            "build, the debugger (exception, call stack, locals) and the Output window. Read it first: \"this\", \"here\", \"this error\" or \"why does it " +
            "fail\" refer to it. It is the state when the message was sent; after you build, debug or edit, call mcp__visualstudio__getIdeState to see it again.\n" +
            "Finding code: mcp__visualstudio__searchCode is Visual Studio's Go to All (Ctrl+T) and finds types, members and files by name or CamelCase " +
            "initials; use it first. Then Grep for text, Glob for file patterns and LS to list a folder. Never list folders with the shell, and never look " +
            "in bin, obj, .vs or packages: they hold build output, not source. Relative paths are relative to the solution folder; the Read tool also " +
            "finds a file by its name when the path is wrong.\n" +
            "Code intelligence: mcp__visualstudio__getDiagnostics gives the errors and warnings of a file (compiler and analyzers), and " +
            "mcp__visualstudio__buildSolution builds with Visual Studio's MSBuild (use it instead of dotnet build). After changing code, build and fix " +
            "the errors before reporting completion.\n" +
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
        public bool Busy { get; private set; }
        /// <summary>Final text of the last turn.</summary>
        public string LastResult { get; private set; }

        /// <summary>A turn ended; the argument says whether it edited files.</summary>
        public event Action<bool> TurnCompleted;
        public event Action SessionChanged;
        public event Action NeedsAttention;
        private bool _edited;
        private string _sessionEffort;

        /// <summary>The effort can only be set at start: the process restarts on the next message.</summary>
        public void SetEffort(string effort)
        {
            if (effort == Effort) return;
            Effort = effort;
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
            if (_session?.IsRunning == true) await _session.SetPermissionModeAsync(mode);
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
            if (!Busy) _edited = false;
            Busy = true;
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

        public void Respond(string id, JObject answer)
        {
            if (_permissions.TryGetValue(id, out var pending)) pending.Answer.TrySetResult(answer);
        }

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
                Busy = false;
                if (code != 0) _post("error", new { text = $"Claude Code exited with code {code}. {stderr}".Trim() });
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
                ResumeSessionId = SessionId,
                ForkSession = ForkNext,
                CreateWorktree = UseWorktree,
                AppendSystemPrompt = (UseWorktree || WorkingDirectory != null ? AgentPrompt + WorktreePrompt : AgentPrompt) + BuiltInPrompt + SolutionMap(),
                Tools = tools,
                // Dozens of tool definitions confuse smaller models: the essential ones first, the rest by domain.
                ToolCatalog = true,
                ProtectSecrets = _package.Options.ProtectSecrets,
                Home = DilanCodeVS.Core.Providers.ModelProvider.ConfigDirectory,
                // Plugins and MCP servers are read from the user's Claude Code configuration; never its credentials.
                PluginHome = DilanCodeVS.Core.Ide.IdeServer.ClaudeHome,
                UserConfigFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json"),
            });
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
                PermissionMode = Mode,
                Effort = Effort,
                ForkSession = ForkNext,
                Worktree = UseWorktree,
                ProtectSecrets = _package.Options.ProtectSecrets,
                AdditionalDirectory = AttachmentsFolder,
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
            return name == "buildSolution" && (Mode == "acceptEdits" || Mode == "auto");
        }

        private async System.Threading.Tasks.Task<PermissionDecision> AskPermissionAsync(JObject request, CancellationToken cancellationToken)
        {
            var tool = (string)request["tool_name"];
            var input = (JObject)request["input"];
            if (IsAutoAllowed(tool)) return new PermissionDecision { Allow = true };

            var id = Guid.NewGuid().ToString("N");
            var pending = new PendingPermission();
            var preview = EditPreview.TryCreate(tool, input);
            // Fallback in case the CLI did not send the notice before the edit.
            if (preview != null) await ChangeReview.Instance.CaptureAsync(preview.FilePath);
            var hunks = preview == null ? null : LineDiff.Compute(preview.Original, preview.Proposed);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (linked.Token.Register(() => pending.Answer.TrySetCanceled()))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                _permissions[id] = pending;
                _post("permission", new
                {
                    id,
                    tool,
                    input,
                    canAlways = request["permission_suggestions"] is JArray s && s.Count > 0,
                    risk = Safety.Risk(tool, input),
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
                    if ((bool?)answer["allow"] != true)
                    {
                        var reason = (string)answer["reason"];
                        return new PermissionDecision
                        {
                            DenyMessage = string.IsNullOrWhiteSpace(reason) ? "The user rejected this action." : "The user rejected this action: " + reason,
                        };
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
