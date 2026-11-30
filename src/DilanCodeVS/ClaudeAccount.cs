using System;
using System.Collections;
using System.Diagnostics;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace DilanCodeVS
{
    /// <summary>
    /// Signing in to the Claude account used by the Claude provider. The Claude Code CLI keeps the login;
    /// these commands always run with the Claude environment, never with the folder of other providers,
    /// so the Claude session cannot end up where other servers could receive it.
    /// </summary>
    public sealed partial class DilanCodePackage
    {
        internal const string InstallGuide = "https://code.claude.com/docs/en/setup";

        /// <summary>The CLI, or null when it is not installed.</summary>
        internal string FindClaude()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return ClaudeLocator.Find(Options.ClaudePath);
        }

        /// <summary>Whether the CLI is signed in. Null when the CLI is not installed or does not answer.</summary>
        internal async Task<ClaudeAccountStatus> GetClaudeAccountAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var executable = FindClaude();
            if (executable == null) return null;
            var allowApiKey = Options.AllowApiKey;
            await TaskScheduler.Default;
            try
            {
                var info = ClaudeStartInfo(executable, "auth status --json", allowApiKey);
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                info.StandardOutputEncoding = System.Text.Encoding.UTF8;
                using (var process = Process.Start(info))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    if (!process.WaitForExit(20000))
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                        return null;
                    }
                    return ClaudeAccountStatus.Parse(await output);
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is System.IO.IOException)
            {
                Debug.WriteLine("[Dilan] auth status: " + ex.Message);
                return null;
            }
        }

        /// <summary>Opens a console with "claude auth login": the browser opens to sign in with the Claude account.</summary>
        internal void SignInToClaude()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var executable = FindClaude() ?? throw new InvalidOperationException("Install Claude Code first: " + InstallGuide);
            var info = ClaudeStartInfo(Environment.ExpandEnvironmentVariables("%ComSpec%"), "", Options.AllowApiKey);
            info.Arguments = $"/s /k \"{ClaudeSession.Quote(executable)} auth login --claudeai\"";
            info.CreateNoWindow = false;
            Process.Start(info)?.Dispose();
        }

        /// <summary>"claude auth logout". Returns what the CLI answered.</summary>
        internal async Task<string> SignOutOfClaudeAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var executable = FindClaude();
            if (executable == null) return "Claude Code is not installed.";
            var info = ClaudeStartInfo(executable, "auth logout", Options.AllowApiKey);
            await TaskScheduler.Default;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            using (var process = Process.Start(info))
            {
                var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
                process.WaitForExit(20000);
                return output.Trim();
            }
        }

        /// <summary>The environment of Visual Studio with the Claude provider applied, whatever provider is in use.</summary>
        private static ProcessStartInfo ClaudeStartInfo(string file, string arguments, bool allowApiKey)
        {
            var info = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            var variables = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables()) variables[(string)variable.Key] = (string)variable.Value;
            ModelProvider.Apply(variables, allowApiKey, new ProviderSettings());
            info.EnvironmentVariables.Clear();
            foreach (var pair in variables) info.EnvironmentVariables[pair.Key] = pair.Value;
            return info;
        }
    }
}
