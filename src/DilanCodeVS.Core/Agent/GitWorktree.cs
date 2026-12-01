using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>Creates a git worktree for a conversation, where Claude Code puts them: .claude\worktrees\name on branch worktree-name.</summary>
    public static class GitWorktree
    {
        /// <returns>The folder in the worktree that corresponds to <paramref name="folder"/>.</returns>
        public static async Task<string> CreateAsync(string folder, DateTime now)
        {
            var (code, root, error) = await GitAsync(folder, "rev-parse --show-toplevel").ConfigureAwait(false);
            if (code != 0) throw new InvalidOperationException("The solution is not in a git repository, so no worktree can be created. " + error.Trim());
            root = Path.GetFullPath(root.Trim().Replace('/', '\\'));
            var name = "dilan-" + now.ToString("yyyyMMdd-HHmmss");
            var path = Path.Combine(root, ".claude", "worktrees", name);
            (code, _, error) = await GitAsync(root, $"worktree add -b worktree-{name} \"{path}\" HEAD").ConfigureAwait(false);
            if (code != 0) throw new InvalidOperationException("git worktree add failed: " + error.Trim());
            ExcludeWorktrees(root);
            var full = Path.GetFullPath(folder).TrimEnd('\\');
            var relative = full.Length > root.Length && full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length + 1) : "";
            return relative.Length == 0 ? path : Path.Combine(path, relative);
        }

        /// <summary>Keeps the worktrees out of git status of the main checkout (only in .git\info\exclude, never committed).</summary>
        private static void ExcludeWorktrees(string root)
        {
            try
            {
                var git = Path.Combine(root, ".git");
                if (!Directory.Exists(git)) return;
                var exclude = Path.Combine(git, "info", "exclude");
                var lines = File.Exists(exclude) ? File.ReadAllLines(exclude) : new string[0];
                if (lines.Any(l => l.Trim() == "/.claude/worktrees/")) return;
                Directory.CreateDirectory(Path.GetDirectoryName(exclude));
                File.AppendAllText(exclude, (lines.Length > 0 ? "\n" : "") + "/.claude/worktrees/\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static async Task<(int code, string output, string error)> GitAsync(string folder, string arguments)
        {
            var info = new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            try
            {
                using (var process = Process.Start(info))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
                    return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return (1, "", "git is not installed or not in PATH.");
            }
        }
    }
}
