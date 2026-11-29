using System;

namespace ClaudeCodeVS.Core.Cli
{
    /// <summary>Petición del chat en línea: reescribir solo las líneas elegidas.</summary>
    public static class InlineEdit
    {
        public const string SystemPrompt =
            "You edit code in place. The user sends a file with the region to change between <EDIT> and </EDIT> and an instruction. " +
            "Reply with ONLY the new text for that region (it replaces it entirely), keeping indentation: no explanations, no markdown fences, no tags. " +
            "If the region is empty, reply with the code to insert there.";

        public static string BuildPrompt(string fileName, string before, string region, string after, string instruction)
        {
            const int context = 8000;
            if (before.Length > context) before = before.Substring(before.Length - context);
            if (after.Length > context) after = after.Substring(0, context);
            return $"File: {fileName}\n{before}<EDIT>{region}</EDIT>{after}\n\nInstruction: {instruction}";
        }

        /// <summary>Respuesta del modelo convertida en el texto que sustituye a la región.</summary>
        public static string Replacement(string answer, string region, string newLine)
        {
            var text = (answer ?? "").Replace("\r\n", "\n").Replace("<EDIT>", "").Replace("</EDIT>", "");
            if (text.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                text = text.TrimStart();
                var first = text.IndexOf('\n');
                var last = text.LastIndexOf("```", StringComparison.Ordinal);
                if (first >= 0 && last > first) text = text.Substring(first + 1, last - first - 1);
            }
            text = text.TrimEnd('\n');
            if (region.EndsWith("\n", StringComparison.Ordinal)) text += "\n";
            return text.Replace("\n", newLine);
        }
    }
}
