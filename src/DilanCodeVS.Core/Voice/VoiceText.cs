using System;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Voice
{
    public enum VoiceCommand { None, Stop }

    /// <summary>What to do with what was heard and what to read aloud from a reply.</summary>
    public static class VoiceText
    {
        // Usual transcriptions of "Dilan" (and "Claude", the previous name). "Cloud" is left out: it is a common word in programming.
        private static readonly Regex WakeWord = new Regex(
            @"^\s*(?:(?:hey|oye|ok|okay|hola)[\s,]+)?(?:dilan|dylan|dillan|dilán|dílan|claude|claud|clode|clod|klaud)\b[\s,.:;!?-]*", RegexOptions.IgnoreCase);

        /// <summary>Removes the notes Whisper makes up with noise or silence ("[BLANK_AUDIO]", "(music)").</summary>
        public static string Clean(string transcript)
        {
            if (transcript == null) return "";
            var text = Regex.Replace(transcript, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return Regex.IsMatch(text, @"\p{L}|\d") ? text : "";
        }

        /// <summary>With continuous listening only what starts with "Dilan" (or "Claude") counts; returns null otherwise.</summary>
        public static string AfterWakeWord(string text)
        {
            var match = WakeWord.Match(text);
            return match.Success ? text.Substring(match.Length).Trim() : null;
        }

        public static VoiceCommand Command(string text) =>
            Regex.IsMatch(text, @"^\s*(stop|cancel|para|detente|cancela)\s*[.!]*\s*$", RegexOptions.IgnoreCase)
                ? VoiceCommand.Stop : VoiceCommand.None;

        /// <summary>The first sentences of the reply, without code, tables or formatting marks.</summary>
        public static string Speakable(string markdown, int maximum = 400)
        {
            if (string.IsNullOrWhiteSpace(markdown)) return "";
            var text = Regex.Replace(markdown, @"```[\s\S]*?(```|$)", " ");
            text = Regex.Replace(text, @"^\s*\|.*$", " ", RegexOptions.Multiline);
            text = Regex.Replace(text, @"\[([^\]]*)\]\([^)]*\)", "$1");
            text = Regex.Replace(text, @"https?://\S+", " ");
            // Headings and list items are read as sentences.
            text = Regex.Replace(text, @"^\s*(#+|[-*+]|\d+\.)\s+(.*?)([.:;!?]?)\s*$",
                m => m.Groups[2].Value + (m.Groups[3].Length > 0 ? m.Groups[3].Value : "."), RegexOptions.Multiline);
            text = Regex.Replace(text, @"[`*_>~]", "");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            if (text.Length <= maximum) return text;

            var cut = text.Substring(0, maximum);
            var end = Math.Max(cut.LastIndexOf(". ", StringComparison.Ordinal),
                Math.Max(cut.LastIndexOf("? ", StringComparison.Ordinal), cut.LastIndexOf("! ", StringComparison.Ordinal)));
            if (end > maximum / 3) return cut.Substring(0, end + 1);
            var space = cut.LastIndexOf(' ');
            return (space > 0 ? cut.Substring(0, space) : cut) + "…";
        }
    }
}
