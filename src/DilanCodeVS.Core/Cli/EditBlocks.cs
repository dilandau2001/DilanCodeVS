using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Quick fix: the model answers with search and replace blocks, so it can touch
    /// several parts of the file (for example add a using) without rewriting all of it.
    /// </summary>
    public static class EditBlocks
    {
        // No line breaks: with claude.cmd the arguments go through cmd.exe, which would cut them.
        // The detailed format goes in the message, which travels through standard input.
        public const string SystemPrompt =
            "You fix a problem in one source file. Reply only with SEARCH and REPLACE edit blocks in the format the user gives, no prose.";

        private const string Format =
            "Reply with one or more blocks in exactly this format:\n" +
            "<<<<<<< SEARCH\n(lines copied exactly from the file)\n=======\n(replacement lines)\n>>>>>>> REPLACE\n" +
            "Each SEARCH must match the file exactly once. Keep the change minimal.";

        private static readonly Regex Block = new Regex(
            @"^<{7} SEARCH\n(.*?)^={7}\n(.*?)^>{7} REPLACE", RegexOptions.Multiline | RegexOptions.Singleline);

        public static string BuildPrompt(string fileName, string contents, int line, string lineText, string problem) =>
            $"{Format}\n\nFile: {fileName}\n<file>\n{contents}\n</file>\nProblem at line {line}: {problem}\nThe line is: {lineText.Trim()}";

        /// <summary>Next edit: from what the user just changed, what else is missing in the file.</summary>
        public static string BuildNextEditPrompt(string fileName, string previous, string contents)
        {
            var changes = new System.Text.StringBuilder();
            foreach (var hunk in LineDiff.Compute(previous, contents) ?? new Hunk[0])
            {
                foreach (var line in hunk.Removed) changes.Append("- ").Append(line.TrimEnd('\r', '\n')).Append('\n');
                foreach (var line in hunk.Added) changes.Append("+ ").Append(line.TrimEnd('\r', '\n')).Append('\n');
            }
            if (changes.Length == 0) return null;
            return $"{Format}\n\nThe user just made these edits in {fileName}:\n{changes}\n<file>\n{contents}\n</file>\n" +
                   "Propose only the other edits in this file that follow from theirs (for example renaming the remaining uses). " +
                   "If nothing else is needed, reply with the single word NONE.";
        }

        /// <summary>The file with the blocks applied. Throws if there are no blocks or one does not match.</summary>
        public static string Apply(string contents, string answer)
        {
            var windows = contents.Contains("\r\n");
            var text = contents.Replace("\r\n", "\n");
            var matches = Block.Matches((answer ?? "").Replace("\r\n", "\n"));
            if (matches.Count == 0) throw new InvalidOperationException("Claude did not propose any change.");
            foreach (Match match in matches)
            {
                var search = match.Groups[1].Value;
                var replacement = match.Groups[2].Value;
                // The last line of the file may not end with a line break.
                if (text.IndexOf(search, StringComparison.Ordinal) < 0 && search.EndsWith("\n", StringComparison.Ordinal))
                {
                    search = search.Substring(0, search.Length - 1);
                    if (replacement.EndsWith("\n", StringComparison.Ordinal)) replacement = replacement.Substring(0, replacement.Length - 1);
                }
                var at = search.Length == 0 ? -1 : text.IndexOf(search, StringComparison.Ordinal);
                if (at < 0) throw new InvalidOperationException("The proposed change does not match the file.");
                if (text.IndexOf(search, at + 1, StringComparison.Ordinal) >= 0)
                    throw new InvalidOperationException("The proposed change is ambiguous (it matches several places).");
                text = text.Substring(0, at) + replacement + text.Substring(at + search.Length);
            }
            return windows ? text.Replace("\n", "\r\n") : text;
        }
    }
}
