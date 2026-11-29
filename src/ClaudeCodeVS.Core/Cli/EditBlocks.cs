using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ClaudeCodeVS.Core.Cli
{
    /// <summary>
    /// Corrección rápida: el modelo responde con bloques de buscar y sustituir, de modo que puede tocar
    /// varias partes del fichero (por ejemplo añadir un using) sin reescribirlo entero.
    /// </summary>
    public static class EditBlocks
    {
        // Sin saltos de línea: con claude.cmd los argumentos pasan por cmd.exe, que los cortaría.
        // El formato detallado va en el mensaje, que viaja por la entrada estándar.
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

        /// <summary>Siguiente edición: a partir de lo que el usuario acaba de cambiar, qué más falta en el fichero.</summary>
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

        /// <summary>El fichero con los bloques aplicados. Lanza si no hay bloques o alguno no encaja.</summary>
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
                // La última línea del fichero puede no terminar en salto.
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
