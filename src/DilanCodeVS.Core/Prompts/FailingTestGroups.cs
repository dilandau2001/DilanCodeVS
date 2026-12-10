using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// Many failing tests do not fit in one conversation: the output of each run fills the context. Dilan groups the failures by
    /// likely cause (the same message once values are left out, the same code under test) and each group is fixed in a
    /// conversation of its own, then checked by running only its tests. Done by Dilan, not left to the model.
    /// </summary>
    public static class FailingTestGroups
    {
        /// <summary>Up to this many failing tests are fixed in one conversation, as before.</summary>
        public const int OneConversation = 3;
        public const int MaxPerGroup = 8;

        public sealed class Failure
        {
            public string Test { get; set; }
            public string Message { get; set; }
            public string StackTrace { get; set; }
        }

        public sealed class Group
        {
            public string Title { get; set; }
            public List<Failure> Tests { get; } = new List<Failure>();
            /// <summary>The runTests filter of its tests.</summary>
            public string Filter => string.Join("|", Tests.Select(t => t.Test));
        }

        /// <summary>The failures of a runTests result.</summary>
        public static List<Failure> Read(JObject run) =>
            (run?["failures"] as JArray ?? new JArray()).OfType<JObject>()
                .Select(f => new Failure { Test = (string)f["test"], Message = (string)f["message"], StackTrace = (string)f["stackTrace"] })
                .Where(f => !string.IsNullOrEmpty(f.Test)).ToList();

        private static readonly Regex Values = new Regex(@"""[^""]*""|'[^']*'|\b0x[0-9a-fA-F]+\b|\b[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}\b|\d+([.,]\d+)?", RegexOptions.Compiled);
        private static readonly Regex Frame = new Regex(@"at (?<method>[^\r\n(]+)\([^\r\n]*\) in (?<file>[^\r\n]+?):line (?<line>\d+)", RegexOptions.Compiled);

        /// <summary>The message without its values: "Expected: 1 Actual: 0" and "Expected: 5 Actual: 2" are the same failure.</summary>
        public static string Shape(string message)
        {
            var first = (message ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            return Regex.Replace(Values.Replace(first, "#"), @"\s+", " ");
        }

        /// <summary>The code under test where it failed: the first frame with source that is not in the test's own file.</summary>
        public static string CodeUnderTest(Failure failure)
        {
            var frames = Frame.Matches(failure.StackTrace ?? "").Cast<Match>().ToList();
            if (frames.Count == 0) return null;
            var testFile = frames.Last().Groups["file"].Value;
            var inner = frames.FirstOrDefault(f => !string.Equals(f.Groups["file"].Value, testFile, StringComparison.OrdinalIgnoreCase));
            return inner == null ? null : inner.Groups["method"].Value.Trim();
        }

        public static List<Group> Make(IEnumerable<Failure> failures)
        {
            var groups = new List<Group>();
            foreach (var cause in failures.GroupBy(f => (CodeUnderTest(f) ?? "test " + Class(f.Test)) + " | " + Shape(f.Message)).OrderByDescending(g => g.Count()))
            {
                var list = cause.ToList();
                for (var i = 0; i < list.Count; i += MaxPerGroup)
                {
                    var group = new Group();
                    group.Tests.AddRange(list.Skip(i).Take(MaxPerGroup));
                    var where = CodeUnderTest(list[0]);
                    group.Title = $"{group.Tests.Count} test{(group.Tests.Count == 1 ? "" : "s")}: " +
                                  (where != null ? "fail in " + Short(where) : Class(list[0].Test)) + " (" + Cut(Shape(list[0].Message), 60) + ")";
                    groups.Add(group);
                }
            }
            return groups;
        }

        /// <summary>The request of a group, in a conversation of its own: its failures, and checking only its tests.</summary>
        public static string Prompt(Group group, int index, int count)
        {
            var text = new StringBuilder();
            text.Append($"Fix these failing tests (group {index} of {count}; the other groups are fixed in other conversations, leave them alone). ")
                .Append("They seem to fail for the same cause: find it from the failures below (read the code under test and the tests; ")
                .Append("branchChanges says whether the branch changed it), fix the code (or the test, only if the test is what is wrong), ")
                .Append("saying before each edit why, and run only these tests with runTests filter \"").Append(group.Filter).Append("\" until they pass. ")
                .Append("End saying the cause, what you changed and the result.\n\n<failures>\n");
            foreach (var test in group.Tests)
            {
                text.Append("- ").Append(test.Test).Append('\n');
                text.Append("  ").Append(Cut((test.Message ?? "").Trim().Replace("\r", "").Replace("\n", "\n  "), 600)).Append('\n');
                var frames = Frame.Matches(test.StackTrace ?? "").Cast<Match>().Take(4).Select(m => $"{m.Groups["method"].Value.Trim()} ({Path.GetFileName(m.Groups["file"].Value)}:{m.Groups["line"].Value})");
                var stack = string.Join(" <- ", frames);
                if (stack.Length > 0) text.Append("  at ").Append(stack).Append('\n');
            }
            return text.Append("</failures>").ToString();
        }

        private static string Class(string test)
        {
            var name = test ?? "";
            var paren = name.IndexOf('(');
            if (paren > 0) name = name.Substring(0, paren);
            var dot = name.LastIndexOf('.');
            return dot > 0 ? name.Substring(0, dot) : name;
        }

        private static string Short(string method)
        {
            var parts = method.Split('.');
            return parts.Length <= 2 ? method : parts[parts.Length - 2] + "." + parts[parts.Length - 1];
        }

        private static string Cut(string text, int max) => text.Length > max ? text.Substring(0, max) + "…" : text;
    }
}
