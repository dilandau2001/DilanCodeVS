using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DilanCodeVS.Core;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>
    /// Extensions > Dilan > Settings: one window with the settings in blocks (general, chat panel, providers and
    /// models, Claude, editor, automation, voice) and, at the bottom, what the selected setting does.
    /// Changes are kept in a copy until OK or Apply.
    /// </summary>
    internal sealed class SettingsWindow : DialogWindow
    {
        internal const string ProvidersKey = "providers";

        private readonly DilanCodePackage _package;
        private readonly DilanOptions _options;
        private readonly DilanOptions _defaults = new DilanOptions();
        private readonly ListBox _sections = new ListBox();
        private readonly ContentControl _page = new ContentControl();
        private readonly TextBlock _helpTitle = new TextBlock();
        private readonly TextBlock _helpText = new TextBlock();
        private readonly TextBlock _helpDefault = new TextBlock();

        /// <summary>Edited values of the general settings, by property.</summary>
        private readonly Dictionary<PropertyInfo, object> _values = new Dictionary<PropertyInfo, object>();
        private readonly ProvidersPage _providers;
        private readonly InstructionsPage _instructions;
        internal const string InstructionsKey = "instructions";

        private SettingsWindow(DilanCodePackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package = package;
            _options = package.Options;
            Title = Product.Name + " settings";
            Width = 920;
            Height = 640;
            MinWidth = 720;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            HasMinimizeButton = false;
            ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            foreach (var property in EditableProperties()) _values[property] = property.GetValue(_options);
            _providers = new ProvidersPage(package, Help);
            _instructions = new InstructionsPage(package, Help);

            var root = new Grid { Margin = new Thickness(12) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _sections.Margin = new Thickness(0, 0, 12, 0);
            _sections.BorderThickness = new Thickness(0);
            _sections.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            _sections.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            foreach (var section in Sections())
                _sections.Items.Add(new ListBoxItem
                {
                    Content = section.Title, Tag = section, Padding = new Thickness(8, 6, 8, 6), FontSize = 13,
                    ToolTip = section.Key == ProvidersKey ? "Claude and other providers, their API keys and models." : section.Intro,
                });
            _sections.SelectionChanged += (s, e) =>
            {
                if (_sections.SelectedItem is ListBoxItem item) ShowSection((Section)item.Tag);
            };
            Grid.SetRowSpan(_sections, 2);
            root.Children.Add(_sections);

            var scroll = new ScrollViewer { Content = _page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
            Grid.SetColumn(scroll, 1);
            root.Children.Add(scroll);

            var help = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 6), Margin = new Thickness(0, 10, 0, 0), MinHeight = 96 };
            help.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            var helpStack = new StackPanel();
            _helpTitle.FontWeight = FontWeights.SemiBold;
            _helpText.TextWrapping = TextWrapping.Wrap;
            _helpText.Margin = new Thickness(0, 4, 0, 0);
            _helpDefault.Margin = new Thickness(0, 4, 0, 0);
            _helpDefault.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            helpStack.Children.Add(_helpTitle);
            helpStack.Children.Add(_helpText);
            helpStack.Children.Add(_helpDefault);
            help.Child = helpStack;
            Grid.SetColumn(help, 1);
            Grid.SetRow(help, 1);
            root.Children.Add(help);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            buttons.Children.Add(MakeButton("OK", () => { if (Save()) Close(); }, isDefault: true, tip: "Saves the changes and closes the window."));
            buttons.Children.Add(MakeButton("Cancel", Close, isCancel: true, tip: "Closes the window without saving the changes made since the last Apply."));
            buttons.Children.Add(MakeButton("Apply", () => Save(), tip: "Saves the changes and keeps the window open."));
            Grid.SetColumn(buttons, 1);
            Grid.SetRow(buttons, 2);
            root.Children.Add(buttons);

            Content = root;
        }

        /// <summary>Opens the window, on the given page ("providers") or the first one.</summary>
        internal static void Show(DilanCodePackage package, string page = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = new SettingsWindow(package);
            var index = string.IsNullOrEmpty(page) ? 0 : window.Sections().ToList().FindIndex(s => string.Equals(s.Key, page, StringComparison.OrdinalIgnoreCase));
            window._sections.SelectedIndex = Math.Max(0, index);
            window.ShowModal();
        }

        private sealed class Section
        {
            public string Key, Title, Intro;
        }

        /// <summary>The blocks of the window, in order.</summary>
        private IEnumerable<Section> Sections()
        {
            yield return new Section { Key = DilanOptions.General, Title = "General", Intro = "How the agent works in this Visual Studio, with any provider." };
            yield return new Section { Key = ProvidersKey, Title = "Providers and models", Intro = "" };
            yield return new Section { Key = DilanOptions.ChatPanel, Title = "Chat panel", Intro = "The chat window: conversations, notifications and suggestions." };
            yield return new Section { Key = InstructionsKey, Title = "Instructions and tools", Intro = "CLAUDE.md, settings.json, skills, agents, commands, rules, MCP servers, plugins and updating Claude Code." };
            yield return new Section { Key = DilanOptions.Claude, Title = "Claude", Intro = "The Claude Code CLI (the agent behind every provider) and the options of the Claude provider, which uses your Claude account." };
            yield return new Section { Key = DilanOptions.Editor, Title = "Editor", Intro = "Suggestions in the code editor and help while debugging." };
            yield return new Section { Key = DilanOptions.Automation, Title = "Automation", Intro = "What happens after a reply that changed files. These run in Visual Studio and make no model requests." };
            yield return new Section { Key = DilanOptions.Voice, Title = "Voice", Intro = "Talking to the agent. Speech is transcribed on this computer; audio is not sent anywhere." };
        }

        private static IEnumerable<PropertyInfo> EditableProperties() =>
            typeof(DilanOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.CanWrite && p.GetCustomAttribute<BrowsableAttribute>()?.Browsable != false
                            && p.GetCustomAttribute<CategoryAttribute>() != null);

        private void ShowSection(Section section)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (section.Key == InstructionsKey)
            {
                _page.Content = _instructions;
                Help("Instructions and tools", "What the agent reads and can use in every conversation, with any provider: instruction and settings files, skills, MCP servers and plugins. These actions apply at once.", null);
                return;
            }
            if (section.Key == ProvidersKey)
            {
                _page.Content = _providers;
                Help("Providers and models", "Choose where the models are. Claude uses your Claude account; other providers use their own server and API key (local servers such as LM Studio or Ollama need none). The provider and model in use can also be changed with the combos at the bottom of the chat.", null);
                return;
            }

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = section.Title, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            var intro = new TextBlock { Text = section.Intro, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
            intro.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            stack.Children.Add(intro);
            foreach (var property in EditableProperties().Where(p => p.GetCustomAttribute<CategoryAttribute>().Category == section.Key))
                stack.Children.Add(Row(property));
            _page.Content = stack;
            Help(section.Title, section.Intro, null);
        }

        /// <summary>A setting: its label and control. Hovering or focusing it shows its help.</summary>
        private FrameworkElement Row(PropertyInfo property)
        {
            var name = property.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName ?? property.Name;
            var description = property.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
            Control control;
            var value = _values[property];

            if (property.PropertyType == typeof(bool))
            {
                var check = new CheckBox { Content = name, IsChecked = (bool)value };
                check.Checked += (s, e) => _values[property] = true;
                check.Unchecked += (s, e) => _values[property] = false;
                control = check;
            }
            else
            {
                row.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 0, 0, 3) });
                if (property.PropertyType.IsEnum)
                {
                    var combo = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
                    foreach (var item in Enum.GetValues(property.PropertyType)) combo.Items.Add(item);
                    combo.SelectedItem = value;
                    combo.SelectionChanged += (s, e) => _values[property] = combo.SelectedItem;
                    control = combo;
                }
                else if (property.Name == nameof(DilanOptions.ChatTextSize))
                {
                    var combo = new ComboBox { Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
                    foreach (var size in new[] { 80, 90, 100, 110, 125, 150 }) combo.Items.Add(size);
                    combo.SelectedItem = (int)value;
                    if (combo.SelectedItem == null) combo.SelectedItem = 100;
                    combo.SelectionChanged += (s, e) => _values[property] = combo.SelectedItem is int size ? size : 100;
                    control = combo;
                }
                else if (property.Name == nameof(DilanOptions.PermissionMode))
                {
                    var combo = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
                    foreach (var mode in new[] { "default", "acceptEdits", "plan", "auto", "unattended", "bypassPermissions" }) combo.Items.Add(mode);
                    combo.SelectedItem = (string)value;
                    combo.SelectionChanged += (s, e) => _values[property] = combo.SelectedItem as string ?? "default";
                    control = combo;
                }
                else
                {
                    var text = new TextBox { Text = Convert.ToString(value), MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Stretch };
                    if (property.PropertyType == typeof(int))
                    {
                        text.Width = 120;
                        text.HorizontalAlignment = HorizontalAlignment.Left;
                        text.TextChanged += (s, e) => { if (int.TryParse(text.Text, out var number) && number >= 0) _values[property] = number; };
                    }
                    else text.TextChanged += (s, e) => _values[property] = text.Text;
                    control = text;
                }
            }

            row.Children.Add(control);
            var defaultValue = property.GetValue(_defaults);
            var defaultText = "Default: " + (defaultValue is string s0 && s0.Length == 0 ? "(empty)" : defaultValue is bool b ? (b ? "on" : "off") : Convert.ToString(defaultValue));
            void Show() => Help(name, description, defaultText);
            control.ToolTip = ProvidersPage.Tooltip(name, description + Environment.NewLine + defaultText);
            row.MouseEnter += (s, e) => Show();
            control.GotKeyboardFocus += (s, e) => Show();
            return row;
        }

        /// <summary>Shows what a setting does in the panel at the bottom.</summary>
        private void Help(string title, string text, string defaultText)
        {
            _helpTitle.Text = title;
            _helpText.Text = text;
            _helpDefault.Text = defaultText ?? "";
            _helpDefault.Visibility = string.IsNullOrEmpty(defaultText) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static Button MakeButton(string text, Action click, bool isDefault = false, bool isCancel = false, string tip = null)
        {
            var button = new Button { Content = text, MinWidth = 86, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3), IsDefault = isDefault, IsCancel = isCancel, ToolTip = tip };
            button.Click += (s, e) => click();
            return button;
        }

        /// <summary>Saves the edited values. False when something is wrong and the window must stay open.</summary>
        private bool Save()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!_providers.Validate(out var problem))
            {
                _sections.SelectedIndex = Sections().ToList().FindIndex(s => s.Key == ProvidersKey);
                MessageBox.Show(this, problem, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var configFolder = _options.ConfigFolder;
            var engine = _options.AgentEngine;
            foreach (var pair in _values) pair.Key.SetValue(_options, pair.Value);
            _options.SaveSettingsToStorage();
            _providers.Save();
            // Open conversations restart with the other engine on their next message.
            if (engine != _options.AgentEngine) _package.ApplyProvider();
            _package.NotifySettingsChanged();
            if (!string.Equals(configFolder, _options.ConfigFolder, StringComparison.OrdinalIgnoreCase))
                MessageBox.Show(this, "Restart Visual Studio to use the new Claude config folder.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            // F1 has no help page: the help is the panel at the bottom.
            if (e.Key == Key.F1) e.Handled = true;
            base.OnPreviewKeyDown(e);
        }
    }
}

