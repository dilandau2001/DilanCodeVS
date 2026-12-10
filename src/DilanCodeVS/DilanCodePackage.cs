using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid("6f0d2a51-0e3c-4d0c-9a7b-2c1f5e8b4a10")]
    [ProvideMenuResource("Menus.ctmenu", 11)]
    [ProvideToolWindow(typeof(DilanToolWindow), Style = VsDockStyle.Tabbed, Window = EnvDTE.Constants.vsWindowKindSolutionExplorer, MultiInstances = true)]
    [ProvideToolWindow(typeof(DilanTerminalWindow), Style = VsDockStyle.Tabbed, Window = "34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3")]
    // Settings are edited in their own window (Extensions > Dilan > Settings), not in Tools > Options.
    // The IDE server must exist before the panel opens so "claude" + /ide finds it.
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed partial class DilanCodePackage : AsyncPackage
    {
        private static readonly Guid CommandSet = new Guid("b2a9c6e4-7d15-4f3a-8c90-51e6d2a7f3b8");
        private DispatcherTimer _selectionTimer;
        private ExceptionHelp _exceptionHelp;
        private BuildHelp _buildHelp;
        private string _lastSelectionKey;
        private readonly List<string> _temporaryFiles = new List<string>();

        internal static DilanCodePackage Instance { get; private set; }
        internal VsIdeHost Host { get; private set; }
        internal IdeServer Server { get; private set; }
        private VoiceController _voice;
        /// <summary>Created on the UI thread the first time it is used.</summary>
        internal VoiceController Voice => _voice ?? (_voice = new VoiceController(this));
        internal DilanOptions Options => (DilanOptions)GetDialogPage(typeof(DilanOptions));

        internal event Action WorkspaceChanged;
        internal event Action<SelectionInfo> SelectionChanged;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Instance = this;
            // Data saved with the previous name (ClaudeCodeVS): voice models, state, conversations of other providers.
            DilanCodeVS.Core.Product.MigrateOldData();
            // Another account: the CLI and the history use that folder. Every process it starts inherits it.
            if (!string.IsNullOrWhiteSpace(Options.ConfigFolder))
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Environment.ExpandEnvironmentVariables(Options.ConfigFolder.Trim()));
            ApplyProvider();
            Host = await VsIdeHost.CreateAsync(this);
            Server = new IdeServer(Host) { Log = message => Debug.WriteLine("[Dilan] " + message) };
            Server.Tools.AddRange(await AgentTools.CreateAsync(this, Host));
            // Development remote control: only when Visual Studio was started with DILAN_REMOTE=1.
            if (RemoteControl.Enabled) Server.RemoteHandler = (request, ct) => RemoteControl.HandleAsync(this, request, ct);
            await Server.StartAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            var commands = (OleMenuCommandService)await GetServiceAsync(typeof(IMenuCommandService));
            AddCommand(commands, 0x0100, async () => await ShowPanelAsync());
            AddCommand(commands, 0x0101, async () => await OpenTerminalAsync());
            AddCommand(commands, 0x0102, MentionSelectionAsync);
            AddCommand(commands, 0x0103, () => AskAboutSelectionAsync(DilanCodeVS.Core.Prompts.DilanAction.Explain));
            AddCommand(commands, 0x0104, () => AskAboutSelectionAsync(DilanCodeVS.Core.Prompts.DilanAction.FindAndFixBugs));
            AddCommand(commands, 0x0105, WriteTestsForSelectionAsync);
            AddCommand(commands, 0x0106, () => AskAsync("Build the solution (an incremental build, as Visual Studio does after a change: not a rebuild) and fix all the errors until it builds without errors."));
            AddCommand(commands, 0x0107, SuggestAsync);
            AddCommand(commands, 0x0108, () => AskAsync("Use debugState to see where the debugger is paused, explain the exception or state, find the cause and propose a fix."));
            AddCommand(commands, 0x0109, () => AskAsync(DilanCodeVS.Core.Prompts.DilanAction.WriteCommitMessage.Prompt()));
            AddCommand(commands, 0x010A, () => AskAsync(DilanCodeVS.Core.Prompts.DilanAction.ReviewChanges.Prompt()));

            AddCommand(commands, 0x0121, TalkAsync);

            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            AddExtraCommands(commands);
            var dte = (EnvDTE80.DTE2)await GetServiceAsync(typeof(EnvDTE.DTE));
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            // The buttons in Test Explorer and Git Changes are extras: a failure there must not stop the extension from loading.
            try { NativeMenus.Add(dte, CommandSet); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { ActivityLog.TryLogError("DilanCodeVS", "Test Explorer and Git menus: " + ex); }
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            _exceptionHelp = new ExceptionHelp(this, (EnvDTE.DTE)await GetServiceAsync(typeof(EnvDTE.DTE)));
            _buildHelp = new BuildHelp(this, (EnvDTE.DTE)await GetServiceAsync(typeof(EnvDTE.DTE)));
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
                    VsShellUtilities.ShowMessageBox(this, ex.Message, DilanCodeVS.Core.Product.Name, OLEMSGICON.OLEMSGICON_WARNING,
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
            catch (Exception ex) { Debug.WriteLine("[Dilan] selection: " + ex.Message); }
        }

        internal async System.Threading.Tasks.Task<DilanToolWindow> ShowPanelAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            var window = (DilanToolWindow)FindToolWindow(typeof(DilanToolWindow), 0, true);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            return window;
        }

        /// <summary>Talk without taking the focus away from the editor.</summary>
        private async Task TalkAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var window = (DilanToolWindow)FindToolWindow(typeof(DilanToolWindow), 0, true);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).ShowNoActivate());
            Voice.Toggle();
        }

        private async Task SuggestAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            InlineSuggestion.ForActiveView(Host)?.Request();
        }

        internal async Task AskWithAsync(string text, string extra, bool readOnly, string followUp)
        {
            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            window.Chat.AskWith(text, extra, readOnly, followUp);
        }

        /// <summary>Write Unit Tests for that code, starting from the lines no test runs (Dilan measures them first).</summary>
        internal async Task WriteTestsAsync(System.Collections.Generic.List<DilanCodeVS.Core.Prompts.UncoveredCode.Scope> scopes, string about)
        {
            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            window.Chat.WriteTests(scopes, about);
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

            // A selection that ends at column 0 does not include that line.
            var endLine = selection.EndCharacter == 0 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
            if (Server.ClientCount > 0)
                await Server.NotifyAtMentionedAsync(selection.FilePath, selection.StartLine, endLine);

            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            window.Chat.Mention(selection.FilePath, selection.IsEmpty ? (int?)null : selection.StartLine, endLine);
        }

        /// <summary>Mentions lines of a file in the chat (light bulb > Dilan > Add to chat).</summary>
        internal async Task MentionAsync(string path, int startLine, int endLine)
        {
            if (Server.ClientCount > 0)
                await Server.NotifyAtMentionedAsync(path, startLine, endLine);
            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            window.Chat.Mention(path, startLine, endLine);
        }

        internal async Task OpenTerminalAsync(string resumeSessionId = null)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = Host.WorkspaceFolder
                ?? throw new InvalidOperationException("Open a solution or folder before starting Dilan.");
            var executable = RequireClaude();

            var command = ClaudeSession.Quote(executable);
            if (Guid.TryParse(resumeSessionId, out var id)) command += " --resume " + id;
            // The agent tools (build, debug…) also in the terminal.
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
            DilanCodeVS.Core.Providers.ModelProvider.Apply(info.EnvironmentVariables, Options.AllowApiKey);
            Process.Start(info)?.Dispose();
        }

        private async Task ShowTerminalAsync(string executable, string command, string folder)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            // A .cmd (npm install) needs cmd.exe as interpreter.
            if (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                command = $"{ClaudeSession.Quote(Path.Combine(Environment.SystemDirectory, "cmd.exe"))} /s /c \"{command}\"";
            var window = (DilanTerminalWindow)FindToolWindow(typeof(DilanTerminalWindow), 0, true);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            var variables = new Dictionary<string, string>();
            foreach (KeyValuePair<string, string> variable in Server.TerminalEnvironment) variables[variable.Key] = variable.Value;
            window.Start(command, folder, DilanTerminalWindow.Environment(variables, Options.AllowApiKey));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
#pragma warning disable VSTHRD108 // Only Dispose(true) runs on the UI thread; nothing may throw when it is not disposing.
                ThreadHelper.ThrowIfNotOnUIThread();
#pragma warning restore VSTHRD108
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
}
