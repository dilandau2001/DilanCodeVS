using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// Conventions learned from the user's corrections ("here we use Result&lt;T&gt;, not exceptions"): the agent proposes the rule
    /// and the user saves it, in the project's CLAUDE.md (shared with the team) or CLAUDE.local.md (only theirs), so no
    /// conversation has to be told again. Both Dilan's agent and Claude Code read those files at the start of a conversation.
    /// </summary>
    public static class Conventions
    {
        public const string Heading = "## Conventions";

        /// <summary>What the agent is told (system prompt): when to propose a convention, and when not.</summary>
        public const string Instruction =
            "When the user corrects how something must be done in this project (a convention that holds beyond this task: the style, " +
            "the libraries or patterns to use or avoid, naming, where things go, how to build or test), follow it and also call " +
            "suggestConvention with the rule in one short sentence, so the user can save it for the next conversations. Not for a " +
            "one-off request or a fix of this task only, and not for a rule the project instructions already have.";

        // Words with which people state a rule of their project ("here we always...", "never use...", "en este proyecto...").
        private static readonly Regex Teaching = new Regex(
            @"\b(always|never|in this (project|repo|solution|codebase)|here we|we (always|never|use|don't|do not|prefer)|don't use|do not use|" +
            @"prefer|instead of|our convention|the convention|siempre|nunca|en este (proyecto|repo|repositorio|c[oó]digo)|aqu[ií] (usamos|se usa|no)|" +
            @"usamos|no (uses|usamos|se usa)|preferimos|en lugar de|en vez de|la convenci[oó]n|nuestra convenci[oó]n)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Whether a message may state a convention: then it gets the reminder below (small models miss the system prompt).</summary>
        public static bool MayTeach(string text) => !string.IsNullOrEmpty(text) && Teaching.IsMatch(text);

        /// <summary>
        /// The sentences of a message that state a rule ("Ojo: en este proyecto el dinero siempre se redondea con X" → "en este
        /// proyecto el dinero siempre se redondea con X"), joined; null when none does. Offered by Dilan itself, whatever the model does.
        /// </summary>
        public static string FromMessage(string text)
        {
            if (!MayTeach(text)) return null;
            var sentences = Regex.Split(text, @"(?<=[.!?])\s+|\r?\n")
                .Select(s => Regex.Replace(s.Trim(), @"^[\p{L}]{1,12}\s*:\s*", ""))
                .Where(s => s.Length > 0 && Teaching.IsMatch(s)).ToList();
            if (sentences.Count == 0) return null;
            var rule = Clean(string.Join(" ", sentences));
            if (rule.Length > 300) return null;
            return char.ToUpperInvariant(rule[0]) + rule.Substring(1);
        }

        public const string Reminder =
            "<convention>If this message states a rule of the project that holds beyond this task, follow it and also call suggestConvention " +
            "with it in one sentence (the user decides whether to save it).</convention>";

        /// <summary>
        /// The file with the rule added as a bullet at the end of its "## Conventions" section (created at the end if missing);
        /// null when it is there already.
        /// </summary>
        public static string Add(string content, string rule)
        {
            rule = Clean(rule);
            if (rule.Length == 0) return null;
            content = content ?? "";
            if (Contains(content, rule)) return null;
            var newline = content.Contains("\r\n") ? "\r\n" : "\n";
            var lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
            var start = lines.FindIndex(l => l.Trim().Equals(Heading, StringComparison.OrdinalIgnoreCase));
            if (start < 0)
            {
                var body = content.TrimEnd();
                return (body.Length > 0 ? body + newline + newline : "") + Heading + newline + newline + "- " + rule + newline;
            }
            // The end of the section: the next heading of the same or a higher level, or the end of the file.
            var end = start + 1;
            while (end < lines.Count && !Regex.IsMatch(lines[end], @"^#{1,2}\s")) end++;
            var last = end - 1;
            while (last > start && lines[last].Trim().Length == 0) last--;
            lines.Insert(last + 1, "- " + rule);
            var result = string.Join(newline, lines);
            return result.EndsWith(newline) ? result : result + newline;
        }

        /// <summary>Whether the file has that rule already (ignoring case, spaces and the final full stop).</summary>
        public static bool Contains(string content, string rule)
        {
            var wanted = Key(rule);
            return (content ?? "").Split('\n').Any(l => Key(Regex.Replace(l, @"^\s*[-*]\s+", "")) == wanted);
        }

        /// <summary>One line, without list marks or surrounding quotes.</summary>
        public static string Clean(string rule) =>
            Regex.Replace((rule ?? "").Trim().Trim('"', '“', '”', '«', '»').Trim(), @"\s+", " ").TrimStart('-', '*', ' ');

        private static string Key(string text) => Regex.Replace(Clean(text).TrimEnd('.', ' ').ToLowerInvariant(), @"\s+", " ");
    }
}
