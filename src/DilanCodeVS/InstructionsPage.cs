using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DilanCodeVS.Core.Cli;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>
    /// "Instructions and tools" block of the settings window: the files Claude Code reads (CLAUDE.md,
    /// settings.json, .mcp.json), skills, agents, commands and rules, MCP servers, plugins and the CLI itself.
    /// Each action applies at once; none of them calls the model.
    /// </summary>
    internal sealed class InstructionsPage : UserControl
    {
        private readonly DilanCodePackage _package;
        private readonly Action<string, string, string> _help;
        private readonly StackPanel _stack = new StackPanel();
        private readonly ListBox _customizations = new ListBox { Height = 170, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 420 };
        private readonly TextBox _output = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 220, MaxWidth = 620,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 420, FontFamily = new FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed,
        };

        public InstructionsPage(DilanCodePackage package, Action<string, string, string> help)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package = package;
            _help = help;
            Content = _stack;
            var hasFolder = package.Host.WorkspaceFolder != null;

            _stack.Children.Add(new TextBlock { Text = "Instructions and tools", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            Gray("What the agent reads and can use in every conversation, with any provider. These actions apply at once, without OK.");

            Heading("Instructions (CLAUDE.md)");
            var instructions = Row();
            AddButton(instructions, "Your instructions", () => Open("userMemory"), true,
                "Your instructions", "Opens ~/.claude/CLAUDE.md: what you want the agent to know in every project (your style, preferences, tools). Created if it does not exist.");
            AddButton(instructions, "Project instructions", () => Open("projectMemory"), hasFolder,
                "Project instructions", "Opens CLAUDE.md in the solution folder: how this project is built, tested and organised. Usually committed so the team shares it." + NeedsFolder(hasFolder));

            Heading("Settings files (settings.json)");
            var settings = Row();
            AddButton(settings, "Your settings", () => Open("userSettings"), true,
                "Your Claude Code settings", "Opens ~/.claude/settings.json: permission rules (what the agent may do without asking), hooks, environment variables and output style for every project.");
            AddButton(settings, "Project settings", () => Open("projectSettings"), hasFolder,
                "Project Claude Code settings", "Opens .claude/settings.json of the solution: rules and hooks shared with the team. They win over yours." + NeedsFolder(hasFolder));

            Heading("Skills, agents, commands and rules");
            Gray("Untick to disable one without deleting it (renamed with .off). Changes apply to new conversations.");
            _stack.Children.Add(_customizations);
            Tip(_customizations, "Skills, agents, commands and rules",
                "Skills: abilities the agent loads when useful. Agents: subagents it can delegate to. Commands: your /slash commands. Rules: instructions for some files. 'user' ones are yours, 'project' ones belong to the solution.");
            var customButtons = Row();
            AddButton(customButtons, "Open", OpenSelected, true, "Open", "Opens the selected item in the editor to read or change it.");
            AddButton(customButtons, "Remove", RemoveSelected, true, "Remove", "Moves the selected item to a backup folder (%LOCALAPPDATA%\\DilanCodeVS\\removed). Nothing is deleted.");
            AddButton(customButtons, "Install skill from folder…", () => InstallSkill(false), true,
                "Install a skill", "Copies a skill folder (with its SKILL.md) to your skills. Skills can run commands: install only ones you trust.");
            AddButton(customButtons, "Install skill from .zip…", () => InstallSkill(true), true,
                "Install a skill from a .zip", "Extracts a skill from a .zip file to your skills. Skills can run commands: install only ones you trust.");
            FillCustomizations();

            Heading("MCP servers");
            Gray("MCP servers give the agent extra tools (databases, browsers, issue trackers…).");
            var mcp = Row();
            AddButton(mcp, "Project .mcp.json", () => Open("mcpFile"), hasFolder,
                "Project MCP servers", "Opens .mcp.json in the solution folder, where the project's MCP servers are declared. Usually committed." + NeedsFolder(hasFolder));
            AddButton(mcp, "List MCP servers", () => Run("mcp", "list"), hasFolder,
                "List MCP servers", "Runs 'claude mcp list' in the solution folder: every server the agent can use and whether it connects. Starting them can run their commands, so the folder must be trusted." + NeedsFolder(hasFolder));

            Heading("Plugins");
            var plugins = Row();
            AddButton(plugins, "List plugins", () => Run("plugin", "list"), hasFolder,
                "List plugins", "Runs 'claude plugin list': the Claude Code plugins installed and whether they are enabled. Install new ones with /plugin in the chat or in the terminal." + NeedsFolder(hasFolder));

            _stack.Children.Add(_output);

            Heading("Claude Code (the agent)");
            var cli = Row();
            AddButton(cli, "Update Claude Code", () => Console("update"), true,
                "Update Claude Code", "Runs 'claude update' in a console window. Needs internet. Open conversations keep the old version until they restart.");
            AddButton(cli, "Diagnose", () => Console("doctor"), true,
                "Diagnose Claude Code", "Runs 'claude doctor' in a console window to find installation, update or configuration problems.");
            Gray("Your Claude account (sign in, sign out) is in Providers and models > Claude.");
        }

        private static string NeedsFolder(bool hasFolder) => hasFolder ? "" : " Open a solution or folder to use it.";

        private void Open(string item)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!_package.OpenClaudeFile(item))
                MessageBox.Show(Window.GetWindow(this), "Open a solution or folder first.", DilanCodeVS.Core.Product.Name, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void FillCustomizations()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _customizations.Items.Clear();
            foreach (var item in _package.ListCustomizations())
            {
                var check = new CheckBox { IsChecked = item.Enabled, Content = $"{item.Name}   ({item.Kind}, {item.Scope})", Tag = item, Margin = new Thickness(2) };
                check.Checked += (s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); SetEnabled(item, true); };
                check.Unchecked += (s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); SetEnabled(item, false); };
                check.ToolTip = item.Path;
                _customizations.Items.Add(new ListBoxItem { Content = check, Tag = item });
            }
            if (_customizations.Items.Count == 0)
                _customizations.Items.Add(new ListBoxItem { Content = "None yet. Install a skill, or ask the agent to create a command or a subagent.", IsEnabled = false });
        }

        private Customization Selected => (_customizations.SelectedItem as ListBoxItem)?.Tag as Customization;

        private void SetEnabled(Customization item, bool enabled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { Customizations.SetEnabled(item.Path, enabled); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Warn(ex.Message); }
            FillCustomizations();
        }

        private void OpenSelected()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var item = Selected;
            if (item == null) return;
            var file = Directory.Exists(item.Path) ? Directory.GetFiles(item.Path, "*.md").FirstOrDefault() ?? item.Path : item.Path;
            _package.Host.OpenAtLine(file, 0);
        }

        private void RemoveSelected()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var item = Selected;
            if (item == null) return;
            if (MessageBox.Show(Window.GetWindow(this), $"Remove the {item.Kind} '{item.Name}'? It is moved to a backup folder.", DilanCodeVS.Core.Product.Name,
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try { Customizations.Remove(item, DilanCodeVS.Core.Product.DataPath("removed")); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Warn(ex.Message); }
            FillCustomizations();
        }

        private void InstallSkill(bool zip)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string source;
            if (zip)
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Skill (*.zip)|*.zip", Title = "Choose the skill .zip" };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                source = dialog.FileName;
            }
            else
            {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "Choose the skill folder (it contains SKILL.md)" })
                {
                    if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                    source = dialog.SelectedPath;
                }
            }
            if (MessageBox.Show(Window.GetWindow(this), $"Install the skill in\n{source}\nfor your user? Skills can run commands; install only ones you trust.",
                    DilanCodeVS.Core.Product.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try { Customizations.InstallSkill(source, DilanCodeVS.Core.Ide.IdeServer.ClaudeHome); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException) { Warn(ex.Message); }
            FillCustomizations();
        }

        private void Run(params string[] args) => _package.JoinableTaskFactory.RunAsync(() => RunAsync(args)).FileAndForget("dilan/claudeCommand");

        private async System.Threading.Tasks.Task RunAsync(string[] args)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _output.Visibility = Visibility.Visible;
            _output.Text = "Running claude " + string.Join(" ", args) + "…";
            var text = await _package.RunClaudeCommandAsync(Window.GetWindow(this), args);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _output.Text = "claude " + string.Join(" ", args) + Environment.NewLine + text;
        }

        private void Console(string arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { _package.OpenClaudeConsole(arguments); }
            catch (InvalidOperationException ex) { Warn(ex.Message); }
        }

        private void Warn(string text) =>
            MessageBox.Show(Window.GetWindow(this), text, DilanCodeVS.Core.Product.Name, MessageBoxButton.OK, MessageBoxImage.Warning);

        // ---------- layout helpers ----------

        private void Heading(string text) =>
            _stack.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) });

        private void Gray(string text)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            block.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            _stack.Children.Add(block);
        }

        private WrapPanel Row()
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
            _stack.Children.Add(row);
            return row;
        }

        private void AddButton(Panel panel, string text, Action click, bool enabled, string title, string help)
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(10, 3, 10, 3), IsEnabled = enabled };
            button.Click += (s, e) => click();
            panel.Children.Add(button);
            Tip(button, title, help);
        }

        private void Tip(FrameworkElement element, string title, string help)
        {
            element.ToolTip = ProvidersPage.Tooltip(title, help);
            // A disabled button does not show its tooltip unless told to.
            ToolTipService.SetShowOnDisabled(element, true);
            element.MouseEnter += (s, e) => _help(title, help, null);
            element.GotKeyboardFocus += (s, e) => _help(title, help, null);
        }
    }
}
