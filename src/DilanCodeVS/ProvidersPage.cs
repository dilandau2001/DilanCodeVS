using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DilanCodeVS.Core.Providers;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>
    /// "Providers and models" block of the settings window: the list of providers (Claude always first), the
    /// details of the selected one and its models. Works on a copy that is saved with OK or Apply.
    /// </summary>
    internal sealed class ProvidersPage : UserControl
    {
        private readonly DilanCodePackage _package;
        private readonly Action<string, string, string> _help;
        private readonly string _original;
        private readonly ProviderConfiguration _configuration;

        private readonly ListBox _list = new ListBox { MinWidth = 210, MinHeight = 220 };
        private readonly StackPanel _details = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        private bool _loading;

        /// <summary>Proxy password typed in this window (null: unchanged); encrypted when saved.</summary>
        private string _typedProxyPassword;
        private CancellationTokenSource _proxyTest;

        /// <summary>Marker of the "Network and proxy" entry of the list.</summary>
        private static readonly object ProxyEntry = new object();

        /// <summary>Keys typed in this window, by provider id; encrypted when saved.</summary>
        private readonly System.Collections.Generic.Dictionary<string, string> _typedKeys = new System.Collections.Generic.Dictionary<string, string>();

        public ProvidersPage(DilanCodePackage package, Action<string, string, string> help)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package = package;
            _help = help;
            _configuration = package.ProviderConfiguration;
            _original = _configuration.Save();

            var layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var left = new StackPanel();
            left.Children.Add(new TextBlock { Text = "Providers and models", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            left.Children.Add(_list);
            var listButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var add = Button("Add…", null);
            add.Click += (s, e) => ShowPresets(add);
            var remove = Button("Remove", RemoveSelected);
            listButtons.Children.Add(add);
            listButtons.Children.Add(remove);
            left.Children.Add(listButtons);
            Tip(add, "Add a provider", "Starts from a known provider (local servers, Anthropic API, OpenAI, Gemini, Mistral, DeepSeek, Groq, OpenRouter) or from any server with the OpenAI or Anthropic API.");
            Tip(remove, "Remove the provider", "Removes the selected provider and its API key. Claude cannot be removed.");
            layout.Children.Add(left);

            var scroll = new ScrollViewer { Content = _details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetColumn(scroll, 1);
            layout.Children.Add(scroll);
            Content = layout;

            _list.SelectionChanged += (s, e) => ShowDetails();
            Fill(_configuration.Active.Id);
        }

        private ProviderProfile Selected => (_list.SelectedItem as ListBoxItem)?.Tag as ProviderProfile;

        private void Fill(string selectId)
        {
            _list.Items.Clear();
            foreach (var provider in _configuration.Providers)
            {
                var label = provider.Name + (provider.Id == _configuration.ActiveId ? "  (in use)" : "");
                _list.Items.Add(new ListBoxItem { Content = label, Tag = provider, Padding = new Thickness(6, 4, 6, 4) });
            }
            _list.Items.Add(new ListBoxItem { Content = "Network and proxy", Tag = ProxyEntry, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 8, 0, 0), FontStyle = FontStyles.Italic });
            _list.SelectedItem = _list.Items.Cast<ListBoxItem>().FirstOrDefault(i => (i.Tag as ProviderProfile)?.Id == selectId) ?? _list.Items[0];
        }

        private void ShowPresets(Button anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            foreach (var preset in ProviderConfiguration.Presets)
            {
                var item = new MenuItem { Header = preset.Name, ToolTip = preset.Note };
                item.Click += (s, e) => AddProvider(preset);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private void AddProvider(ProviderPreset preset)
        {
            var provider = new ProviderProfile
            {
                Name = preset.Url.Length > 0 ? ProviderConfiguration.NameFor(preset.Kind, preset.Url) : "New provider",
                Kind = preset.Kind,
                BaseUrl = preset.Url,
            };
            // Two providers can share a server (for example two OpenAI keys): the name tells them apart.
            if (_configuration.Providers.Any(p => p.Name == provider.Name)) provider.Name += " " + (_configuration.Providers.Count(p => p.Name.StartsWith(provider.Name)) + 1);
            _configuration.Providers.Add(provider);
            Fill(provider.Id);
            _help(preset.Name, preset.Note + (preset.NeedsKey ? " Paste your API key, then use Get models from the server." : " Use Get models from the server to list what it offers."), null);
        }

        private void RemoveSelected()
        {
            var provider = Selected;
            if (provider == null || provider.IsClaude) return;
            _configuration.Providers.Remove(provider);
            _typedKeys.Remove(provider.Id);
            if (_configuration.ActiveId == provider.Id) _configuration.ActiveId = ProviderConfiguration.ClaudeId;
            Fill(_configuration.ActiveId);
        }

        private void ShowDetails()
        {
            _details.Children.Clear();
            _proxyTest?.Cancel();
            if (ReferenceEquals((_list.SelectedItem as ListBoxItem)?.Tag, ProxyEntry))
            {
                _loading = true;
                try { ShowProxy(); }
                finally { _loading = false; }
                return;
            }
            var provider = Selected;
            if (provider == null) return;
            _loading = true;
            try
            {
                Title(provider.Name);
                var use = Button(provider.Id == _configuration.ActiveId ? "In use" : "Use this provider", () =>
                {
                    _configuration.ActiveId = provider.Id;
                    Fill(provider.Id);
                });
                use.IsEnabled = provider.Id != _configuration.ActiveId;
                use.HorizontalAlignment = HorizontalAlignment.Left;
                use.Margin = new Thickness(0, 0, 0, 12);
                _details.Children.Add(use);
                Tip(use, "Use this provider", "New messages go to this provider after OK or Apply. Open conversations continue with it from their next message.");

                if (provider.IsClaude)
                {
                    ShowClaudeAccount();
                    var claudeProxy = new CheckBox { Content = "Send Claude Code through the proxy of Network and proxy", IsChecked = provider.UseProxy, Margin = new Thickness(0, 4, 0, 10) };
                    claudeProxy.Checked += (s, e) => provider.UseProxy = true;
                    claudeProxy.Unchecked += (s, e) => provider.UseProxy = false;
                    _details.Children.Add(claudeProxy);
                    Tip(claudeProxy, "Claude Code and the proxy",
                        "Off: Claude Code uses the proxy of the environment (HTTPS_PROXY), as in a terminal. On: Dilan gives it the proxy of Network and proxy in HTTPS_PROXY, " +
                        "with the user and password if you set them. Claude Code cannot use the Windows user (NTLM) with a proxy: in that case use a user and password, or ask for a proxy without authentication.");
                    return;
                }

                var name = Text("Name", provider.Name, v => { provider.Name = v; RefreshLabel(provider); },
                    "A name to recognise this provider in the chat combos.");
                var kind = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
                kind.Items.Add("Anthropic API (direct)");
                kind.Items.Add("OpenAI API (through the local bridge)");
                kind.SelectedIndex = provider.Kind == ProviderKind.OpenAICompatible ? 1 : 0;
                kind.SelectionChanged += (s, e) => provider.Kind = kind.SelectedIndex == 1 ? ProviderKind.OpenAICompatible : ProviderKind.AnthropicCompatible;
                Field("API of the server", kind, "API of the server",
                    "Anthropic API: LM Studio, Ollama, the Anthropic API and gateways that offer /v1/messages; the agent talks to them directly. OpenAI API: OpenAI, Gemini, Mistral, DeepSeek, Groq, OpenRouter, vLLM, llama.cpp; a local bridge translates the requests.");
                Text("Server address", provider.BaseUrl, v => provider.BaseUrl = v.Trim(),
                    "For example http://localhost:1234 (LM Studio), http://localhost:11434 (Ollama), https://api.anthropic.com or https://api.openai.com/v1.");

                var key = new PasswordBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                key.PasswordChanged += (s, e) => _typedKeys[provider.Id] = key.Password;
                var hasKey = provider.ProtectedKey.Length > 0;
                Field(hasKey ? "API key (saved; type to replace it)" : "API key", key, "API key",
                    "Stored encrypted for your Windows user (DPAPI) and only sent to this server. Local servers do not need one. Paid APIs bill the requests to this key. Your Claude login is never sent to other providers.");
                if (hasKey)
                {
                    var forget = Button("Forget the saved key", () => { provider.ProtectedKey = ""; _typedKeys.Remove(provider.Id); ShowDetails(); });
                    forget.HorizontalAlignment = HorizontalAlignment.Left;
                    forget.Margin = new Thickness(0, -6, 0, 12);
                    _details.Children.Add(forget);
                }

                // Paid models: off until the user turns them on (one switch for every provider).
                if (ProviderCost.IsPaid(provider.Kind, provider.BaseUrl, "") || provider.Models.Any(m => ProviderCost.IsPaid(provider.Kind, provider.BaseUrl, m)))
                {
                    var free = provider.Models.Count(m => !ProviderCost.IsPaid(provider.Kind, provider.BaseUrl, m));
                    var paid = new CheckBox
                    {
                        Content = "Allow paid models (billed per use to your key; for every provider)",
                        IsChecked = _configuration.AllowPaid,
                        Margin = new Thickness(0, 4, 0, 4),
                    };
                    paid.Checked += (s, e) => { _configuration.AllowPaid = true; ShowDetails(); };
                    paid.Unchecked += (s, e) => { _configuration.AllowPaid = false; ShowDetails(); };
                    _details.Children.Add(paid);
                    Tip(paid, "Allow paid models",
                        "Off: Dilan only offers and uses free models: your Claude account, models on this computer, your company server, :free models of OpenRouter and Gemma in the Gemini API. " +
                        "Paid ones do not appear in the chat and no request is sent to them. On: every model of this provider can be used, and each request is billed to your key.");
                    if (!_configuration.AllowPaid)
                        Paragraph(free == 0
                            ? "Paid models are off: none of the models of this provider is free, so the chat does not offer it."
                            : $"Paid models are off: the chat only offers the {free} free model{(free == 1 ? "" : "s")} of this provider.");
                }

                // Models
                _details.Children.Add(new TextBlock { Text = "Models", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) });
                var models = new ListBox { Height = 120, Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var model in provider.Models) models.Items.Add(model);
                _details.Children.Add(models);
                Tip(models, "Models", "The models offered for this provider in the chat. The one in use is used for everything: chat, subagents, inline chat and suggestions.");
                var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
                status.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);

                var modelRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
                var newModel = new TextBox { Width = 220 };
                var addModel = Button("Add", () =>
                {
                    var id = newModel.Text.Trim();
                    if (id.Length == 0 || provider.Models.Contains(id)) return;
                    provider.Models.Add(id);
                    if (provider.Model.Length == 0) provider.Model = id;
                    ShowDetails();
                });
                var removeModel = Button("Remove", () =>
                {
                    if (!(models.SelectedItem is string id)) return;
                    provider.Models.Remove(id);
                    if (provider.Model == id) provider.Model = provider.Models.FirstOrDefault() ?? "";
                    ShowDetails();
                });
                var fetch = Button("Get models from the server", null);
                fetch.Click += (s, e) => _package.JoinableTaskFactory.RunAsync(async () =>
                {
                    fetch.IsEnabled = false;
                    status.Text = "Asking the server…";
                    try
                    {
                        var settings = provider.ToSettings(KeyOf(provider));
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                        {
                            var list = await ProviderModels.ListAsync(settings, timeout.Token);
                            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                            // Ids saved by earlier versions, which asked OpenRouter in Anthropic's format: "anthropic/<id>[1m]".
                            foreach (var old in provider.Models.Where(m => ProviderModels.IsAnthropicFormatOf(m, list)).ToList())
                            {
                                provider.Models.Remove(old);
                                if (provider.Model == old) provider.Model = ProviderModels.WithoutAnthropicFormat(old);
                            }
                            foreach (var id in list) if (!provider.Models.Contains(id)) provider.Models.Add(id);
                            if (provider.Model.Length == 0 && provider.Models.Count > 0) provider.Model = provider.Models[0];
                            ShowDetails();
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        status.Text = "Could not list the models: " + ex.Message;
                        fetch.IsEnabled = true;
                    }
                }).FileAndForget("dilan/listModels");
                newModel.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { addModel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); e.Handled = true; } };
                modelRow.Children.Add(newModel);
                modelRow.Children.Add(addModel);
                modelRow.Children.Add(removeModel);
                _details.Children.Add(modelRow);
                fetch.HorizontalAlignment = HorizontalAlignment.Left;
                fetch.Margin = new Thickness(0, 6, 0, 0);
                _details.Children.Add(fetch);
                _details.Children.Add(status);
                Tip(newModel, "Add a model", "Type a model id as the server names it, for example gpt-5 or google/gemma-4-12b-qat, and press Add.");
                Tip(fetch, "Get models from the server", "Asks the server for its models (GET /models) and adds them to the list. Needs the address and, for paid APIs, the key. It is not a model request and costs nothing.");

                var inUse = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var model in provider.Models) inUse.Items.Add(model);
                inUse.SelectedItem = provider.Model;
                inUse.SelectionChanged += (s, e) => { if (inUse.SelectedItem is string id) provider.Model = id; };
                Field("Model in use", inUse, "Model in use", "The model used with this provider until you pick another one in the chat.");

                // Company network
                _details.Children.Add(new TextBlock { Text = "Network", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
                var proxy = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                proxy.Items.Add("Direct, without proxy");
                proxy.Items.Add("Through the proxy (" + _configuration.Proxy.Describe() + ")");
                proxy.SelectedIndex = provider.UseProxy ? 1 : 0;
                proxy.SelectionChanged += (s, e) => provider.UseProxy = proxy.SelectedIndex == 1;
                Field("Connection to the server", proxy, "Connection to the server",
                    "Direct: the server is reached without proxy, even if Windows or HTTPS_PROXY define one (usual for a server in the company network). " +
                    "Through the proxy: as configured in Network and proxy (at the end of the list), usual for internet APIs such as OpenAI or the Anthropic API.");
                Text("Internal CA certificate", provider.CaCertificateFile, v => provider.CaCertificateFile = v.Trim(),
                    "PEM or DER file of the company's certificate authority, if the server uses HTTPS with its own certificate. Empty: the Windows certificate store.");
                Text("Max output tokens", provider.MaxOutputTokens == 0 ? "" : provider.MaxOutputTokens.ToString(),
                    v => provider.MaxOutputTokens = int.TryParse(v, out var n) && n > 0 ? n : 0,
                    "Limit for each reply. Empty: what the agent asks for (up to 32k). Set it, for example to 8192, if the server rejects requests because max_tokens exceeds its context.");
                Text("Context window (tokens)", provider.ContextWindow == 0 ? "" : provider.ContextWindow.ToString(),
                    v => provider.ContextWindow = int.TryParse(v, out var n) && n > 0 ? n : 0,
                    "How many tokens the model takes in a request (for example 200000). Empty: asked of the server when it says it (LM Studio, vLLM, OpenRouter), else 128k for a remote server and 64k for a local one. The built-in agent summarizes the conversation at 75% of it.");
                _ = name;
            }
            finally { _loading = false; }
        }

        /// <summary>The Claude provider: what it is, whether the account is signed in and how to sign in.</summary>
        private void ShowClaudeAccount()
        {
            Paragraph("Uses Claude Code with your Claude account. Nothing is billed apart from your plan (Pro, Max, Team or Enterprise include Claude Code).");

            var status = new TextBlock { Text = "Checking the account…", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
            _details.Children.Add(status);
            var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            _details.Children.Add(buttons);

            var steps = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            steps.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            _details.Children.Add(steps);
            Paragraph("The model of each conversation is chosen in the chat (Default, Opus, Sonnet, Haiku). The initial model, the path of claude.exe and another account folder are in the Claude block.");

            void Refresh() => _package.JoinableTaskFactory.RunAsync(RefreshAsync).FileAndForget("dilan/claudeAccount");

            async System.Threading.Tasks.Task RefreshAsync()
            {
                status.Text = "Checking the account…";
                buttons.Children.Clear();
                steps.Text = "";
                var installed = _package.FindClaude() != null;
                var account = installed ? await _package.GetClaudeAccountAsync() : null;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                if (!installed)
                {
                    status.Text = "Claude Code is not installed.";
                    steps.Text = "1. Install Claude Code with the guide (on Windows: irm https://claude.ai/install.ps1 | iex in PowerShell).\n2. Come back here and press Sign in.\nIf it is installed somewhere unusual, set its path in the Claude block. Other providers and local models do not need it: they use Dilan's built-in agent.";
                    AddButton(buttons, "Open the installation guide", () => Process(InstallGuide),
                        "Installation guide", "Opens the official Claude Code setup page in your browser.");
                }
                else if (account == null)
                {
                    status.Text = "Could not ask Claude Code for the account.";
                    steps.Text = "Try again. If it keeps failing, use ⋯ > Diagnose Claude Code in the chat.";
                }
                else if (!account.LoggedIn)
                {
                    status.Text = "Not signed in to a Claude account.";
                    steps.Text = "Press Sign in: a console opens and then your browser, where you sign in with your Claude account. When the console says it is done, close it and press Check again.";
                    AddButton(buttons, "Sign in with your Claude account…", SignIn,
                        "Sign in", "Runs 'claude auth login' in a console window. Your browser opens to sign in at claude.ai; the CLI keeps the login, Dilan never sees your password.");
                }
                else
                {
                    status.Text = account.Summary;
                    AddButton(buttons, "Use another account…", SignIn,
                        "Use another account", "Signs in again with a different Claude account. The new login replaces the current one for Claude Code everywhere on this computer.");
                    AddButton(buttons, "Sign out", () => _package.JoinableTaskFactory.RunAsync(async () =>
                    {
                        if (MessageBox.Show(Window.GetWindow(this), "Sign out of Claude Code on this computer? Claude Code in the terminal and in other editors will also be signed out.",
                                DilanCodeVS.Core.Product.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                        await _package.SignOutOfClaudeAsync();
                        Refresh();
                    }).FileAndForget("dilan/signOut"), "Sign out", "Runs 'claude auth logout'. Claude Code is signed out on this computer, not only in Visual Studio.");
                }
                AddButton(buttons, "Check again", Refresh, "Check again", "Asks Claude Code again whether it is signed in, for example after signing in.");
            }

            void SignIn()
            {
                try { _package.SignInToClaude(); }
                catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, DilanCodeVS.Core.Product.Name, MessageBoxButton.OK, MessageBoxImage.Warning); }
            }

            Refresh();
        }

        private static void Process(string url) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

        private const string InstallGuide = DilanCodePackage.InstallGuide;

        private void AddButton(Panel panel, string text, Action click, string helpTitle, string help)
        {
            var button = Button(text, click);
            button.Margin = new Thickness(0, 0, 8, 6);
            panel.Children.Add(button);
            Tip(button, helpTitle, help);
        }

        private void RefreshLabel(ProviderProfile provider)
        {
            if (_loading) return;
            var item = _list.Items.Cast<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, provider));
            if (item != null) item.Content = provider.Name + (provider.Id == _configuration.ActiveId ? "  (in use)" : "");
        }

        /// <summary>The key typed in this window or, if none, the saved one.</summary>
        private string KeyOf(ProviderProfile provider) =>
            _typedKeys.TryGetValue(provider.Id, out var typed) && typed.Length > 0 ? typed : SecretStore.Unprotect(provider.ProtectedKey);

        internal bool Validate(out string problem)
        {
            foreach (var provider in _configuration.Providers.Where(p => !p.IsClaude))
            {
                if (!Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                {
                    problem = $"'{provider.Name}': enter the server address, for example http://localhost:1234.";
                    return false;
                }
                if (provider.CaCertificateFile.Length > 0)
                {
                    try { ProviderHttp.LoadCertificate(provider.CaCertificateFile).Dispose(); }
                    catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is FormatException
                                               || ex is System.Security.Cryptography.CryptographicException)
                    {
                        problem = $"'{provider.Name}': could not read the certificate: {ex.Message}";
                        return false;
                    }
                }
            }
            var proxyProblem = _configuration.Proxy.Problem();
            if (proxyProblem != null && (_configuration.Proxy.Mode == ProxyMode.Manual || _configuration.Providers.Any(p => p.UseProxy)))
            {
                problem = "Network and proxy: " + proxyProblem;
                return false;
            }
            var active = _configuration.Active;
            if (!active.IsClaude && active.Model.Length == 0)
            {
                problem = $"'{active.Name}' is in use but has no model. Add one or get them from the server.";
                return false;
            }
            problem = null;
            return true;
        }

        /// <summary>Saves the providers if anything changed; open conversations then restart with the active one.</summary>
        internal void Save()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var pair in _typedKeys.Where(p => p.Value.Length > 0))
            {
                var provider = _configuration.Find(pair.Key);
                if (provider != null) provider.ProtectedKey = SecretStore.Protect(pair.Value);
            }
            _typedKeys.Clear();
            if (_typedProxyPassword != null) _configuration.Proxy.ProtectedPassword = SecretStore.Protect(_typedProxyPassword);
            _typedProxyPassword = null;
            _configuration.Normalize();
            if (_configuration.Save() == _package.ProviderConfiguration.Save()) return;
            _package.SaveProviders(_configuration.Clone());
            _ = _original;
        }

        // ---------- Network and proxy ----------

        /// <summary>The proxy being edited, with the password typed here or the saved one.</summary>
        private ProxySettings EditedProxy()
        {
            var proxy = _configuration.Proxy.Clone();
            proxy.Password = _typedProxyPassword ?? SecretStore.Unprotect(_configuration.Proxy.ProtectedPassword);
            return proxy;
        }

        private void ShowProxy()
        {
            var proxy = _configuration.Proxy;
            Title("Network and proxy");
            Paragraph("The company proxy, used by the providers whose connection is \"Through the proxy\" and by WebFetch, HTTP MCP servers and the download of voice models. " +
                      "Start with the Windows proxy; if the test fails, try the Windows user, then a manual address or a user and password. Try every combination finds the one that works.");

            var mode = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
            mode.Items.Add("Windows proxy (Internet options, automatic script)");
            mode.Items.Add("Manual address");
            mode.Items.Add("No proxy (always direct)");
            mode.SelectedIndex = proxy.Mode == ProxyMode.Manual ? 1 : proxy.Mode == ProxyMode.None ? 2 : 0;
            mode.SelectionChanged += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                proxy.Mode = mode.SelectedIndex == 1 ? ProxyMode.Manual : mode.SelectedIndex == 2 ? ProxyMode.None : ProxyMode.System;
                ShowDetails();
            };
            Field("Proxy", mode, "Proxy",
                "Windows proxy: the one of Windows (Settings > Network > Proxy, also an automatic configuration script or WPAD), or HTTPS_PROXY. " +
                "Manual address: the address you write, for when Windows has none or another one. No proxy: always direct.");

            if (proxy.Mode == ProxyMode.Manual)
            {
                Text("Proxy address", proxy.Url, v => proxy.Url = v.Trim(), "For example http://proxy.company.com:8080 or 10.0.0.1:3128.");
                Text("Addresses reached directly", proxy.Bypass, v => proxy.Bypass = v,
                    "Separated by commas: *.corp.local, intranet, 10.* . Requests to them do not go through the proxy.");
                var local = new CheckBox { Content = "Local addresses directly (localhost, names without a dot)", IsChecked = proxy.BypassLocal, Margin = new Thickness(0, -4, 0, 10) };
                local.Checked += (s, e) => proxy.BypassLocal = true;
                local.Unchecked += (s, e) => proxy.BypassLocal = false;
                _details.Children.Add(local);
                Tip(local, "Local addresses directly", "localhost, 127.0.0.1 and names without a dot (such as intranet) are reached without the proxy.");
            }

            if (proxy.Mode != ProxyMode.None)
            {
                var auth = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                auth.Items.Add("None");
                auth.Items.Add("Windows user (NTLM or Kerberos)");
                auth.Items.Add("User and password");
                auth.SelectedIndex = (int)proxy.Authentication;
                auth.SelectionChanged += (s, e) =>
                {
                    proxy.Authentication = (ProxyAuthentication)auth.SelectedIndex;
                    ShowDetails();
                };
                Field("Authentication", auth, "Authentication with the proxy",
                    "None: no credentials, for proxies that do not ask. Windows user: the account signed in to Windows, without typing anything (NTLM or Kerberos). " +
                    "User and password: written here, for proxies that ask for them (Basic, NTLM or Negotiate). The password is stored encrypted for your Windows user.");

                if (proxy.Authentication == ProxyAuthentication.Explicit)
                {
                    Text("User", proxy.User, v => proxy.User = v.Trim(), "Your proxy user, or DOMAIN\\user.");
                    var password = new PasswordBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
                    if (_typedProxyPassword != null) password.Password = _typedProxyPassword;
                    password.PasswordChanged += (s, e) => _typedProxyPassword = password.Password;
                    var saved = proxy.ProtectedPassword.Length > 0;
                    Field(saved ? "Password (saved; type to replace it)" : "Password", password, "Proxy password",
                        "Stored encrypted for your Windows user (DPAPI) and only sent to the proxy.");
                }
                if (proxy.Authentication == ProxyAuthentication.Windows)
                    Paragraph("Claude Code (the Claude provider, or Anthropic API providers with the Claude Code engine) cannot use the Windows user with a proxy. The built-in agent, the OpenAI bridge and the other connections can.");
            }

            // What Windows uses now.
            var info = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            info.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            _details.Children.Add(info);

            // Test
            _details.Children.Add(new TextBlock { Text = "Test", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) });
            var active = _configuration.Active;
            var defaultTarget = !active.IsClaude && active.UseProxy && Uri.TryCreate(active.BaseUrl, UriKind.Absolute, out _) ? active.BaseUrl : "https://api.anthropic.com";
            var target = Text("Address to test", defaultTarget, v => ShowWindowsProxy(info, v),
                "An address that should be reached through the proxy, for example the server of a provider or https://api.anthropic.com. The test is a simple GET: no model request, no cost.");
            ShowWindowsProxy(info, defaultTarget);

            var results = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var buttons = new WrapPanel();
            var testOne = Button("Test these settings", null);
            var testAll = Button("Try every combination", null);
            buttons.Children.Add(testOne);
            buttons.Children.Add(testAll);
            _details.Children.Add(buttons);
            _details.Children.Add(results);
            Tip(testOne, "Test these settings", "Connects to the address with the settings above (not saved yet) and says whether the proxy asked for credentials, rejected them, or the certificate failed.");
            Tip(testAll, "Try every combination", "Tries direct, the Windows proxy without credentials and with the Windows user, and, if filled in, the manual address and the user and password. Then you can use the one that works.");

            testOne.Click += (s, e) => _package.JoinableTaskFactory.RunAsync(() => RunProxyTestsAsync(target.Text, new[] { EditedProxy() }, results, testOne, testAll)).FileAndForget("dilan/proxyTest");
            testAll.Click += (s, e) => _package.JoinableTaskFactory.RunAsync(() => RunProxyTestsAsync(target.Text, EditedProxy().Candidates().ToList(), results, testOne, testAll)).FileAndForget("dilan/proxyTest");
        }

        private static void ShowWindowsProxy(TextBlock info, string address)
        {
            if (!Uri.TryCreate((address ?? "").Trim(), UriKind.Absolute, out var uri)) { info.Text = ""; return; }
            try
            {
                var system = System.Net.WebRequest.GetSystemWebProxy();
                var used = system.IsBypassed(uri) ? null : system.GetProxy(uri);
                info.Text = used == null || used == uri || used.Host == uri.Host
                    ? "Windows proxy for this address: none (direct)."
                    : "Windows proxy for this address: " + used.GetLeftPart(UriPartial.Authority);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException || ex is InvalidOperationException || ex is System.Security.SecurityException)
            {
                info.Text = "";
            }
        }

        private async System.Threading.Tasks.Task RunProxyTestsAsync(string address, System.Collections.Generic.IList<ProxySettings> candidates, Panel results, Button one, Button all)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            results.Children.Clear();
            if (!Uri.TryCreate((address ?? "").Trim(), UriKind.Absolute, out var target) || (target.Scheme != "http" && target.Scheme != "https"))
            {
                results.Children.Add(new TextBlock { Text = "Enter an http or https address to test.", TextWrapping = TextWrapping.Wrap });
                return;
            }
            _proxyTest?.Cancel();
            var cancel = _proxyTest = new CancellationTokenSource();
            one.IsEnabled = all.IsEnabled = false;
            var ca = _configuration.Active.IsClaude ? "" : _configuration.Active.CaCertificateFile;
            try
            {
                foreach (var candidate in candidates)
                {
                    var problem = candidate.Problem();
                    var line = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) };
                    var row = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
                    row.Children.Add(new TextBlock { Text = candidate.Describe(), FontWeight = FontWeights.SemiBold });
                    row.Children.Add(line);
                    results.Children.Add(row);
                    if (problem != null) { line.Text = "Not tried: " + problem; continue; }
                    line.Text = "Testing…";
                    ProxyTestResult result;
                    try { result = await System.Threading.Tasks.Task.Run(() => candidate.TestAsync(target, ca, TimeSpan.FromSeconds(15), cancel.Token)); }
                    catch (OperationCanceledException) { return; }
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (cancel.IsCancellationRequested) return;
                    line.Text = (result.Success ? "✔ " : "✘ ") + result.Message + $" ({result.Elapsed.TotalSeconds:0.0} s)";
                    if (result.Success && candidates.Count > 1)
                    {
                        var chosen = candidate;
                        var use = Button("Use this", () =>
                        {
                            var proxy = _configuration.Proxy;
                            proxy.Mode = chosen.Mode;
                            proxy.Authentication = chosen.Authentication;
                            _help("Network and proxy", "Selected: " + chosen.Describe() + ". Press OK or Apply to save it.", null);
                            ShowDetails();
                        });
                        use.HorizontalAlignment = HorizontalAlignment.Left;
                        use.Margin = new Thickness(0, 2, 0, 0);
                        row.Children.Add(use);
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_proxyTest, cancel)) { one.IsEnabled = all.IsEnabled = true; }
            }
        }

        // ---------- small helpers ----------

        private void Title(string text) =>
            _details.Children.Add(new TextBlock { Text = text, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });

        private void Paragraph(string text) =>
            _details.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });

        private TextBox Text(string label, string value, Action<string> changed, string help)
        {
            var box = new TextBox { Text = value ?? "", Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
            box.TextChanged += (s, e) => changed(box.Text);
            Field(label, box, label, help);
            return box;
        }

        private void Field(string label, Control control, string helpTitle, string help)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 10), Background = System.Windows.Media.Brushes.Transparent };
            row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 3) });
            row.Children.Add(control);
            _details.Children.Add(row);
            row.MouseEnter += (s, e) => _help(helpTitle, help, null);
            control.GotKeyboardFocus += (s, e) => _help(helpTitle, help, null);
            control.ToolTip = Tooltip(helpTitle, help);
        }

        private void Tip(FrameworkElement element, string title, string help)
        {
            element.ToolTip = Tooltip(title, help);
            element.MouseEnter += (s, e) => _help(title, help, null);
            element.GotKeyboardFocus += (s, e) => _help(title, help, null);
        }

        /// <summary>A tooltip with the title in bold and the explanation, wrapped.</summary>
        internal static ToolTip Tooltip(string title, string help)
        {
            var panel = new StackPanel { MaxWidth = 420 };
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            return new ToolTip { Content = panel };
        }

        private static Button Button(string text, Action click)
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 3, 10, 3), MinWidth = 70 };
            if (click != null) button.Click += (s, e) => click();
            return button;
        }
    }
}
