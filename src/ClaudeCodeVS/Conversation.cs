using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ClaudeCodeVS.Core.Cli;
using ClaudeCodeVS.Core.Ide;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Una pestaña del panel: su propio proceso de Claude Code, permisos y modo.</summary>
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
            "uiTree and uiAction drive the app being debugged. In non-SDK-style projects, add new files with addFileToProject.";

        private static readonly string[] StandardReadOnly =
        {
            "openFile", "getDiagnostics", "getOpenEditors", "getCurrentSelection", "getLatestSelection", "getWorkspaceFolders", "checkDocumentDirty",
        };

        private const string WorktreePrompt =
            " This session runs in a separate git worktree: buildSolution, the test tools and the debugger act on the user's main checkout, " +
            "so build and test your changes from the shell inside the worktree.";

        /// <summary>Carpeta donde se guardan los ficheros adjuntados en el panel.</summary>
        internal static string AttachmentsFolder => Path.Combine(Path.GetTempPath(), "claude-vs-attachments");

        private readonly ClaudeCodePackage _package;
        private readonly Action<string, object> _post;
        private readonly Func<string, bool> _confirmTrust;
        private readonly Dictionary<string, PendingPermission> _permissions = new Dictionary<string, PendingPermission>();
        private ClaudeSession _session;
        private readonly ShellMirror _shell = new ShellMirror();

        public Conversation(ClaudeCodePackage package, Action<string, object> post, Func<string, bool> confirmTrust)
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
        /// <summary>null: la carpeta de la solución. Otra ruta cuando la sesión vive en un worktree.</summary>
        public string WorkingDirectory { get; set; }
        public bool ForkNext { get; set; }
        public bool UseWorktree { get; set; }
        public bool Busy { get; private set; }
        /// <summary>Texto final del último turno.</summary>
        public string LastResult { get; private set; }

        /// <summary>Un turno terminó; el argumento indica si editó ficheros.</summary>
        public event Action<bool> TurnCompleted;
        public event Action SessionChanged;
        public event Action NeedsAttention;
        private bool _edited;
        private string _sessionEffort;

        /// <summary>El esfuerzo solo se puede fijar al arrancar: se reinicia el proceso en el siguiente mensaje.</summary>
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
            var session = EnsureSession() ?? throw new InvalidOperationException("Trust the folder to use Claude Code.");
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
            // Un mensaje enviado durante un turno (para corregir el rumbo) no empieza otro.
            if (!Busy) _edited = false;
            Busy = true;
            await session.SendUserMessageAsync(content, messageId);
        }

        /// <summary>Muestra (dryRun) o deshace los cambios de ficheros hechos desde un mensaje.</summary>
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

        public ClaudeSession EnsureSession()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Un cambio de esfuerzo pedido durante un turno se aplica al empezar el siguiente.
            if (_session?.IsRunning == true && (Busy || _sessionEffort == Effort)) return _session;

            var folder = _package.Host.WorkspaceFolder;
            if (folder == null) throw new InvalidOperationException("Open a solution or folder to use Claude Code.");
            if (!_confirmTrust(folder)) return null;
            if (WorkingDirectory != null && !Directory.Exists(WorkingDirectory)) WorkingDirectory = null;
            Directory.CreateDirectory(AttachmentsFolder);
            var executable = ClaudeLocator.Find(_package.Options.ClaudePath)
                ?? throw new InvalidOperationException("claude.exe was not found. Set its path in Tools > Options > Claude Code.");

            _session?.Dispose();
            ClaudeCodePackage.PrepareProviderConfig();
            var session = new ClaudeSession(new ClaudeSessionOptions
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
                // Claude in Chrome es un servicio de Claude: con un modelo local no se conecta.
                Chrome = _package.Options.ClaudeInChrome && ClaudeCodeVS.Core.Providers.ModelProvider.Current.IsClaude,
            });
            session.PermissionHandler = AskPermissionAsync;
            // Antes de cada edición se guarda el texto para poder revisarla en el editor.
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
                });
            });
            return session;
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
            // Compilar forma parte del ciclo de agente cuando el usuario ya deja editar sin preguntar.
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
            // Respaldo por si el CLI no lanzó el aviso previo a la edición.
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
                    // Gana lo primero que el usuario use: la tarjeta del panel o la barra del diff.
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
                    // Solo algunos bloques: la entrada de la herramienta se reescribe con el resultado parcial.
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
