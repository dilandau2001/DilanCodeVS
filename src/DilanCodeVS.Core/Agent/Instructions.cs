using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>A command of .claude/commands: /name runs the text of its file.</summary>
    public sealed class CustomCommand
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Body { get; set; }
    }

    /// <summary>System prompt, CLAUDE.md files and / commands of the built-in agent.</summary>
    public static class Instructions
    {
        private const int MaxFile = 20000;

        public const string BasePrompt =
            "You are Dilan, a coding agent running inside Visual Studio on Windows. You help the user with software engineering tasks " +
            "in their solution by calling tools.\n" +
            "- Look at the code with Read, Grep and Glob before answering questions about it. Never invent file contents or tool results.\n" +
            "- Read a file before changing it. Change files with Edit (old_string must match the file exactly, including indentation) " +
            "or Write for new files. Keep changes focused on the request.\n" +
            "- Run commands with PowerShell (Windows PowerShell 5.1: join commands with ';', not '&&').\n" +
            "- After changing code, build (mcp__visualstudio__buildSolution when available) and fix the errors before saying you are done.\n" +
            "- For multi-step work keep a to-do list with TodoWrite.\n" +
            "- Ask the user before destructive or irreversible actions (deleting files, git push, resetting history).\n" +
            "- Answer briefly. Refer to code as path:line. When a tool fails, read the error and try another way.";

        public const string PlanPrompt =
            "\nPlan mode is on: you may only read and search. Do not change files or run commands. When you have a plan, " +
            "present it with the ExitPlanMode tool and wait for the user's approval.";

        public static string SystemPrompt(string workingDirectory, string userFolder, string append, bool planMode, DateTime now)
        {
            var text = new StringBuilder(BasePrompt);
            if (planMode) text.Append(PlanPrompt);
            text.Append("\n\nEnvironment:\n- Working directory: ").Append(workingDirectory)
                .Append("\n- Platform: Windows\n- Date: ").Append(now.ToString("yyyy-MM-dd"));
            if (!string.IsNullOrWhiteSpace(append)) text.Append("\n\n").Append(append.Trim());
            foreach (var (path, content) in Files(workingDirectory, userFolder))
                text.Append("\n\nInstructions from ").Append(path).Append(":\n").Append(content);
            return text.ToString();
        }

        /// <summary>The user's CLAUDE.md, then CLAUDE.md, AGENTS.md and CLAUDE.local.md from the drive root down to the working folder.</summary>
        public static IEnumerable<(string path, string content)> Files(string workingDirectory, string userFolder)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(userFolder)) candidates.Add(Path.Combine(userFolder, "CLAUDE.md"));
            var folders = new List<string>();
            for (var directory = new DirectoryInfo(workingDirectory); directory != null; directory = directory.Parent) folders.Insert(0, directory.FullName);
            foreach (var folder in folders)
                foreach (var name in new[] { "CLAUDE.md", Path.Combine(".claude", "CLAUDE.md"), "AGENTS.md", "CLAUDE.local.md" })
                    candidates.Add(Path.Combine(folder, name));
            foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string content;
                try
                {
                    if (!File.Exists(path)) continue;
                    content = File.ReadAllText(path).Trim();
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if (content.Length == 0) continue;
                yield return (path, content.Length > MaxFile ? content.Substring(0, MaxFile) + "\n[truncated]" : content);
            }
        }

        /// <summary>Commands of the user's and the project's .claude/commands folders; the project wins on equal names.</summary>
        public static IReadOnlyList<CustomCommand> Commands(string workingDirectory, string userFolder)
        {
            var result = new Dictionary<string, CustomCommand>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in new[] { userFolder == null ? null : Path.Combine(userFolder, "commands"), Path.Combine(workingDirectory, ".claude", "commands") })
            {
                if (folder == null || !Directory.Exists(folder)) continue;
                foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.AllDirectories))
                {
                    var relative = file.Substring(folder.Length).TrimStart('\\', '/');
                    var name = relative.Substring(0, relative.Length - 3).Replace('\\', ':').Replace('/', ':');
                    var (description, body) = Parse(File.ReadAllText(file));
                    result[name] = new CustomCommand { Name = name, Description = description, Body = body };
                }
            }
            return result.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Front matter (--- description: ... ---) and the text.</summary>
        public static (string description, string body) Parse(string text)
        {
            text = text.Replace("\r\n", "\n");
            string description = null;
            if (text.StartsWith("---\n"))
            {
                var end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
                if (end > 0)
                {
                    foreach (var line in text.Substring(4, end - 4).Split('\n'))
                        if (line.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                            description = line.Substring(12).Trim().Trim('"', '\'');
                    var next = text.IndexOf('\n', end + 4);
                    text = next < 0 ? "" : text.Substring(next + 1);
                }
            }
            text = text.Trim();
            return (description ?? (text.Split('\n').FirstOrDefault() ?? "").Trim(), text);
        }

        /// <summary>The text that runs for "/name arguments", or null if the command does not exist.</summary>
        public static string Expand(CustomCommand command, string arguments)
        {
            arguments = arguments?.Trim() ?? "";
            if (command.Body.Contains("$ARGUMENTS")) return command.Body.Replace("$ARGUMENTS", arguments);
            return arguments.Length == 0 ? command.Body : command.Body + "\n\n" + arguments;
        }
    }
}
