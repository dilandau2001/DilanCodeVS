using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace DilanCodeVS
{
    /// <summary>
    /// What the "Instructions and tools" block of the settings window does: the instruction and settings files of
    /// Claude Code, skills, MCP servers, plugins and keeping the CLI up to date. None of it calls the model.
    /// </summary>
    public sealed partial class DilanCodePackage
    {
        private const string SettingsTemplate = "{\n  \"$schema\": \"https://json.schemastore.org/claude-code-settings.json\"\n}\n";

        /// <summary>Raised after the settings window saves, so open chats show the new values.</summary>
        internal event Action SettingsChanged;

        internal void NotifySettingsChanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SettingsChanged?.Invoke();
        }

        internal static string UserClaudeFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

        /// <summary>
        /// Opens one of the files of Claude Code in the editor, creating it if needed:
        /// userMemory, projectMemory, userSettings, projectSettings or mcpFile.
        /// </summary>
        /// <returns>False when the file belongs to the project and no solution or folder is open.</returns>
        internal bool OpenClaudeFile(string item)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = Host.WorkspaceFolder;
            switch (item)
            {
                case "userMemory": OpenOrCreate(Path.Combine(UserClaudeFolder, "CLAUDE.md"), ""); return true;
                case "userSettings": OpenOrCreate(Path.Combine(UserClaudeFolder, "settings.json"), SettingsTemplate); return true;
                case "projectMemory" when folder != null: OpenOrCreate(Path.Combine(folder, "CLAUDE.md"), ""); return true;
                case "projectSettings" when folder != null: OpenOrCreate(Path.Combine(folder, ".claude", "settings.json"), SettingsTemplate); return true;
                case "mcpFile" when folder != null: OpenOrCreate(Path.Combine(folder, ".mcp.json"), "{\n  \"mcpServers\": {}\n}\n"); return true;
                default: return false;
            }
        }

        private void OpenOrCreate(string path, string initial)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, initial);
            }
            Host.OpenAtLine(path, 0);
        }

        internal static string ProjectClaudeFolder(string folder) => folder == null ? null : Path.Combine(folder, ".claude");

        /// <summary>Skills, agents, commands and rules of the user and of the open project.</summary>
        internal IReadOnlyList<Customization> ListCustomizations()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Customizations.List(DilanCodeVS.Core.Ide.IdeServer.ClaudeHome, ProjectClaudeFolder(Host.WorkspaceFolder));
        }

        internal bool IsFolderTrusted(string folder) =>
            folder != null && Options.TrustedFolders.Split('|').Contains(folder, StringComparer.OrdinalIgnoreCase);

        /// <summary>Asks once whether the files of the folder can be trusted: its settings and hooks can run commands.</summary>
        internal bool ConfirmFolderTrust(string folder, Window owner = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (folder == null) return false;
            if (IsFolderTrusted(folder)) return true;
            var text = $"Do you trust the files in this folder?\n\n{folder}\n\nThe agent will be able to read, edit and run files in it, and Claude Code will apply its settings and hooks.";
            var answer = owner == null
                ? MessageBox.Show(text, DilanCodeVS.Core.Product.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(owner, text, DilanCodeVS.Core.Product.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return false;
            var trusted = Options.TrustedFolders.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            Options.TrustedFolders = string.Join("|", trusted.Concat(new[] { folder }));
            Options.SaveSettingsToStorage();
            return true;
        }

        /// <summary>
        /// Runs a management command of the CLI (mcp list, plugin list…) in the open folder, with the provider in use.
        /// Returns its output, or a message saying why it could not run.
        /// </summary>
        internal async Task<string> RunClaudeCommandAsync(Window owner, params string[] args)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = Host.WorkspaceFolder;
            if (folder == null) return "Open a solution or folder first.";
            if (!ConfirmFolderTrust(folder, owner)) return "Not run: the folder is not trusted.";
            var executable = FindClaude();
            if (executable == null) return "Claude Code is not installed. See " + InstallGuide;
            var allowApiKey = Options.AllowApiKey;
            var arguments = string.Join(" ", args.Select(ClaudeSession.Quote));
            await TaskScheduler.Default;
            var info = new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            ModelProvider.Apply(info.EnvironmentVariables, allowApiKey);
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            try
            {
                using (var process = Process.Start(info))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(60000))
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                        return "Claude Code did not answer in a minute.";
                    }
                    var text = (await output + "\n" + await error).Trim();
                    return text.Length == 0 ? "(no output)" : text;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is IOException)
            {
                return "Could not run Claude Code: " + ex.Message;
            }
        }

        /// <summary>Runs "claude update" or "claude doctor" in a console window, where it can ask and show progress.</summary>
        internal void OpenClaudeConsole(string arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var executable = FindClaude() ?? throw new InvalidOperationException("Claude Code is not installed. See " + InstallGuide);
            Process.Start(new ProcessStartInfo(Environment.ExpandEnvironmentVariables("%ComSpec%"), $"/s /k \"{ClaudeSession.Quote(executable)} {arguments}\"")
            {
                WorkingDirectory = Host.WorkspaceFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = true,
            })?.Dispose();
        }
    }
}
