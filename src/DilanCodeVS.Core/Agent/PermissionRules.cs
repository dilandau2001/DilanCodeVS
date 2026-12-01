using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// The allow, ask and deny rules of settings.json ("Read", "Bash(npm test:*)", "Edit(src/**)",
    /// "WebFetch(domain:example.com)", "mcp__server__tool"), applied to the tools of the built-in agent.
    /// Bash rules also apply to PowerShell.
    /// </summary>
    public sealed class PermissionRules
    {
        private readonly List<string> _allow = new List<string>();
        private readonly List<string> _ask = new List<string>();
        private readonly List<string> _deny = new List<string>();

        public IReadOnlyList<string> AllowRules => _allow;
        public IReadOnlyList<string> AskRules => _ask;
        public IReadOnlyList<string> DenyRules => _deny;

        public void Add(JObject permissions)
        {
            void Into(List<string> list, JToken values)
            {
                foreach (var value in values as JArray ?? new JArray())
                    if (value.Type == JTokenType.String && ((string)value).Trim().Length > 0) list.Add(((string)value).Trim());
            }
            Into(_allow, permissions["allow"]);
            Into(_ask, permissions["ask"]);
            Into(_deny, permissions["deny"]);
        }

        /// <returns>"deny", "ask", "allow" or null when no rule applies.</returns>
        public string Decide(string tool, JObject input, string workingDirectory)
        {
            if (_deny.Any(r => Matches(r, tool, input, workingDirectory))) return "deny";
            if (_ask.Any(r => Matches(r, tool, input, workingDirectory))) return "ask";
            if (_allow.Any(r => Matches(r, tool, input, workingDirectory))) return "allow";
            return null;
        }

        public static bool Matches(string rule, string tool, JObject input, string workingDirectory)
        {
            var open = rule.IndexOf('(');
            var name = open < 0 ? rule : rule.Substring(0, open);
            var pattern = open < 0 || !rule.EndsWith(")") ? null : rule.Substring(open + 1, rule.Length - open - 2);
            if (!NameMatches(name, tool)) return false;
            if (string.IsNullOrEmpty(pattern) || pattern == "*") return true;
            input = input ?? new JObject();

            switch (tool)
            {
                case "PowerShell":
                case "Bash":
                {
                    var command = ((string)input["command"] ?? "").Trim();
                    if (pattern.EndsWith(":*")) return command.StartsWith(pattern.Substring(0, pattern.Length - 2), StringComparison.OrdinalIgnoreCase);
                    if (pattern.EndsWith("*")) return command.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase);
                    return string.Equals(command, pattern, StringComparison.OrdinalIgnoreCase);
                }
                case "WebFetch":
                {
                    if (!pattern.StartsWith("domain:", StringComparison.OrdinalIgnoreCase)) return false;
                    if (!Uri.TryCreate((string)input["url"], UriKind.Absolute, out var uri)) return false;
                    var domain = pattern.Substring(7);
                    return uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
                }
                default:
                {
                    var path = (string)input["file_path"] ?? (string)input["notebook_path"] ?? (string)input["path"];
                    if (path == null) return false;
                    return PathMatches(pattern, path, workingDirectory);
                }
            }
        }

        private static bool NameMatches(string name, string tool)
        {
            if (string.Equals(name, tool, StringComparison.Ordinal)) return true;
            if (name == "Bash" && tool == "PowerShell") return true;
            // "Edit" rules cover every tool that changes files, as in Claude Code.
            if (name == "Edit" && (tool == "MultiEdit" || tool == "Write" || tool == "NotebookEdit")) return true;
            if (name == "Read" && (tool == "Glob" || tool == "Grep")) return true;
            // mcp__server covers every tool of that server; mcp__server__* too.
            if (name.StartsWith("mcp__", StringComparison.Ordinal))
            {
                var prefix = name.EndsWith("__*") ? name.Substring(0, name.Length - 1) : name + "__";
                return tool.StartsWith(prefix, StringComparison.Ordinal);
            }
            return false;
        }

        /// <summary>Gitignore-like: "//abs" absolute, "~/x" home, "/x" relative to the settings (the project), else relative to the project.</summary>
        private static bool PathMatches(string pattern, string path, string workingDirectory)
        {
            string root;
            if (pattern.StartsWith("//")) { root = ""; pattern = pattern.Substring(2); }
            else if (pattern.StartsWith("~/")) { root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); pattern = pattern.Substring(2); }
            else { root = workingDirectory; pattern = pattern.TrimStart('/').Replace("./", ""); }
            string full;
            try { full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workingDirectory, path)); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return false; }
            var relative = full;
            if (root.Length > 0)
            {
                var prefix = root.TrimEnd('\\', '/') + "\\";
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                relative = full.Substring(prefix.Length);
            }
            relative = relative.Replace('\\', '/');
            if (!pattern.Contains("/")) pattern = "**/" + pattern;
            return BuiltinTools.GlobRegex(pattern).IsMatch(relative);
        }
    }
}
