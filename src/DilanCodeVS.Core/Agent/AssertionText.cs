using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// The failed checks of a test message, one line each ("invoice.shipping is 39.9, expected 19.90"). Google Test
    /// writes an equality on five lines, each value under its expression with "Which is:", and models took the value
    /// of the expected side for the value obtained. .NET frameworks already say Expected and Actual: nothing is added.
    /// </summary>
    public static class AssertionText
    {
        // Expected equality of these values:\n  a\n    Which is: x\n  b\n    Which is: y   (each "Which is" only when it differs)
        private static readonly Regex Equality = new Regex(
            @"Expected equality of these values:\r?\n  (?<a>[^\r\n]+)\r?\n(?:    Which is: (?<av>[^\r\n]+)\r?\n)?  (?<b>[^\r\n]+)(?:\r?\n    Which is: (?<bv>[^\r\n]+))?",
            RegexOptions.Compiled);

        // Expected: (a) != (b), actual: x vs y   (EXPECT_NE, EXPECT_LT, EXPECT_GE...)
        private static readonly Regex Comparison = new Regex(@"Expected: \((?<a>.+?)\) (?<op>[!<>=]=?) \((?<b>.+?)\), actual: (?<av>.+?) vs (?<bv>[^\r\n]+)", RegexOptions.Compiled);

        // Value of: x\n  Actual: false\nExpected: true
        private static readonly Regex Boolean = new Regex(@"Value of: (?<a>[^\r\n]+)\r?\n\s*Actual: (?<av>[^\r\n]+)\r?\n\s*Expected: (?<bv>[^\r\n]+)", RegexOptions.Compiled);

        // The difference between a and b is d, which exceeds e, where\na evaluates to x,\nb evaluates to y, and
        private static readonly Regex Near = new Regex(
            @"The difference between (?<a>.+?) and (?<b>.+?) is (?<d>\S+), which exceeds (?<e>[^,]+), where\r?\n.+? evaluates to (?<av>[^,\r\n]+),\r?\n.+? evaluates to (?<bv>[^,\r\n]+)",
            RegexOptions.Compiled);

        // A literal written in the test (a number, a string, a character, true or false): the expected side.
        private static readonly Regex Literal = new Regex(@"^(?:[-+]?[\d.]+(?:[eE][-+]?\d+)?[fFuUlL]*|"".*""|L"".*""|'.'|true|false|nullptr|NULL)$", RegexOptions.Compiled);

        public static List<string> Read(string message)
        {
            var checks = new List<string>();
            if (string.IsNullOrEmpty(message)) return checks;
            foreach (Match m in Equality.Matches(message))
            {
                string a = m.Groups["a"].Value.Trim(), b = m.Groups["b"].Value.Trim();
                string av = Value(m.Groups["av"], a), bv = Value(m.Groups["bv"], b);
                checks.Add(Describe(a, av, b, bv, "equal"));
            }
            foreach (Match m in Comparison.Matches(message))
                checks.Add($"{m.Groups["a"].Value} {m.Groups["op"].Value} {m.Groups["b"].Value} is false: {m.Groups["a"].Value} is {m.Groups["av"].Value}, {m.Groups["b"].Value} is {m.Groups["bv"].Value.Trim()}");
            foreach (Match m in Boolean.Matches(message))
                checks.Add($"{m.Groups["a"].Value.Trim()} is {m.Groups["av"].Value.Trim()}, expected {m.Groups["bv"].Value.Trim()}");
            foreach (Match m in Near.Matches(message))
            {
                string a = m.Groups["a"].Value.Trim(), b = m.Groups["b"].Value.Trim();
                checks.Add(Describe(a, m.Groups["av"].Value.Trim(), b, m.Groups["bv"].Value.Trim(), $"within {m.Groups["e"].Value.Trim()} (they differ by {m.Groups["d"].Value})"));
            }
            return checks.Distinct().ToList();
        }

        private static string Value(Group group, string expression) => group.Success ? group.Value.Trim() : expression;

        /// <summary>
        /// The side that is a literal is what the test expects; the other, what the code computed. The literal is kept as
        /// the test wrote it (19.90, not its double 19.899999999999999).
        /// </summary>
        private static string Describe(string a, string av, string b, string bv, string how)
        {
            bool aLiteral = Literal.IsMatch(a), bLiteral = Literal.IsMatch(b);
            if (aLiteral && !bLiteral) return $"{b} is {bv}, expected {a}";
            if (bLiteral && !aLiteral) return $"{a} is {av}, expected {b}";
            return $"{a} ({av}) and {b} ({bv}) are not {how}";
        }
    }
}
