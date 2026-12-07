using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Mistakes small models make when they copy old_string from a Read result: the line numbers ("    21\t") and the
    /// indentation. When old_string is not found as it is, it is repaired only if the repaired text is found exactly once.
    /// </summary>
    internal static class EditRepair
    {
        /// <summary>"    21\t" as Read shows it, or "21:" / "21 |" as some models write it.</summary>
        private static readonly Regex LineNumber = new Regex(@"^[ \t]*\d+(?:\t|:[ \t]?|[ \t]?\|[ \t]?)", RegexOptions.Compiled);

        /// <summary>The old and new text to use instead, and what was repaired; null when nothing safe can be done.</summary>
        public static (string Old, string New, string Note)? Fix(string original, string old, string replacement)
        {
            if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(old) || replacement == null) return null;
            var newline = original.Contains("\r\n") ? "\r\n" : "\n";
            var file = original.Replace("\r\n", "\n");
            old = old.Replace("\r\n", "\n");
            replacement = replacement.Replace("\r\n", "\n");
            if (Count(file, old) > 0) return null;   // found as it is: nothing to repair

            string note = null;
            var oldLines = old.Split('\n');
            if (oldLines.All(l => l.Length == 0 || LineNumber.IsMatch(l)))
            {
                old = string.Join("\n", oldLines.Select(l => LineNumber.Replace(l, "")));
                var newLines = replacement.Split('\n');
                if (newLines.All(l => l.Length == 0 || LineNumber.IsMatch(l)))
                    replacement = string.Join("\n", newLines.Select(l => LineNumber.Replace(l, "")));
                note = "the line numbers of Read were removed from old_string";
                if (Count(file, old) == 1) return (Restore(old, newline), Restore(replacement, newline), note);
            }

            // The same lines with another indentation, once in the file: use the file's lines and indent the new ones alike.
            var wanted = old.Split('\n').Select(l => l.Trim()).ToArray();
            while (wanted.Length > 0 && wanted[wanted.Length - 1].Length == 0) Array.Resize(ref wanted, wanted.Length - 1);
            if (wanted.Length == 0 || wanted.All(l => l.Length == 0)) return null;
            var lines = file.Split('\n');
            var found = -1;
            for (var i = 0; i + wanted.Length <= lines.Length; i++)
            {
                var match = true;
                for (var k = 0; k < wanted.Length && match; k++) match = lines[i + k].Trim() == wanted[k];
                if (!match) continue;
                if (found >= 0) return null;   // more than once: ambiguous
                found = i;
            }
            if (found < 0) return null;
            var exact = string.Join("\n", lines.Skip(found).Take(wanted.Length));
            if (Count(file, exact) != 1) return null;
            var oldIndent = Indent(old.Split('\n').First(l => l.Trim().Length > 0));
            var fileIndent = Indent(lines[found + Array.FindIndex(wanted, w => w.Length > 0)]);
            var indented = string.Join("\n", replacement.Split('\n').Select(l =>
                l.Trim().Length == 0 ? l : l.StartsWith(oldIndent, StringComparison.Ordinal) ? fileIndent + l.Substring(oldIndent.Length) : fileIndent + l.TrimStart()));
            return (Restore(exact, newline), Restore(indented, newline),
                (note != null ? note + " and " : "") + "old_string was matched ignoring its indentation");
        }

        private static string Indent(string line) => line.Substring(0, line.Length - line.TrimStart().Length);

        private static string Restore(string text, string newline) => newline == "\n" ? text : text.Replace("\n", newline);

        private static int Count(string text, string value)
        {
            var count = 0;
            for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal)) count++;
            return count;
        }
    }
}
