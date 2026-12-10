using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using DilanCodeVS.Core.Cli;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Process = System.Diagnostics.Process;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>Saved sessions, attachments, Claude Code configuration and notices.</summary>
    internal sealed partial class ChatControl
    {
        private static PanelState State(string folder) => PanelState.Load(folder);

        private void Observe(string tab, Conversation conversation)
        {
            conversation.SessionChanged += () => _package.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                SaveTabs();
            });
            conversation.NeedsAttention += () => _package.Run(async () =>
            {
                await BringPanelForwardAsync();
                await NotifyAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                SpeakAttention(tab);
            });
            conversation.TurnCompleted += edited => _package.Run(async () =>
            {
                // The user is looking at the chat: the end of the reply is in front of them.
                await NotifyAsync(soundIfWatching: false);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                SpeakResult(tab, conversation);
                if (edited) await AfterEditsAsync(tab);
            });
        }

        // ---------- tabs and history ----------

        private void PostHistory(string tab, string folder, string sessionId)
        {
            foreach (var entry in SessionHistory.Load(folder, sessionId)) PostTo(tab, "cli", new { message = entry, history = true });
        }

        private void PostRestore()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _package.Host.WorkspaceFolder;
            var saved = folder == null || !_primary || !_package.Options.RestoreTabs ? new List<SavedTab>() : State(folder).Tabs;
            var tabs = new JArray();
            var history = new List<(string tab, string directory, string session)>();
            foreach (var item in saved)
            {
                // A conversation deleted from disk would make --resume fail.
                if (SessionHistory.Load(item.WorkingDirectory ?? folder, item.SessionId).Count == 0) continue;
                var id = "r" + Guid.NewGuid().ToString("N");
                var conversation = For(id);
                conversation.Resume(item.SessionId);
                conversation.Title = item.Title;
                conversation.Mode = item.Mode ?? conversation.Mode;
                // The bypass permissions mode is not restored automatically.
                if (conversation.Mode == "bypassPermissions") conversation.Mode = "default";
                conversation.Model = item.Model ?? conversation.Model;
                conversation.SetEffort(item.Effort);
                conversation.WorkingDirectory = item.WorkingDirectory;
                tabs.Add(new JObject
                {
                    ["id"] = id, ["title"] = item.Title, ["mode"] = conversation.Mode,
                    ["model"] = conversation.Model, ["effort"] = item.Effort ?? "",
                });
                history.Add((id, item.WorkingDirectory ?? folder, item.SessionId));
            }
            Post("restore", new { tabs });
            foreach (var entry in history) PostHistory(entry.tab, entry.directory, entry.session);
            // Only the visible tab (the last one) starts now, to have commands and models.
            if (history.Count > 0) StartIfTrusted(For(history[history.Count - 1].tab));
        }

        private void SaveTabs()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _package.Host.WorkspaceFolder;
            if (folder == null || !_primary) return;
            var state = State(folder);
            state.Tabs = _conversations.Values.Where(c => c.SessionId != null).Select(c => new SavedTab
            {
                SessionId = c.SessionId,
                Title = c.Title,
                Mode = c.Mode,
                Model = c.Model,
                Effort = c.Effort,
                WorkingDirectory = c.WorkingDirectory,
            }).ToList();
            TrySave(state, folder);
        }

        private static void TrySave(PanelState state, string folder)
        {
            try { state.Save(folder); }
            catch (IOException ex) { Debug.WriteLine("[Dilan] estado: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Debug.WriteLine("[Dilan] estado: " + ex.Message); }
        }

        private void PostPending()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post("pending", new
            {
                files = ChangeReview.Instance.Pending()
                    .Select(f => new { path = f.path, name = Path.GetFileName(f.path), added = f.added, removed = f.removed }),
            });
        }

        // ---------- messages from the page ----------

        private async Task HandlePanelAsync(string type, string tab, JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = _package.Host.WorkspaceFolder;
            switch (type)
            {
                case "title":
                    For(tab).Title = (string)message["title"];
                    SaveTabs();
                    break;
                case "setEffort":
                    For(tab).SetEffort((string)message["effort"]);
                    break;
                case "prepareTests":
                    PrepareTests(message);
                    break;
                case "openProfile":
                    OpenProfile((string)message["path"]);
                    break;
                case "focus":
                    _pageFocused = (bool?)message["focused"] == true;
                    break;
                case "fork":
                {
                    var source = For((string)message["from"]);
                    if (source.SessionId == null || folder == null) break;
                    var copy = For(tab);
                    copy.Resume(source.SessionId);
                    copy.ForkNext = true;
                    copy.WorkingDirectory = source.WorkingDirectory;
                    PostHistory(tab, source.WorkingDirectory ?? folder, source.SessionId);
                    break;
                }
                case "worktree":
                    For(tab).UseWorktree = true;
                    break;
                case "deleteSession":
                {
                    if (folder == null) break;
                    var id = (string)message["id"];
                    // A conversation open in a tab keeps writing to its file: it is closed first.
                    if (_conversations.Values.Any(c => string.Equals(c.SessionId, id, StringComparison.OrdinalIgnoreCase)))
                    {
                        Post("voiceNotice", new { text = "That conversation is open in a tab: close the tab first, then delete it." });
                        break;
                    }
                    // To the Recycle Bin, not deleted for good: a conversation deleted by mistake can be restored.
                    foreach (var path in SessionHistory.Files(folder, id))
                    {
                        try
                        {
                            if (File.Exists(path))
                                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                            else
                                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException)
                        {
                            Post("voiceNotice", new { text = "Could not delete the conversation: " + ex.Message });
                        }
                    }
                    var state = State(folder);
                    state.Names.Remove(id);
                    state.Groups.Remove(id);
                    state.Archived.Remove(id);
                    TrySave(state, folder);
                    ListSessions();
                    break;
                }
                case "renameSession":
                case "archiveSession":
                {
                    if (folder == null) break;
                    var state = State(folder);
                    var id = (string)message["id"];
                    if (type == "archiveSession") state.Archived.Add(id);
                    else state.Names[id] = (string)message["name"];
                    TrySave(state, folder);
                    ListSessions();
                    break;
                }
                case "attach":
                    Attach((string)message["name"], (string)message["data"]);
                    break;
                case "openText":
                    OpenText((string)message["name"], (string)message["text"]);
                    break;
                case "config":
                    await ConfigAsync(tab, (string)message["item"]);
                    break;
                case "plugin":
                    await RunCliAsync(tab, "plugin", (bool)message["enable"] ? "enable" : "disable", (string)message["name"]);
                    await ConfigAsync(tab, "plugins");
                    break;
                case "review":
                {
                    var path = (string)message["path"];
                    if ((string)message["action"] == "keep") ChangeReview.Instance.KeepAll(path);
                    else ChangeReview.Instance.UndoAll(path);
                    break;
                }
                case "searchRefs":
                    await SearchReferencesAsync((string)message["query"], (int)message["seq"]);
                    break;
                case "mcpToggle":
                    await For(tab).McpToggleAsync((string)message["name"], (bool)message["enabled"]);
                    await ConfigAsync(tab, "mcp");
                    break;
                case "build":
                    await BuildAfterEditsAsync(tab);
                    break;
                case "control":
                    await ControlRequestAsync(tab, message);
                    break;
                case "insertCode":
                    InsertCode((string)message["text"]);
                    break;
                case "options":
                case "openSettings":
                    SettingsWindow.Show(_package, (string)message["page"]);
                    break;
                case "importPrefs":
                {
                    // Older versions kept these in the page; from now on they are settings.
                    var options = _package.Options;
                    if (options.PanelPrefsImported) break;
                    options.SendWithCtrlEnter = (bool?)message["ctrlEnter"] ?? false;
                    options.ShowThinking = (bool?)message["thinking"] ?? true;
                    options.PinCurrentRequest = (bool?)message["pinned"] ?? true;
                    options.ChatTextSize = (int?)message["zoom"] ?? 100;
                    options.PanelPrefsImported = true;
                    options.SaveSettingsToStorage();
                    break;
                }
                case "accountCheck":
                    await PostAccountAsync();
                    break;
                case "useProvider":
                    _package.UseProvider((string)message["id"], (string)message["model"]);
                    break;
                case "customization":
                    ChangeCustomization(tab, (string)message["action"], (string)message["path"]);
                    break;
                case "groupSession":
                {
                    if (folder == null) break;
                    var state = State(folder);
                    var group = ((string)message["group"])?.Trim();
                    if (string.IsNullOrEmpty(group)) state.Groups.Remove((string)message["id"]);
                    else state.Groups[(string)message["id"]] = group;
                    TrySave(state, folder);
                    ListSessions();
                    break;
                }
                case "unarchiveAll":
                {
                    if (folder == null) break;
                    var state = State(folder);
                    state.Archived.Clear();
                    // Old conversations the user brings back are not archived again automatically.
                    state.KeepOld = true;
                    TrySave(state, folder);
                    ListSessions();
                    break;
                }
            }
        }

        private void Attach(string name, string base64)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var directory = Path.Combine(Conversation.AttachmentsFolder, Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, Path.GetFileName(name));
            File.WriteAllBytes(path, Convert.FromBase64String(base64));
            Post("insert", new { text = (path.Contains(" ") ? $"@\"{path}\"" : "@" + path) + " " });
        }

        private void OpenText(string name, string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var directory = Path.Combine(Path.GetTempPath(), "claude-vs-text", Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, Path.GetFileName(name));
            File.WriteAllText(path, text);
            _package.Host.OpenAtLine(path, 0);
        }

        // ---------- Claude Code configuration ----------

        private async Task ConfigAsync(string tab, string item)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = _package.Host.WorkspaceFolder;
            var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            const string settings = "{\n  \"$schema\": \"https://json.schemastore.org/claude-code-settings.json\"\n}\n";
            switch (item)
            {
                case "userSettings": OpenOrCreate(Path.Combine(home, "settings.json"), settings); break;
                case "userMemory": OpenOrCreate(Path.Combine(home, "CLAUDE.md"), ""); break;
                case "projectSettings" when folder != null: OpenOrCreate(Path.Combine(folder, ".claude", "settings.json"), settings); break;
                case "projectMemory" when folder != null: OpenOrCreate(Path.Combine(folder, "CLAUDE.md"), ""); break;
                case "mcpFile" when folder != null: OpenOrCreate(Path.Combine(folder, ".mcp.json"), "{\n  \"mcpServers\": {}\n}\n"); break;
                case "mcp":
                    PostTo(tab, "mcp", new { status = await For(tab).McpStatusAsync() });
                    break;
                case "plugins":
                    PostTo(tab, "plugins", new { output = await RunCliAsync(tab, "plugin", "list", "--json") });
                    break;
                case "skills":
                    PostSkills(tab);
                    break;
                case "account":
                {
                    var account = await _package.GetClaudeAccountAsync();
                    PostTo(tab, "info", new { text = "Claude account: " + (account?.Summary ?? "Claude Code did not answer (is it installed?).") });
                    break;
                }
                case "login":
                    _package.SignInToClaude();
                    PostTo(tab, "info", new { text = "A console opened to sign in with your Claude account in the browser. When it finishes, send your message again." });
                    break;
                case "update":
                case "doctor":
                    await OpenCliTerminalAsync(item);
                    break;
            }
        }

        private static string ProjectClaude(string folder) => folder == null ? null : Path.Combine(folder, ".claude");

        private void PostSkills(string tab)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var items = Customizations.List(DilanCodeVS.Core.Ide.IdeServer.ClaudeHome, ProjectClaude(_package.Host.WorkspaceFolder));
            PostTo(tab, "skills", new
            {
                items = items.Select(i => new { kind = i.Kind, scope = i.Scope, name = i.Name, path = i.Path, enabled = i.Enabled }),
            });
        }

        private void ChangeCustomization(string tab, string action, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var home = DilanCodeVS.Core.Ide.IdeServer.ClaudeHome;
            try
            {
                if (action == "installFolder" || action == "installZip")
                {
                    var source = action == "installZip" ? PickZip() : PickFolder();
                    if (source == null) return;
                    // A skill can run commands: confirmation is asked before installing it.
                    if (System.Windows.MessageBox.Show($"Install the skill in\n{source}\nfor your user? Skills can run commands; install only ones you trust.",
                            DilanCodeVS.Core.Product.Name, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No)
                        != System.Windows.MessageBoxResult.Yes) return;
                    Customizations.InstallSkill(source, home);
                }
                else
                {
                    // Only paths the list itself offered.
                    var item = Customizations.List(home, ProjectClaude(_package.Host.WorkspaceFolder)).FirstOrDefault(i => i.Path == path);
                    if (item == null) return;
                    if (action == "toggle") Customizations.SetEnabled(item.Path, !item.Enabled);
                    else if (action == "remove")
                    {
                        if (System.Windows.MessageBox.Show($"Remove the {item.Kind} '{item.Name}'? It is moved to a backup folder.", DilanCodeVS.Core.Product.Name,
                                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.No)
                            != System.Windows.MessageBoxResult.Yes) return;
                        var backup = Customizations.Remove(item, DilanCodeVS.Core.Product.DataPath("removed"));
                        PostTo(tab, "info", new { text = "Moved to " + backup });
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                PostTo(tab, "error", new { text = ex.Message });
            }
            PostSkills(tab);
        }

        private static string PickZip()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Skill archive (*.zip)|*.zip" };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        private static string PickFolder()
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "Folder that contains SKILL.md", ShowNewFolderButton = false })
                return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.SelectedPath : null;
        }

        private void OpenOrCreate(string path, string initial)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, initial);
            }
            _package.Host.OpenAtLine(path, 0);
        }

        /// <summary>Management subcommands of the CLI; none of them calls the model.</summary>
        private async System.Threading.Tasks.Task<string> RunCliAsync(string tab, params string[] args)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = _package.Host.WorkspaceFolder;
            // Plugins and the configuration of a folder can run code.
            if (folder == null || !ConfirmTrust(folder)) return "";
            var executable = _package.RequireClaude();
            var command = string.Join(" ", args.Select(ClaudeSession.Quote));
            var result = await RunAsync(executable, command, folder, !_package.Options.AllowApiKey);
            return result.output;
        }

        private static async System.Threading.Tasks.Task<(int code, string output)> RunAsync(string file, string arguments, string folder, bool subscriptionOnly)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var info = new ProcessStartInfo(file, arguments)
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            if (subscriptionOnly) DilanCodeVS.Core.Providers.ModelProvider.Apply(info.EnvironmentVariables, false);
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            using (var process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000))
                {
                    process.Kill();
                    return (-1, "The command took too long.");
                }
                var text = await output;
                return (process.ExitCode, string.IsNullOrWhiteSpace(text) ? await error : text);
            }
        }

        private async Task OpenCliTerminalAsync(string arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var executable = _package.RequireClaude();
            Process.Start(new ProcessStartInfo("cmd.exe", $"/s /k \"{ClaudeSession.Quote(executable)} {arguments}\"")
            {
                WorkingDirectory = _package.Host.WorkspaceFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = true,
            })?.Dispose();
        }

        private async Task PullAsync(string tab)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = _package.Host.WorkspaceFolder;
            // git can run repository hooks: only in trusted folders.
            if (folder == null || !ConfirmTrust(folder)) return;
            var (code, output) = await RunAsync("git.exe", "pull --ff-only", folder, false);
            PostTo(tab, "info", new { text = (code == 0 ? "git pull: " : "git pull failed (continuing without updating): ") + output.Trim() });
        }

        // ---------- build, warnings and exceptions ----------

        /// <summary>What the user turned on for when a turn changes files. Uses no quota.</summary>
        private async Task AfterEditsAsync(string tab)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = _package.Options;
            if (options.BuildAfterEdits && !await BuildAfterEditsAsync(tab)) return;
            if (options.RunTestsAfterEdits) await TestAfterEditsAsync(tab);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var command = options.CommandAfterTurn?.Trim();
            var folder = _package.Host.WorkspaceFolder;
            if (string.IsNullOrEmpty(command) || folder == null || !ConfirmTrust(folder)) return;
            var (code, output) = await RunAsync("cmd.exe", "/d /s /c \"" + command + "\"", folder, true);
            output = output.Trim();
            if (output.Length > 3000) output = "…" + output.Substring(output.Length - 3000);
            PostTo(tab, "info", new { text = $"{command} (exit code {code})\n{output}" });
        }

        private async Task TestAfterEditsAsync(string tab)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var tests = _package.Server.Tools.FirstOrDefault(t => t.Name == "runTests");
            if (tests == null) return;
            try
            {
                var result = await tests.InvokeAsync(new JObject(), _package.DisposalToken);
                PostTo(tab, "testResult", new { result });
            }
            catch (InvalidOperationException ex) { PostTo(tab, "info", new { text = ex.Message }); }
        }

        private async System.Threading.Tasks.Task<bool> BuildAfterEditsAsync(string tab)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var build = _package.Server.Tools.FirstOrDefault(t => t.Name == "buildSolution");
            if (build == null) return false;
            try
            {
                var result = await build.InvokeAsync(new JObject(), _package.DisposalToken);
                PostTo(tab, "buildResult", new { result });
                return (bool?)result["succeeded"] == true;
            }
            catch (InvalidOperationException ex)
            {
                PostTo(tab, "info", new { text = ex.Message });
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FlashInfo
        {
            public uint Size;
            public IntPtr Window;
            public uint Flags;
            public uint Count;
            public uint Timeout;
        }

        [DllImport("user32.dll")]
        private static extern bool FlashWindowEx(ref FlashInfo info);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        /// <summary>
        /// The sound Windows plays for its notifications (Settings > Sound > Notification), the one people know means
        /// "something is done"; the Asterisk sound when the scheme has none or it cannot be played.
        /// </summary>
        private static void PlayNotificationSound()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"AppEvents\Schemes\Apps\.Default\Notification.Default\.Current"))
                {
                    var file = Environment.ExpandEnvironmentVariables(key?.GetValue("") as string ?? "");
                    if (file.Length > 0 && System.IO.File.Exists(file))
                    {
                        new System.Media.SoundPlayer(file).Play();
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException || ex is InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine("[Dilan] notification sound: " + ex.Message);
            }
            System.Media.SystemSounds.Asterisk.Play();
        }

        /// <summary>The chat page has the keyboard focus (it says so on focus and blur).</summary>
        private bool _pageFocused;

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        /// <summary>The chat has the focus and Visual Studio (main or floating window) is the foreground window.</summary>
        private bool Watching()
        {
            if (!_pageFocused) return false;
            GetWindowThreadProcessId(GetForegroundWindow(), out var process);
            return process == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        }

        /// <summary>
        /// A question or a permission waits for the user: the panel is shown (in front of the other tabs of its group, or
        /// out of auto hide) without taking the focus from where the user is typing.
        /// </summary>
        private async Task BringPanelForwardAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            try
            {
                if (_package.FindToolWindow(typeof(DilanToolWindow), 0, false)?.Frame is Microsoft.VisualStudio.Shell.Interop.IVsWindowFrame frame)
                    frame.ShowNoActivate();
            }
            catch (Exception) { }
        }

        private async Task NotifyAsync(bool soundIfWatching = true)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_package.Options.PlaySound && (soundIfWatching || !Watching())) PlayNotificationSound();
            if (!_package.Options.Notify) return;
            var window = System.Windows.Application.Current?.MainWindow;
            if (window == null) return;
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (GetForegroundWindow() == handle) return;
            // FLASHW_TRAY | FLASHW_TIMERNOFG: flashes until the user comes back.
            var info = new FlashInfo { Window = handle, Flags = 2 | 12, Count = uint.MaxValue };
            info.Size = (uint)Marshal.SizeOf(typeof(FlashInfo));
            FlashWindowEx(ref info);
        }
    }
}
