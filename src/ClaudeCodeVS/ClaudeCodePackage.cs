using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using ClaudeCodeVS.Core.Cli;
using ClaudeCodeVS.Core.Ide;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid("6f0d2a51-0e3c-4d0c-9a7b-2c1f5e8b4a10")]
    [ProvideMenuResource("Menus.ctmenu", 9)]
    [ProvideToolWindow(typeof(ClaudeToolWindow), Style = VsDockStyle.Tabbed, Window = EnvDTE.Constants.vsWindowKindSolutionExplorer, MultiInstances = true)]
    [ProvideToolWindow(typeof(ClaudeTerminalWindow), Style = VsDockStyle.Tabbed, Window = "34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3")]
    [ProvideOptionPage(typeof(ClaudeOptions), "Claude Code", "General", 0, 0, true)]
    // El servidor IDE debe existir antes de abrir el panel para que "claude" + /ide lo encuentre.
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed partial class ClaudeCodePackage : AsyncPackage
    {
        private static readonly Guid CommandSet = new Guid("b2a9c6e4-7d15-4f3a-8c90-51e6d2a7f3b8");
        private DispatcherTimer _selectionTimer;
        private ExceptionHelp _exceptionHelp;
        private string _lastSelectionKey;
        private readonly List<string> _temporaryFiles = new List<string>();

        internal static ClaudeCodePackage Instance { get; private set; }
        internal VsIdeHost Host { get; private set; }
        internal IdeServer Server { get; private set; }
        private VoiceController _voice;
        /// <summary>Se crea en el hilo de la interfaz la primera vez que se usa.</summary>
        internal VoiceController Voice => _voice ?? (_voice = new VoiceController(this));
        internal ClaudeOptions Options => (ClaudeOptions)GetDialogPage(typeof(ClaudeOptions));

        internal event Action WorkspaceChanged;
        internal event Action<SelectionInfo> SelectionChanged;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Instance = this;
            // Otra cuenta: el CLI y el historial usan esa carpeta. Se hereda por todos los procesos que lance.
            if (!string.IsNullOrWhiteSpace(Options.ConfigFolder))
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Environment.ExpandEnvironmentVariables(Options.ConfigFolder.Trim()));
            ApplyProvider();
            Host = await VsIdeHost.CreateAsync(this);
            Server = new IdeServer(Host) { Log = message => Debug.WriteLine("[Claude Code] " + message) };
            Server.Tools.AddRange(await AgentTools.CreateAsync(this, Host));
            await Server.StartAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            var commands = (OleMenuCommandService)await GetServiceAsync(typeof(IMenuCommandService));
            AddCommand(commands, 0x0100, async () => await ShowPanelAsync());
            AddCommand(commands, 0x0101, async () => await OpenTerminalAsync());
            AddCommand(commands, 0x0102, MentionSelectionAsync);
            AddCommand(commands, 0x0103, () => AskAsync("Explain the selected code."));
            AddCommand(commands, 0x0104, () => AskAsync("Review the selected code, fix any bugs you find and build to check."));
            AddCommand(commands, 0x0105, () => AskAsync("Write unit tests for the selected code, following the conventions of the solution, and run them."));
            AddCommand(commands, 0x0106, () => AskAsync("Build the solution and fix all errors until it builds cleanly."));
            AddCommand(commands, 0x0107, SuggestAsync);
            AddCommand(commands, 0x0108, () => AskAsync("Use debugState to see where the debugger is paused, explain the exception or state, find the cause and propose a fix."));
            AddCommand(commands, 0x0109, () => AskAsync("Look at the git changes (git status and git diff) and write a commit message. Do not commit."));
            AddCommand(commands, 0x010A, () => AskAsync("Review the uncommitted changes (git diff) for bugs, risks and code that could be improved. Do not change anything."));

            AddCommand(commands, 0x0121, TalkAsync);

            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            AddExtraCommands(commands);
            NativeMenus.Add((EnvDTE80.DTE2)await GetServiceAsync(typeof(EnvDTE.DTE)), CommandSet);
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            _exceptionHelp = new ExceptionHelp(this, (EnvDTE.DTE)await GetServiceAsync(typeof(EnvDTE.DTE)));
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            Microsoft.VisualStudio.Shell.Events.SolutionEvents.OnAfterOpenSolution += (s, e) => OnWorkspaceChanged();
            Microsoft.VisualStudio.Shell.Events.SolutionEvents.OnAfterCloseSolution += (s, e) => OnWorkspaceChanged();
            Microsoft.VisualStudio.Shell.Events.SolutionEvents.OnAfterOpenFolder += (s, e) => OnWorkspaceChanged();

            _selectionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _selectionTimer.Tick += (s, e) => CheckSelection();
            _selectionTimer.Start();
        }

        private void AddCommand(OleMenuCommandService service, int id, Func<Task> action) =>
            service.AddCommand(new MenuCommand((s, e) => Run(action), new CommandID(CommandSet, id)));

        internal void Run(Func<Task> action) =>
            JoinableTaskFactory.RunAsync(async () =>
            {
                try { await action(); }
                catch (Exception ex)
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    VsShellUtilities.ShowMessageBox(this, ex.Message, "Claude Code", OLEMSGICON.OLEMSGICON_WARNING,
                        OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                }
            }).FileAndForget("claudecode/command");

        private void OnWorkspaceChanged() => Run(async () =>
        {
            await Server.WriteLockFileAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            ChangeReview.Instance.Clear();
            WorkspaceChanged?.Invoke();
        });

        private void CheckSelection()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var selection = Host.ReadSelection();
                if (selection == null) return;
                var key = $"{selection.FilePath}|{selection.StartLine}:{selection.StartCharacter}-{selection.EndLine}:{selection.EndCharacter}|{selection.Text.Length}";
                if (key == _lastSelectionKey) return;
                _lastSelectionKey = key;
                SelectionChanged?.Invoke(selection);
                Run(() => Server.NotifySelectionChangedAsync(selection));
            }
            catch (Exception ex) { Debug.WriteLine("[Claude Code] selection: " + ex.Message); }
        }

        internal async System.Threading.Tasks.Task<ClaudeToolWindow> ShowPanelAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            var window = (ClaudeToolWindow)FindToolWindow(typeof(ClaudeToolWindow), 0, true);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            return window;
        }

        /// <summary>Hablar sin quitar el foco del editor.</summary>
        private async Task TalkAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var window = (ClaudeToolWindow)FindToolWindow(typeof(ClaudeToolWindow), 0, true);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).ShowNoActivate());
            Voice.Toggle();
        }

        private async Task SuggestAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            InlineSuggestion.ForActiveView(Host)?.Request();
        }

        internal async Task AskAsync(string prompt)
        {
            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            window.Chat.Ask(prompt);
        }

        private async Task MentionSelectionAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var selection = Host.ReadSelection();
            if (selection == null) return;

            // Una selección que termina en la columna 0 no incluye esa línea.
            var endLine = selection.EndCharacter == 0 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
            if (Server.ClientCount > 0)
                await Server.NotifyAtMentionedAsync(selection.FilePath, selection.StartLine, endLine);

            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            window.Chat.Mention(selection.FilePath, selection.IsEmpty ? (int?)null : selection.StartLine, endLine);
        }

        internal async Task OpenTerminalAsync(string resumeSessionId = null)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = Host.WorkspaceFolder
                ?? throw new InvalidOperationException("Open a solution or folder before starting Claude Code.");
            var executable = ClaudeLocator.Find(Options.ClaudePath)
                ?? throw new InvalidOperationException("claude.exe was not found. Set its path in Tools > Options > Claude Code.");

            var command = ClaudeSession.Quote(executable);
            if (Guid.TryParse(resumeSessionId, out var id)) command += " --resume " + id;
            // Las herramientas de agente (compilar, depurar…) también en la terminal.
            var config = ClaudeSession.WriteMcpConfig(Server.Port, Server.AuthToken);
            _temporaryFiles.Add(config);
            command += " --mcp-config " + ClaudeSession.Quote(config);

            if (!Options.ExternalTerminal)
            {
                await ShowTerminalAsync(executable, command, folder);
                return;
            }            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/s /k \"{command}\"",
                WorkingDirectory = folder,
                UseShellExecute = false,
            };
            foreach (KeyValuePair<string, string> variable in Server.TerminalEnvironment)
                info.EnvironmentVariables[variable.Key] = variable.Value;
            ClaudeCodeVS.Core.Providers.ModelProvider.Apply(info.EnvironmentVariables, Options.AllowApiKey);
            Process.Start(info)?.Dispose();
        }

        private async Task ShowTerminalAsync(string executable, string command, string folder)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            // Un .cmd (instalación npm) necesita cmd.exe como intérprete.
            if (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                command = $"{ClaudeSession.Quote(Path.Combine(Environment.SystemDirectory, "cmd.exe"))} /s /c \"{command}\"";
            var window = (ClaudeTerminalWindow)FindToolWindow(typeof(ClaudeTerminalWindow), 0, true);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            var variables = new Dictionary<string, string>();
            foreach (KeyValuePair<string, string> variable in Server.TerminalEnvironment) variables[variable.Key] = variable.Value;
            window.Start(command, folder, ClaudeTerminalWindow.Environment(variables, Options.AllowApiKey));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _selectionTimer?.Stop();
                InlineSuggestion.Shutdown();
                _voice?.Dispose();
                _bridge?.Dispose();
                Server?.Dispose();
                foreach (var file in _temporaryFiles)
                {
                    try { File.Delete(file); }
                    catch (IOException) { }
                }
            }
            base.Dispose(disposing);
        }
    }

    public sealed class ClaudeOptions : DialogPage
    {
        [Category("Model provider"), DisplayName("Provider")]
        [Description("Claude: your Claude account, as before. AnthropicCompatible: a server with the Anthropic API (LM Studio, Ollama, gateways). OpenAICompatible: a server with the OpenAI API (OpenAI, Azure, vLLM...). Easier to set from the panel (⋯ > Model provider).")]
        public ClaudeCodeVS.Core.Providers.ProviderKind Provider { get; set; }

        [Category("Model provider"), DisplayName("Server address")]
        [Description("For example http://localhost:1234 (LM Studio), http://localhost:11434 (Ollama) or https://api.openai.com/v1.")]
        public string ProviderUrl { get; set; } = "";

        [Category("Model provider"), DisplayName("Model")]
        [Description("Model id on that server, for example google/gemma-4-12b-qat. Used for everything, including subagents and suggestions.")]
        public string ProviderModel { get; set; } = "";

        [Category("Model provider"), DisplayName("Use the system proxy")]
        [Description("Off: the model server is reached directly, even if Windows or HTTPS_PROXY define a proxy (usual for a server in the company network).")]
        public bool ProviderUseProxy { get; set; }

        [Category("Model provider"), DisplayName("Internal CA certificate")]
        [Description("PEM or DER file of the company's certificate authority, if the server uses HTTPS with its own certificate. Empty: the Windows certificate store.")]
        public string ProviderCaCertificate { get; set; } = "";

        [Category("Model provider"), DisplayName("Max output tokens")]
        [Description("Limit for each reply. 0: what Claude Code asks for (up to 32k). Set it if the server rejects requests because max_tokens exceeds its context.")]
        public int ProviderMaxOutputTokens { get; set; }

        /// <summary>Cifrada con DPAPI; se cambia desde el panel.</summary>
        [Browsable(false)]
        public string ProviderKeyProtected { get; set; } = "";

        internal string ProviderKey
        {
            get => SecretStore.Unprotect(ProviderKeyProtected);
            set => ProviderKeyProtected = SecretStore.Protect(value);
        }

        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.ApplyBehavior == ApplyKind.Apply) ClaudeCodePackage.Instance?.ApplyProvider();
        }

        [Category("Claude Code"), DisplayName("claude.exe path")]
        [Description("Empty: searched in PATH, ~/.local/bin, npm and the VS Code extension.")]
        public string ClaudePath { get; set; } = "";

        [Category("Claude Code"), DisplayName("Initial permission mode")]
        [Description("default, acceptEdits, plan, auto or bypassPermissions (the last one must be allowed below).")]
        public string PermissionMode { get; set; } = "default";

        [Category("Claude Code"), DisplayName("Initial model")]
        [Description("Empty: the model configured in Claude Code.")]
        public string Model { get; set; } = "";

        [Category("Claude Code"), DisplayName("Open diffs automatically")]
        [Description("Shows the diff window when Claude asks permission to edit a file.")]
        public bool OpenDiffAutomatically { get; set; } = true;

        [Category("Claude Code"), DisplayName("Allow bypass permissions mode")]
        [Description("Adds the bypassPermissions mode: Claude runs any command and edit without asking. Use it only in isolated environments.")]
        public bool AllowBypassPermissions { get; set; }

        [Category("Cost"), DisplayName("Allow API key")]
        [Description("Off: ANTHROPIC_API_KEY is ignored and only your Claude subscription is used.")]
        public bool AllowApiKey { get; set; }

        [Category("Inline suggestions"), DisplayName("Suggest automatically while typing")]
        [Description("Off by default because it uses subscription quota. You can always ask for one with Ctrl+Alt+Space.")]
        public bool AutomaticSuggestions { get; set; }

        [Category("Inline suggestions"), DisplayName("Model for suggestions")]
        public string CompletionModel { get; set; } = "haiku";

        [Category("Claude Code"), DisplayName("Use an external terminal")]
        [Description("Off: the CLI runs in a terminal docked inside Visual Studio.")]
        public bool ExternalTerminal { get; set; }

        [Category("Claude Code"), DisplayName("Protect secret files")]
        [Description("Prevents Claude from reading .env, keys and certificates (.pfx, .pem, .key).")]
        public bool ProtectSecrets { get; set; } = true;

        [Category("Panel"), DisplayName("Restore conversations on open")]
        public bool RestoreTabs { get; set; } = true;

        [Category("Panel"), DisplayName("Notify when done or asking permission")]
        [Description("Flashes Visual Studio in the taskbar when it is not in the foreground.")]
        public bool Notify { get; set; } = true;

        [Category("Panel"), DisplayName("Suggest the next request")]
        [Description("After each reply Claude Code proposes what to ask next (Tab accepts it). Uses some subscription quota.")]
        public bool PromptSuggestions { get; set; }

        [Category("Claude Code"), DisplayName("Claude in Chrome")]
        [Description("Starts conversations connected to the Claude in Chrome extension.")]
        public bool ClaudeInChrome { get; set; }

        [Category("Automation"), DisplayName("Build after a turn with changes")]
        [Description("Builds with Visual Studio without using quota and offers to fix failures.")]
        public bool BuildAfterEdits { get; set; }

        [Category("Automation"), DisplayName("git pull before the first message")]
        [Description("Runs git pull --ff-only when a conversation starts.")]
        public bool PullBeforeFirstPrompt { get; set; }

        [Category("Automation"), DisplayName("Offer help when stopping on an exception")]
        public bool OfferHelpOnException { get; set; } = true;

        [Category("Voice"), DisplayName("Interaction")]
        [Description("SpokenReply: press the shortcut and replies are read aloud. WrittenReply: replies only in the panel. Continuous: the microphone stays on and only what starts with 'Claude' is sent. WindowsDictation: Win+H, no download.")]
        public VoiceInteraction VoiceInteraction { get; set; } = VoiceInteraction.SpokenReply;

        [Category("Voice"), DisplayName("Model size")]
        [Description("Downloaded on demand from the voice settings in the panel (Tiny 32 MB, Base 60 MB, Small 190 MB, SmallFull 488 MB).")]
        public VoiceModelSize VoiceModel { get; set; } = VoiceModelSize.Small;

        [Category("Voice"), DisplayName("Spoken language")]
        [Description("Choosing a language instead of Auto makes transcription about twice as fast.")]
        public VoiceLanguage VoiceLanguage { get; set; } = VoiceLanguage.Auto;

        [Category("Voice"), DisplayName("Microphone")]
        [Description("Empty: the Windows default. Easier to choose from the voice settings in the panel.")]
        public string VoiceMicrophone { get; set; } = "";

        [Category("Panel"), DisplayName("Archive conversations after days")]
        [Description("Hides conversations that have not been used for this many days, except grouped ones. 0: never.")]
        public int ArchiveAfterDays { get; set; }

        [Category("Panel"), DisplayName("Sound when done or asking permission")]
        public bool PlaySound { get; set; }

        [Category("Panel"), DisplayName("Show shell commands in the Output window")]
        [Description("Copies the commands Claude runs and their output to the 'Claude Shell' pane.")]
        public bool ShowShellOutput { get; set; }

        [Category("Automation"), DisplayName("Run tests after a turn with changes")]
        [Description("Runs the solution's tests without using quota and offers to fix failures.")]
        public bool RunTestsAfterEdits { get; set; }

        [Category("Automation"), DisplayName("Command after a turn with changes")]
        [Description("Run with cmd.exe in the solution folder. Empty: none.")]
        public string CommandAfterTurn { get; set; } = "";

        [Category("Claude Code"), DisplayName("Config folder (other account)")]
        [Description("Sets CLAUDE_CONFIG_DIR so this Visual Studio uses another Claude account and history. Empty: the default. Restart Visual Studio after changing it.")]
        public string ConfigFolder { get; set; } = "";

        [Browsable(false)]
        public string TrustedFolders { get; set; } = "";
    }
}
