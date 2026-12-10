using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>The chat panel: connects the web page with the Claude Code process.</summary>
    internal sealed partial class ChatControl : UserControl, IDisposable
    {
        private const string Origin = "https://claude-vs.invalid/";

        private readonly DilanCodePackage _package;
        private readonly WebView2 _web = new WebView2();
        private readonly Dictionary<string, Conversation> _conversations = new Dictionary<string, Conversation>();
        private readonly List<JObject> _queued = new List<JObject>();
        private bool _pageReady;
        private bool _initialized;
        private List<string> _files;
        private DateTime _filesAt;
        // Only one window saves the tabs and handles voice.
        private static ChatControl _primaryControl;
        private readonly bool _primary;

        public ChatControl(DilanCodePackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _primary = _primaryControl == null;
            if (_primary) _primaryControl = this;
            _package = package;
            Content = Layout();
            Loaded += OnLoaded;
            package.WorkspaceChanged += OnWorkspaceChanged;
            package.SelectionChanged += OnSelectionChanged;
            VSColorTheme.ThemeChanged += OnThemeChanged;
            ChangeReview.Instance.Changed += PostPending;
            package.ProviderChanged += OnProviderChanged;
            package.SettingsChanged += PostSettings;
            AgentTools.ConventionSuggested += OnConventionSuggested;
            if (_primary) ConnectVoice();
        }

        /// <summary>The agent proposes a convention: offered in the conversation of this window that is working, if any.</summary>
        private void OnConventionSuggested(string rule)
        {
            _package.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var tab = _conversations.FirstOrDefault(pair => pair.Value.Busy).Key;
                if (tab != null) OfferConvention(tab, rule, true);
            });
        }

        /// <summary>The card that offers to save a convention, unless it is saved already. The model's wording replaces Dilan's in a card still open.</summary>
        private void OfferConvention(string tab, string rule, bool fromModel = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _package.Host.WorkspaceFolder;
            if (folder != null && new[] { "CLAUDE.md", "CLAUDE.local.md" }.Any(name =>
                    File.Exists(Path.Combine(folder, name)) && Core.Prompts.Conventions.Contains(File.ReadAllText(Path.Combine(folder, name)), rule)))
                return;
            PostTo(tab, "conventionOffer", new { rule, hasFolder = folder != null, fromModel });
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_initialized) return;
            _initialized = true;
            _package.Run(InitializeWebAsync);
        }

        /// <summary>
        /// The page gets the keys of editing text. WebView2 first offers accelerator keys to the WPF control, which
        /// passes them on to Visual Studio; Visual Studio has Ctrl+A, Home, End, Page Up/Down and the like bound to its
        /// commands and keeps them, so they never reached the chat box. Handled again after the control's own handler,
        /// they go to the page. Alt combinations still belong to Visual Studio (menus, Alt+F4).
        /// </summary>
        private void KeepEditingKeys()
        {
            // The control raises the key as PreviewKeyDown/Up on itself and gives the browser the key only if nothing
            // marked it handled. The control is the last element of that route, so a handler here (also for keys already
            // handled) runs after Visual Studio's, whatever the order of the controller's own handlers.
            KeyEventHandler keep = (s, e) =>
            {
                if (IsEditingKey((uint)KeyInterop.VirtualKeyFromKey(e.Key == Key.System ? e.SystemKey : e.Key), Keyboard.Modifiers))
                    e.Handled = false;
            };
            _web.AddHandler(UIElement.PreviewKeyDownEvent, keep, true);
            _web.AddHandler(UIElement.PreviewKeyUpEvent, keep, true);

            // The control does not publish its CoreWebView2Controller; without it, everything works as before.
            var bridge = typeof(WebView2).GetField("m_webview2Base", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(_web);
            if (!(bridge?.GetType().GetProperty("CoreWebView2Controller", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                    ?.GetValue(bridge) is CoreWebView2Controller controller)) return;
            controller.AcceleratorKeyPressed += (s, e) =>
            {
                if (IsEditingKey(e.VirtualKey, Keyboard.Modifiers)) e.Handled = false;
            };
        }

        internal static bool IsEditingKey(uint virtualKey, ModifierKeys modifiers)
        {
            if ((modifiers & ModifierKeys.Alt) != 0) return false;
            const uint pageUp = 0x21, down = 0x28, back = 0x08, delete = 0x2E, a = 0x41;
            if (virtualKey >= pageUp && virtualKey <= down) return true;          // Page Up/Down, End, Home, the arrows
            if (virtualKey == back || virtualKey == delete) return true;
            return virtualKey == a && modifiers == ModifierKeys.Control;            // select all
        }

        private async Task InitializeWebAsync()
        {
            var data = DilanCodeVS.Core.Product.DataPath("WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(environment);
            KeepEditingKeys();

            var core = _web.CoreWebView2;
            var folder = Path.Combine(Path.GetDirectoryName(typeof(ChatControl).Assembly.Location), "Web");
            core.SetVirtualHostNameToFolderMapping("claude-vs.invalid", folder, CoreWebView2HostResourceAccessKind.Deny);
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            // The page is local: no SmartScreen checks against the internet.
            core.Settings.IsReputationCheckingRequired = false;
            // The page never navigates away; links open in the system browser.
            core.NavigationStarting += (s, e) =>
            {
                if (e.Uri.StartsWith(Origin, StringComparison.Ordinal)) return;
                e.Cancel = true;
                OpenExternal(e.Uri);
            };
            core.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            core.WebMessageReceived += (s, e) =>
            {
                if (!e.Source.StartsWith(Origin, StringComparison.Ordinal)) return;
                var message = JObject.Parse(e.WebMessageAsJson);
                _package.Run(() => HandleAsync(message));
            };
            core.Navigate(Origin + "index.html");
        }

        private static void OpenExternal(string uri)
        {
            if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
                Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }

        // ---------- C# -> page ----------

        private void Post(string type, object data = null)
        {
            var message = data == null ? new JObject() : JObject.FromObject(data);
            message["type"] = type;
            // The dispatcher keeps the messages in order whatever thread posts them; switching with JTF would not.
#pragma warning disable VSTHRD001
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_pageReady) _web.CoreWebView2.PostWebMessageAsJson(message.ToString(Formatting.None));
                else _queued.Add(message);
            });
#pragma warning restore VSTHRD001
        }

        public void Mention(string filePath, int? startLine, int endLine)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var mention = "@" + Relative(filePath);
            if (startLine != null)
                mention += startLine == endLine ? $"#L{startLine + 1}" : $"#L{startLine + 1}-{endLine + 1}";
            Post("insert", new { text = mention + " " });
            _web.Focus();
        }

        private string Relative(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var root = _package.Host.WorkspaceFolder;
            return root != null && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)
                ? path.Substring(root.Length + 1).Replace('\\', '/')
                : path;
        }

        private void OnSelectionChanged(SelectionInfo selection)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Post("selection", new
            {
                file = Path.GetFileName(selection.FilePath),
                lines = selection.IsEmpty ? 0 : selection.EndLine - selection.StartLine + (selection.EndCharacter > 0 ? 1 : 0),
            });
        }

        private void OnThemeChanged(ThemeChangedEventArgs e) => PostTheme();

        private void PostTheme()
        {
            string Css(ThemeResourceKey key)
            {
                var color = VSColorTheme.GetThemedColor(key);
                return $"#{color.R:x2}{color.G:x2}{color.B:x2}";
            }
            Post("theme", new
            {
                bg = Css(EnvironmentColors.ToolWindowBackgroundColorKey),
                fg = Css(EnvironmentColors.ToolWindowTextColorKey),
                border = Css(EnvironmentColors.ToolWindowBorderColorKey),
                input = Css(EnvironmentColors.ComboBoxBackgroundColorKey),
                muted = Css(EnvironmentColors.SystemGrayTextColorKey),
            });
        }

        // ---------- page -> C# ----------

        private Conversation For(string tab)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!_conversations.TryGetValue(tab, out var conversation))
            {
                conversation = new Conversation(_package, (type, data) => PostTo(tab, type, data), ConfirmTrust);
                Observe(tab, conversation);
                _conversations[tab] = conversation;
            }
            return conversation;
        }

        private void PostTo(string tab, string type, object data)
        {
            var message = data == null ? new JObject() : JObject.FromObject(data);
            message["tab"] = tab;
            Post(type, message);
        }

        private void PostSettings()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var options = _package.Options;
            Post("settings", new
            {
                mode = options.PermissionMode,
                model = options.Model,
                folder = _package.Host.WorkspaceFolder,
                allowBypass = options.AllowBypassPermissions,
                cliMissing = !_package.UsesBuiltInAgent && ClaudeLocator.Find(options.ClaudePath) == null,
                engine = _package.UsesBuiltInAgent ? "native" : "cli",
                provider = DilanCodeVS.Core.Providers.ModelProvider.Current.Kind.ToString(),
                providerLabel = DilanCodeVS.Core.Providers.ModelProvider.Current.Label,
                providers = ProvidersForChat(out var activeProvider),
                activeProvider,
                // Null until the preferences kept by the page in older versions have been imported.
                prefs = options.PanelPrefsImported
                    ? new { ctrlEnter = options.SendWithCtrlEnter, thinking = options.ShowThinking, pinned = options.PinCurrentRequest, zoom = Math.Min(150, Math.Max(80, options.ChatTextSize)) }
                    : null,
            });
        }

        /// <summary>
        /// With the Claude provider, tells the page whether Claude Code is signed in, so a new user sees how to
        /// sign in before the first message fails.
        /// </summary>
        private async Task PostAccountAsync()
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!DilanCodeVS.Core.Providers.ModelProvider.Current.IsClaude || _package.FindClaude() == null) return;
                var account = await _package.GetClaudeAccountAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (account != null) Post("account", new { loggedIn = account.LoggedIn, summary = account.Summary });
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[Dilan] account: " + ex.Message); }
        }

        private async Task HandleAsync(JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var tab = (string)message["tab"];
            switch ((string)message["type"])
            {
                case "ready":
                    _pageReady = true;
                    PostTheme();
                    PostSettings();
                    foreach (var queued in _queued) _web.CoreWebView2.PostWebMessageAsJson(queued.ToString(Formatting.None));
                    _queued.Clear();
                    var current = _package.Host.ReadSelection();
                    if (current != null) OnSelectionChanged(current);
                    PostRestore();
                    PostPending();
                    _ = PostAccountAsync();
                    break;
                case "open":
                    StartIfTrusted(For(tab));
                    break;
                case "send":
                    if ((bool?)message["voice"] != true) _spokenTabs.Remove(tab);
                    await SendAsync(tab, message);
                    break;
                case "stop":
                    await For(tab).InterruptAsync();
                    break;
                case "close":
                    if (_conversations.TryGetValue(tab, out var closing))
                    {
                        _conversations.Remove(tab);
                        closing.Dispose();
                        SaveTabs();
                    }
                    break;
                case "listSessions":
                    ListSessions();
                    break;
                case "resume":
                    Resume(tab, (string)message["id"]);
                    break;
                case "setMode":
                    await For(tab).SetModeAsync((string)message["mode"]);
                    break;
                case "setModel":
                    await For(tab).SetModelAsync((string)message["model"]);
                    break;
                case "permission":
                    For(tab).Respond((string)message["id"], message);
                    break;
                case "rewind":
                    try { await For(tab).RewindAsync((string)message["messageId"], (bool)message["dryRun"]); }
                    catch (Exception ex) { PostTo(tab, "error", new { text = "Could not undo: " + ex.Message }); }
                    break;
                case "openFile":
                {
                    var path = (string)message["path"];
                    var root = _package.Host.WorkspaceFolder;
                    if (root != null && !Path.IsPathRooted(path)) path = Path.Combine(root, path);
                    _package.Host.OpenAtLine(path, (int?)message["line"] ?? 0);
                    break;
                }
                case "searchFiles":
                    await SearchFilesAsync((string)message["query"], (int)message["seq"]);
                    break;
                case "voice":
                    // Windows dictation types wherever the focus is.
                    if (_package.Options.VoiceInteraction == VoiceInteraction.WindowsDictation) _web.Focus();
                    await HandleVoiceAsync("voice", tab, message);
                    break;
                case "voiceSent":
                case "voiceOpenSettings":
                case "voiceSet":
                case "voiceDownload":
                case "voiceCancel":
                case "voiceDelete":
                    await HandleVoiceAsync((string)message["type"], tab, message);
                    break;
                default:
                    await HandlePanelAsync((string)message["type"], tab, message);
                    break;
                case "terminal":
                    await _package.OpenTerminalAsync(tab != null && _conversations.TryGetValue(tab, out var open) ? open.SessionId : null);
                    break;
            }
        }

        private async Task SendAsync(string tab, JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            try
            {
                var provider = DilanCodeVS.Core.Providers.ModelProvider.Current;
                if (provider != null) DilanCodeVS.Core.Providers.ProviderCost.Check(provider.Kind, provider.BaseUrl, provider.Model);
                var content = new JArray();
                foreach (var image in message["images"] as JArray ?? new JArray())
                    content.Add(new JObject
                    {
                        ["type"] = "image",
                        ["source"] = new JObject { ["type"] = "base64", ["media_type"] = image["mediaType"], ["data"] = image["data"] },
                    });
                var text = (string)message["text"] ?? "";
                if (text.Length > 0) content.Add(new JObject { ["type"] = "text", ["text"] = text });

                // The IDE block goes after the text so /... commands stay first.
                if ((bool?)message["includeContext"] == true && !text.StartsWith("/", StringComparison.Ordinal))
                {
                    var context = await IdeContextAsync();
                    if (context != null) content.Add(new JObject { ["type"] = "text", ["text"] = context });
                }
                // What Dilan gathered for a menu request (the run of a test before Explain, Debug or Fix).
                if (message["extra"] is JValue extra && extra.Type == JTokenType.String && ((string)extra).Length > 0)
                    content.Add(new JObject { ["type"] = "text", ["text"] = (string)extra });
                if (!text.StartsWith("/", StringComparison.Ordinal))
                    foreach (var block in await ExpandReferencesAsync(text))
                        content.Add(new JObject { ["type"] = "text", ["text"] = block });
                // After a long IDE block small models answered in another language (Gemma in Italian to a question in Spanish):
                // the user's own words, last, say which one. Blocks that start with < are not drawn in the chat.
                // A message that may state a rule of the project: the reminder to offer saving it, next to the message.
                string offerRule = null;
                if (Core.Prompts.Conventions.MayTeach(text) && !text.StartsWith("/", StringComparison.Ordinal))
                {
                    content.Add(new JObject { ["type"] = "text", ["text"] = Core.Prompts.Conventions.Reminder });
                    // Offered by Dilan from the user's own words, whatever the model does (a small one ignores the reminder).
                    offerRule = Core.Prompts.Conventions.FromMessage(text);
                }
                if (content.Count > 1 && text.Length > 0 && !text.StartsWith("/", StringComparison.Ordinal))
                    content.Add(new JObject { ["type"] = "text", ["text"] = Core.Prompts.UserIntent.LanguageReminder(text) });
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (offerRule != null) OfferConvention(tab, offerRule);

                _package.Host.SaveAll();
                var conversation = For(tab);
                if (conversation.SessionId == null && _package.Options.PullBeforeFirstPrompt) await PullAsync(tab);
                // Explain and Debug investigate: the agent proposes the change, the user applies it with "Fix it".
                conversation.ReadOnlyTurn = (bool?)message["readOnly"] == true;
                // A review must leave its findings where the user sees them (reportFindings), not only in the text.
                conversation.RequiredTool = (string)message["requireTool"];
                // A question gets an answer (cause, evidence, the change it would make), not edits.
                conversation.QuestionTurn = Core.Prompts.UserIntent.IsQuestion(text);
                await conversation.SendAsync(content, (string)message["messageId"]);
            }
            catch (Exception ex)
            {
                PostTo(tab, "error", new { text = ex.Message });
                PostTo(tab, "busy", new { busy = false });
            }
        }

        /// <summary>Sends a request from a Visual Studio menu to the active tab.</summary>
        public void Ask(string prompt) => Post("prompt", new { text = prompt });

        /// <summary>
        /// A request that starts from what Visual Studio shows (extra: the evidence). readOnly: it investigates and ends with Fix it,
        /// which sends <paramref name="followUp"/> in the same conversation.
        /// </summary>
        internal void AskWith(string text, string extra, bool readOnly, string followUp) =>
            Post("prompt", new { text, extra, readOnly, followUp = readOnly ? followUp : null });

        // ---------- remote control (development, see RemoteControl) ----------

        /// <summary>Sends a prompt as if the user typed it, in the active tab or in a new one.</summary>
        internal void RemoteAsk(string text, bool newTab, string effort = null, string mode = null) => Post("remote", new { text, newTab, effort, mode });

        internal void RemoteNightShift(JArray tasks) => Post("nightShift", new { tasks });

        internal bool RemoteAnswer(string id, bool allow, string reason = null)
        {
            foreach (var conversation in _conversations.Values)
                if (conversation.HasPermission(id))
                {
                    conversation.Respond(id, new JObject { ["id"] = id, ["allow"] = allow, ["reason"] = allow ? null : reason ?? "Rejected remotely." });
                    return true;
                }
            return false;
        }

        internal async System.Threading.Tasks.Task RemoteStopAsync()
        {
            foreach (var conversation in _conversations.Values.ToList()) await conversation.InterruptAsync();
        }

        internal JArray RemoteTabs() => new JArray(_conversations.Select(pair => new JObject
        {
            ["tab"] = pair.Key,
            ["busy"] = pair.Value.Busy,
            ["sessionId"] = pair.Value.SessionId,
            ["mode"] = pair.Value.Mode,
            ["lastResult"] = pair.Value.LastResult,
            ["permissions"] = pair.Value.PendingPermissions(),
        }));
        /// <summary>
        /// What the user is doing in Visual Studio (file, caret, code on screen, mouse, problems, build, debugger and
        /// output) for the agent. Only the open file or the selection if the full state is not available.
        /// </summary>
        private async System.Threading.Tasks.Task<string> IdeContextAsync()
        {
            var tools = AgentTools.Instance;
            if (tools != null)
            {
                try
                {
                    using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8)))
                        return await tools.IdeStateAsync(timeout.Token);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* the short form below */ }
                finally { await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(); }
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var selection = _package.Host.ReadSelection();
            if (selection == null) return null;
            if (selection.IsEmpty)
                return $"<ide_opened_file>The user has the file {selection.FilePath} open in Visual Studio. It may or may not be related to the request.</ide_opened_file>";
            var text = selection.Text.Length > 20000 ? selection.Text.Substring(0, 20000) + "\n[truncated]" : selection.Text;
            return $"<ide_selection>The user selected lines {selection.StartLine + 1} to {selection.EndLine + 1} of {selection.FilePath}:\n{text}\n</ide_selection>";
        }

        /// <summary>Starts the process now to have commands and models, without asking anything when the panel opens.</summary>
        private void StartIfTrusted(Conversation conversation)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _package.Host.WorkspaceFolder;
            if (folder == null || !IsTrusted(folder)) return;
            if (_package.UsesBuiltInAgent ? DilanCodeVS.Core.Providers.ModelProvider.Current.IsClaude : ClaudeLocator.Find(_package.Options.ClaudePath) == null) return;
            conversation.EnsureSession();
        }
        private bool IsTrusted(string folder) =>
            _package.Options.TrustedFolders.Split('|').Contains(folder, StringComparer.OrdinalIgnoreCase);

        // In -p mode the CLI does not show its trust dialog, so the plugin asks:
        // the hooks and settings of a folder can run commands.
        private bool ConfirmTrust(string folder)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var options = _package.Options;
            var trusted = options.TrustedFolders.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            if (IsTrusted(folder)) return true;

            var answer = MessageBox.Show(
                $"Do you trust the files in this folder?\n\n{folder}\n\nThe agent will be able to read, edit and run files in it, and Claude Code will apply its settings and hooks.",
                DilanCodeVS.Core.Product.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return false;
            options.TrustedFolders = string.Join("|", trusted.Concat(new[] { folder }));
            options.SaveSettingsToStorage();
            return true;
        }

        private void ListSessions()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _package.Host.WorkspaceFolder;
            var state = folder == null ? new PanelState() : State(folder);
            var all = folder == null ? new SessionSummary[0] : SessionHistory.List(folder, 200).ToArray();
            var days = _package.Options.ArchiveAfterDays;
            if (folder != null && state.ArchiveOld(all, days, DateTime.UtcNow)) TrySave(state, folder);
            Post("sessions", new
            {
                archived = state.Archived.Count,
                // Archived ones open in a tab: Clear all keeps them too, and says how many.
                archivedOpen = state.Archived.Count(IsOpen),
                sessions = state.Decorate(all).Select(s => new
                {
                    id = s.Id, title = s.Title, date = s.LastWriteUtc.ToLocalTime().ToString("g"),
                    group = state.Groups.TryGetValue(s.Id, out var group) ? group : "",
                    // Open in a tab: shown apart, cannot be deleted until the tab is closed, a click goes to its tab.
                    tab = TabOf(s.Id),
                }),
            });
        }

        private void Resume(string tab, string sessionId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _package.Host.WorkspaceFolder;
            if (folder == null) return;
            var conversation = For(tab);
            conversation.Dispose();
            conversation.Resume(sessionId);
            PostHistory(tab, folder, sessionId);
            StartIfTrusted(conversation);
            SaveTabs();
        }
        private async Task SearchFilesAsync(string query, int seq)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var root = _package.Host.WorkspaceFolder;
            if (root == null) return;

            if (_files == null || DateTime.UtcNow - _filesAt > TimeSpan.FromSeconds(30))
            {
                _files = await Task.Run(() => EnumerateFiles(root));
                _filesAt = DateTime.UtcNow;
            }
            var matches = _files
                .Where(f => f.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(f => Path.GetFileName(f).StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => f.Length)
                .Take(20)
                .ToList();
            Post("files", new { seq, files = matches });
        }

        private static List<string> EnumerateFiles(string root)
        {
            var skip = new HashSet<string>(new[] { ".git", ".vs", "bin", "obj", "node_modules", "packages" }, StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0 && result.Count < 20000)
            {
                var directory = pending.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory))
                        result.Add(file.Substring(root.Length + 1).Replace('\\', '/'));
                    foreach (var child in Directory.EnumerateDirectories(directory))
                        if (!skip.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            return result;
        }

        private void CloseAll()
        {
            foreach (var conversation in _conversations.Values.ToList()) conversation.Dispose();
            _conversations.Clear();
        }

        private void OnWorkspaceChanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _files = null;
            CloseAll();
            Post("workspace");
            PostSettings();
            PostRestore();
        }

        public void Dispose()
        {
            ChangeReview.Instance.Changed -= PostPending;
            AgentTools.ConventionSuggested -= OnConventionSuggested;
            _package.ProviderChanged -= OnProviderChanged;
            _package.SettingsChanged -= PostSettings;
            if (_primary)
            {
                DisconnectVoice();
                _primaryControl = null;
            }
            _package.WorkspaceChanged -= OnWorkspaceChanged;
            _package.SelectionChanged -= OnSelectionChanged;
            VSColorTheme.ThemeChanged -= OnThemeChanged;
            CloseAll();
            _web.Dispose();
        }
    }
}
