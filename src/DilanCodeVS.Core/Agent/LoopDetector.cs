using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Watches the text a model streams (its answer and its thinking) and says when it is going round in
    /// circles: small models reconsider again and again ("Wait, … But wait, … Hmm, …") or repeat the same
    /// paragraph, and never get to act. Then the answer is cut and the model is told to decide.
    /// </summary>
    public sealed class LoopDetector
    {
        /// <summary>Second thoughts ("Wait", "But wait", "Hmm", "Actually", "Espera"…) that mean a loop when there are this many.</summary>
        public const int MaxSecondThoughts = 14;
        /// <summary>The same piece of text this many times.</summary>
        public const int MaxRepeats = 4;
        private const int Window = 120;

        private static readonly Regex SecondThought = new Regex(
            @"(?:^|[.!?:;\n]\s*|\*\s*)(?:but\s+)?(?:wait|hmm+|hold on|actually|let me re-?(?:check|read|think|consider)|no,\s+wait|espera|un momento|pero espera)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The text up to the first "Wait…", "Actually…" that follows something already said (the decision, not the doubts).</summary>
        public static string BeforeSecondThoughts(string text, int minimum = 20)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (Match m in SecondThought.Matches(text))
            {
                var end = m.Index < text.Length && ".!?:;".IndexOf(text[m.Index]) >= 0 ? m.Index + 1 : m.Index;
                if (text.Substring(0, end).Trim().Length >= minimum) return text.Substring(0, end).TrimEnd();
            }
            return text;
        }

        private readonly StringBuilder _text = new StringBuilder();
        private int _scanned;
        private int _secondThoughts;
        private int _repeatCheckedAt;

        public bool Looping { get; private set; }
        /// <summary>What gave it away, for the note to the model and the user.</summary>
        public string Reason { get; private set; }

        public void Add(string delta)
        {
            if (Looping || string.IsNullOrEmpty(delta)) return;
            _text.Append(delta);
            // Second thoughts in what arrived since the last look (with some overlap for words cut in two).
            var from = Math.Max(0, _scanned - 40);
            var recent = _text.ToString(from, _text.Length - from);
            var count = 0;
            foreach (Match match in SecondThought.Matches(recent))
                if (from + match.Index + match.Length > _scanned) count++;
            _secondThoughts += count;
            _scanned = _text.Length;
            if (_secondThoughts >= MaxSecondThoughts)
            {
                Looping = true;
                Reason = $"it reconsidered {_secondThoughts} times (\"Wait…\", \"Hmm…\") without deciding";
                return;
            }
            // The last stretch of text already appeared several times: it is repeating itself.
            if (_text.Length >= Window * MaxRepeats && _text.Length - _repeatCheckedAt >= 200)
            {
                _repeatCheckedAt = _text.Length;
                var all = _text.ToString();
                var tail = all.Substring(all.Length - Window);
                // Real sentences (several different words), not a run of one character or a table of numbers.
                var words = new HashSet<string>(Regex.Matches(tail, @"\p{L}{3,}").Cast<Match>().Select(m => m.Value.ToLowerInvariant()));
                if (words.Count >= 6 && Occurrences(all, tail) >= MaxRepeats)
                {
                    Looping = true;
                    Reason = "it was writing the same text again and again";
                }
            }
        }

        private static int Occurrences(string text, string piece)
        {
            var count = 0;
            for (var at = text.IndexOf(piece, StringComparison.Ordinal); at >= 0; at = text.IndexOf(piece, at + 1, StringComparison.Ordinal))
                if (++count >= MaxRepeats) break;
            return count;
        }

        /// <summary>The start of a looping text, to keep in the conversation instead of all of it.</summary>
        public static string Shorten(string text, int keep = 1200)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= keep) return text;
            return text.Substring(0, keep) + "\n[… cut by Dilan: it was going round in circles]";
        }
    }
}
