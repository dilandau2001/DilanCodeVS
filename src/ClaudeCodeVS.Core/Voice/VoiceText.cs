using System;
using System.Text.RegularExpressions;

namespace ClaudeCodeVS.Core.Voice
{
    public enum VoiceCommand { None, Stop }

    /// <summary>Qué hacer con lo que se ha oído y qué leer en voz alta de una respuesta.</summary>
    public static class VoiceText
    {
        // Variantes con las que se suele transcribir «Claude». «Cloud» queda fuera: es una palabra corriente al programar.
        private static readonly Regex WakeWord = new Regex(
            @"^\s*(?:(?:hey|oye|ok|okay|hola)[\s,]+)?(?:claude|claud|clode|clod|klaud)\b[\s,.:;!?-]*", RegexOptions.IgnoreCase);

        /// <summary>Quita las anotaciones que Whisper inventa con ruido o silencio («[BLANK_AUDIO]», «(music)»).</summary>
        public static string Clean(string transcript)
        {
            if (transcript == null) return "";
            var text = Regex.Replace(transcript, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return Regex.IsMatch(text, @"\p{L}|\d") ? text : "";
        }

        /// <summary>Con escucha continua solo vale lo que empieza por «Claude»; devuelve null en otro caso.</summary>
        public static string AfterWakeWord(string text)
        {
            var match = WakeWord.Match(text);
            return match.Success ? text.Substring(match.Length).Trim() : null;
        }

        public static VoiceCommand Command(string text) =>
            Regex.IsMatch(text, @"^\s*(stop|cancel|para|detente|cancela)\s*[.!]*\s*$", RegexOptions.IgnoreCase)
                ? VoiceCommand.Stop : VoiceCommand.None;

        /// <summary>Las primeras frases de la respuesta, sin código, tablas ni marcas de formato.</summary>
        public static string Speakable(string markdown, int maximum = 400)
        {
            if (string.IsNullOrWhiteSpace(markdown)) return "";
            var text = Regex.Replace(markdown, @"```[\s\S]*?(```|$)", " ");
            text = Regex.Replace(text, @"^\s*\|.*$", " ", RegexOptions.Multiline);
            text = Regex.Replace(text, @"\[([^\]]*)\]\([^)]*\)", "$1");
            text = Regex.Replace(text, @"https?://\S+", " ");
            // Los encabezados y elementos de lista se leen como frases.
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
