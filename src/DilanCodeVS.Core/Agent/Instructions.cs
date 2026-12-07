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
            "or Write for new files. Keep changes focused on the request. Before each edit, say in one or two sentences what causes the problem " +
            "and why that change fixes it: the user sees it next to the change, to decide whether to keep or undo it.\n" +
            "- Run commands with PowerShell (Windows PowerShell 5.1: join commands with ';', not '&&').\n" +
            "- After changing code, build (mcp__visualstudio__buildSolution when available) and fix the errors before saying you are done.\n" +
            "- For multi-step work keep a to-do list with TodoWrite.\n" +
            "- Ask the user before destructive or irreversible actions (deleting files, git push, resetting history).\n" +
            "- Answer briefly. Refer to code as path:line. When a tool fails, read the error and try another way.";

        public const string PlanPrompt =
            "\nPlan mode is on: you may only read and search. Do not change files or run commands. When you have a plan, " +
            "present it with the ExitPlanMode tool and wait for the user's approval.";

        public static string SystemPrompt(string workingDirectory, string userFolder, string append, bool planMode, DateTime now,
            AgentExtensions extensions = null, OutputStyle style = null, string basePrompt = null)
        {
            var text = new StringBuilder(basePrompt ?? BasePrompt);
            if (planMode) text.Append(PlanPrompt);
            text.Append("\n\nEnvironment:\n- Working directory: ").Append(workingDirectory)
                .Append("\n- Platform: Windows\n- Date: ").Append(now.ToString("yyyy-MM-dd"));
            if (!string.IsNullOrWhiteSpace(append)) text.Append("\n\n").Append(append.Trim());
            if (extensions != null && basePrompt == null)
            {
                if (extensions.Skills.Count > 0)
                {
                    text.Append("\n\nSkills: when a task matches one, load it with the Skill tool first and follow it.");
                    foreach (var skill in extensions.Skills) text.Append("\n- ").Append(skill.Name).Append(": ").Append(skill.Description);
                }
                text.Append("\n\nSubagents: for broad searches or independent pieces of work, start one with the Task tool (subagent_type); it works on its own and returns a report.");
                foreach (var agent in extensions.Agents) text.Append("\n- ").Append(agent.Name).Append(": ").Append(agent.Description);
            }
            if (style != null && !string.IsNullOrWhiteSpace(style.Prompt))
                text.Append("\n\nOutput style ").Append(style.Name).Append(":\n").Append(style.Prompt.Trim());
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
            // Rules: every .md of the user's and the project's rules folders.
            foreach (var rules in new[] { string.IsNullOrEmpty(userFolder) ? null : Path.Combine(userFolder, "rules"), Path.Combine(workingDirectory, ".claude", "rules") })
            {
                try
                {
                    if (rules != null && Directory.Exists(rules))
                        candidates.AddRange(Directory.GetFiles(rules, "*.md", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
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
                content = Imports(content, Path.GetDirectoryName(path), 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path });
                yield return (path, content.Length > MaxFile ? content.Substring(0, MaxFile) + "\n[truncated]" : content);
            }
        }

        /// <summary>"@path" in a CLAUDE.md adds that file (relative to the CLAUDE.md, or ~/), up to 5 levels, outside code.</summary>
        public static string Imports(string content, string folder, int depth, HashSet<string> seen)
        {
            if (depth >= 5 || content.IndexOf('@') < 0) return content;
            var added = new StringBuilder();
            var inCode = false;
            foreach (var line in content.Replace("\r\n", "\n").Split('\n'))
            {
                if (line.TrimStart().StartsWith("```")) { inCode = !inCode; continue; }
                if (inCode) continue;
                foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(line, @"(?<![\w`])@((?:~[\\/]|\.{1,2}[\\/]|[A-Za-z]:[\\/])?[\w\-./\\]+)"))
                {
                    var target = match.Groups[1].Value.TrimEnd('.');
                    try
                    {
                        var file = target.StartsWith("~") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), target.Substring(2))
                            : Path.GetFullPath(Path.Combine(folder, target));
                        if (!File.Exists(file) || !seen.Add(file)) continue;
                        var text = File.ReadAllText(file).Trim();
                        added.Append("\n\n[Imported from ").Append(file).Append("]\n").Append(Imports(text, Path.GetDirectoryName(file), depth + 1, seen));
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { }
                }
            }
            return content + added;
        }

        /// <summary>Commands of the user's and the project's .claude/commands folders; the project wins on equal names.</summary>
        /// <param name="pluginFolders">"folder|plugin" entries: their commands are named plugin:command.</param>
        public static IReadOnlyList<CustomCommand> Commands(string workingDirectory, string userFolder, IEnumerable<string> pluginFolders = null)
        {
            var result = new Dictionary<string, CustomCommand>(StringComparer.OrdinalIgnoreCase);
            var folders = new List<string> { userFolder == null ? null : Path.Combine(userFolder, "commands") };
            if (pluginFolders != null) folders.AddRange(pluginFolders);
            folders.Add(Path.Combine(workingDirectory, ".claude", "commands"));
            foreach (var entry in folders)
            {
                if (entry == null) continue;
                var bar = entry.LastIndexOf('|');
                var folder = bar < 0 ? entry : entry.Substring(0, bar);
                var prefix = bar < 0 ? "" : entry.Substring(bar + 1) + ":";
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.AllDirectories))
                {
                    var relative = file.Substring(folder.Length).TrimStart('\\', '/');
                    var name = prefix + relative.Substring(0, relative.Length - 3).Replace('\\', ':').Replace('/', ':');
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
