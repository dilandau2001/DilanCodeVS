using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// Whether a message only asks something ("why does this fail?", "¿qué hace esto?") or asks for a change ("fix it", "arréglalo",
    /// "why does it fail? fix it"). A question gets an answer: the cause, the evidence and the change the agent would make, which the
    /// user then asks for. Without this, models with a test failing in front of them answered questions with edits.
    /// </summary>
    public static class UserIntent
    {
        // A verb that asks for a change, at the start of a clause (after "please", "can you", "quiero que"...): imperative,
        // infinitive or subjunctive. Nouns ("el cambio", "the change") are not at the start of a clause, so they do not count.
        private static readonly Regex Action = new Regex(
            @"^(arr[eé]gl|corr[ií]g|corrij|corregir|c[aá]mbi[ae]|cambiar|modif[ií]c|modifiqu|implem[eé]nt|añ[aá]d|agr[eé]g|qu[ií]t[ae]|quitar|elim[ií]n|" +
            @"b[oó]rr[ae]|borrar|refactor[ií][zc]|ren[oó]mbr|crea\b|cr[eé]al|crear|escr[ií]b|haz\b|hazlo|hazme|hacer\b|hagas|haga\b|apl[ií]c|apliqu|soluci[oó]n|" +
            @"resu[eé]lv|resolver|optim[ií][zc]|actual[ií][zc]|mu[eé]v|mover|reempl[aá][zc]|sustit[uú]|pon\b|ponlo|poner|ed[ií]t|" +
            @"fix|change|add|remove|delete|implement|refactor|rename|create|write|make|apply|update|move|replace|solve|resolve|optimi[sz]e|modify|do\s+it|go\s+ahead)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // What comes before the verb of a request and says nothing about it.
        private static readonly Regex Lead = new Regex(
            @"^(please|por\s+favor|can\s+you|could\s+you|would\s+you|will\s+you|you\s+can|i\s+want\s+you\s+to|i'd\s+like\s+you\s+to|go\s+ahead\s+and|" +
            @"puedes|podrías|podrias|puede|quiero\s+que|necesito\s+que|me\s+gustaría\s+que|ahora|now|then|luego|después|despues|entonces|so|" +
            @"y|and|also|también|tambien|just|solo|sólo|ok|vale|bien|sí|si|yes|lo|la|los|las|le|les|me|te|se)\b[\s,]*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Asking = new Regex(
            @"^(why|what|how|where|when|which|who|is|are|does|do|did|can|could|should|would|will|explain|tell\s+me|" +
            @"por\s*qu[eé]|porqu[eé]|qu[eé]|c[oó]mo|d[oó]nde|cu[aá]ndo|cu[aá]l|cu[aá]les|qui[eé]n|explica|expl[ií]came|dime|es|son|hay|tiene)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public const string AnswerFirst =
            "The user asked a question, not for a change: answer it now, in text. Say what happens and why, with the evidence (file:line, " +
            "values, the test's result), and, if something should change, the change you would make (file, line, what and why) without " +
            "making it. End by offering to apply it; edit only when the user asks for it.";

        /// <summary>The block that ends a message: answer in the language the user wrote it in, quoting the start of it.</summary>
        public static string LanguageReminder(string text)
        {
            var words = Regex.Replace(text ?? "", @"\s+", " ").Trim();
            if (words.Length > 120) words = words.Substring(0, 120) + "…";
            return "<reply_language>Answer in the language of the user's message: \"" + words.Replace("\"", "'") + "\"</reply_language>";
        }

        /// <summary>True when the message asks something and does not ask for any change.</summary>
        public static bool IsQuestion(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim();
            if (text.StartsWith("/", StringComparison.Ordinal)) return false;
            var clauses = Regex.Split(text, @"[.,;:!?¿¡\n]+|\s+(?:y|and|then|luego|después|pero|but)\s+", RegexOptions.IgnoreCase)
                .Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
            if (clauses.Any(c => Action.IsMatch(StripLead(c)))) return false;
            return text.IndexOf('?') >= 0 || text.IndexOf('¿') >= 0 || clauses.Any(c => Asking.IsMatch(StripLead(c)));
        }

        private static string StripLead(string clause)
        {
            for (var i = 0; i < 6; i++)
            {
                var stripped = Lead.Replace(clause, "", 1);
                if (stripped == clause) break;
                clause = stripped;
            }
            return clause;
        }
    }
}
