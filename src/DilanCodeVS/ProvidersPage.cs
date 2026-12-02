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
            _list.SelectedItem = _list.Items.Cast<ListBoxItem>().FirstOrDefault(i => ((ProviderProfile)i.Tag).Id == selectId) ?? _list.Items[0];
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
                fetch.Click += async (s, e) =>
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
                };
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
                var proxy = new CheckBox { Content = "Use the system proxy", IsChecked = provider.UseProxy, Margin = new Thickness(0, 0, 0, 10) };
                proxy.Checked += (s, e) => provider.UseProxy = true;
                proxy.Unchecked += (s, e) => provider.UseProxy = false;
                _details.Children.Add(proxy);
                Tip(proxy, "Use the system proxy", "Off: the server is reached directly, even if Windows or HTTPS_PROXY define a proxy (usual for a server in the company network). On: requests go through the proxy.");
                Text("Internal CA certificate", provider.CaCertificateFile, v => provider.CaCertificateFile = v.Trim(),
                    "PEM or DER file of the company's certificate authority, if the server uses HTTPS with its own certificate. Empty: the Windows certificate store.");
                Text("Max output tokens", provider.MaxOutputTokens == 0 ? "" : provider.MaxOutputTokens.ToString(),
                    v => provider.MaxOutputTokens = int.TryParse(v, out var n) && n > 0 ? n : 0,
                    "Limit for each reply. Empty: what the agent asks for (up to 32k). Set it, for example to 8192, if the server rejects requests because max_tokens exceeds its context.");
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

            async void Refresh()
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
                    AddButton(buttons, "Sign out", async () =>
                    {
                        if (MessageBox.Show(Window.GetWindow(this), "Sign out of Claude Code on this computer? Claude Code in the terminal and in other editors will also be signed out.",
                                DilanCodeVS.Core.Product.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                        await _package.SignOutOfClaudeAsync();
                        Refresh();
                    }, "Sign out", "Runs 'claude auth logout'. Claude Code is signed out on this computer, not only in Visual Studio.");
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
            var item = _list.Items.Cast<ListBoxItem>().FirstOrDefault(i => i.Tag == provider);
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
            _configuration.Normalize();
            if (_configuration.Save() == _package.ProviderConfiguration.Save()) return;
            _package.SaveProviders(_configuration.Clone());
            _ = _original;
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
