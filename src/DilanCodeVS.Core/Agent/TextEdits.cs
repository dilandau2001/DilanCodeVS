using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Small models often write the change as a diff in their answer (&lt;&lt;&lt;&lt; old ==== new &gt;&gt;&gt;&gt;) instead of
    /// calling Edit, and then go round in circles. Each complete block becomes the Edit call the model meant to make.
    /// </summary>
    internal static class TextEdits
    {
        private static readonly Regex Block = new Regex(
            @"^[ \t]*<{4,7}[ \t]*(?:SEARCH)?[ \t]*\r?\n(.*?)\r?\n[ \t]*={4,7}[ \t]*\r?\n(.*?)\r?\n[ \t]*>{4,7}[ \t]*(?:REPLACE)?[ \t]*$",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex PathLike = new Regex(@"[\w.\-\\/:]+\.\w{1,6}", RegexOptions.Compiled);

        /// <summary>
        /// Edit calls (tool_use blocks) for the complete diff blocks of a text. A block is used only when its old text is
        /// found exactly once in exactly one file: one already read, or one the text names. Repeated blocks count once.
        /// </summary>
        public static List<JObject> Find(string text, IEnumerable<string> readFiles, string workingDirectory)
        {
            var calls = WrittenCalls(text);
            if (calls.Count > 0 || string.IsNullOrEmpty(text) || text.IndexOf("<<<<", StringComparison.Ordinal) < 0) return calls;

            var candidates = (readFiles ?? Enumerable.Empty<string>()).ToList();
            foreach (Match match in PathLike.Matches(text))
            {
                try
                {
                    var path = Path.IsPathRooted(match.Value) ? match.Value : Path.Combine(workingDirectory ?? "", match.Value);
                    if (File.Exists(path)) candidates.Add(Path.GetFullPath(path));
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            candidates = candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var contents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string Contents(string path)
            {
                if (contents.TryGetValue(path, out var known)) return known;
                try { known = File.ReadAllText(path).Replace("\r\n", "\n"); }
                catch (IOException) { known = ""; }
                catch (UnauthorizedAccessException) { known = ""; }
                return contents[path] = known;
            }

            var first = text.IndexOf("<<<<", StringComparison.Ordinal);
            var fence = text.LastIndexOf("```", first, StringComparison.Ordinal);
            var reason = Cli.EditReasons.Clean(text.Substring(0, fence >= 0 ? fence : first));

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in Block.Matches(text))
            {
                var old = match.Groups[1].Value.Replace("\r\n", "\n");
                var replacement = match.Groups[2].Value.Replace("\r\n", "\n");
                if (old.Trim().Length == 0 || old == replacement || !seen.Add(old + "\0" + replacement)) continue;
                // As it is, or repaired as Edit would (line numbers, indentation): in exactly one file.
                var matches = candidates.Select(p =>
                {
                    if (Occurrences(Contents(p), old) == 1) return (Path: p, Old: old, New: replacement);
                    var fix = EditRepair.Fix(Contents(p), old, replacement);
                    return fix == null ? (null, null, null) : (Path: p, Old: fix.Value.Old, New: fix.Value.New);
                }).Where(m => m.Path != null).ToList();
                if (matches.Count != 1) continue;
                var files = new[] { matches[0].Path };
                old = matches[0].Old;
                replacement = matches[0].New;
                var input = new JObject { ["file_path"] = files[0], ["old_string"] = old, ["new_string"] = replacement };
                if (reason != null) input["reason"] = reason;
                calls.Add(new JObject
                {
                    ["type"] = "tool_use",
                    ["id"] = "toolu_dilan_" + Guid.NewGuid().ToString("N").Substring(0, 20),
                    ["name"] = "Edit",
                    ["input"] = input,
                });
                contents[files[0]] = Contents(files[0]).Replace(old, replacement);   // a later block may continue from it
            }
            return calls;
        }

        private static readonly Regex WrittenCall = new Regex(@"\bEdit\((?<args>(?:\s*\w+\s*=\s*""(?:[^""\\]|\\.)*""\s*,?)+)\s*\)", RegexOptions.Compiled);
        private static readonly Regex Argument = new Regex(@"(?<name>\w+)\s*=\s*""(?<value>(?:[^""\\]|\\.)*)""", RegexOptions.Compiled);

        /// <summary>
        /// The call written as text: Edit(file_path="…", old_string="…", new_string="…", reason="…"). The Edit tool checks
        /// it as any other call (the text must be in the file). Repeated calls count once.
        /// </summary>
        private static List<JObject> WrittenCalls(string text)
        {
            var calls = new List<JObject>();
            if (string.IsNullOrEmpty(text) || text.IndexOf("Edit(", StringComparison.Ordinal) < 0) return calls;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match call in WrittenCall.Matches(text))
            {
                var input = new JObject();
                foreach (Match argument in Argument.Matches(call.Groups["args"].Value))
                    input[argument.Groups["name"].Value] = Unescape(argument.Groups["value"].Value);
                if (input["file_path"] == null || input["old_string"] == null || input["new_string"] == null) continue;
                if (!seen.Add((string)input["file_path"] + "\0" + (string)input["old_string"] + "\0" + (string)input["new_string"])) continue;
                calls.Add(new JObject
                {
                    ["type"] = "tool_use",
                    ["id"] = "toolu_dilan_" + Guid.NewGuid().ToString("N").Substring(0, 20),
                    ["name"] = "Edit",
                    ["input"] = input,
                });
            }
            return calls;
        }

        private static string Unescape(string value) =>
            Regex.Replace(value, @"\\(.)", m => m.Groups[1].Value == "n" ? "\n" : m.Groups[1].Value == "t" ? "\t" : m.Groups[1].Value);

        private static int Occurrences(string text, string value)
        {
            var count = 0;
            for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal)) count++;
            return count;
        }
    }
}
