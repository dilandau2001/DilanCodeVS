using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// Review the branch before the pull request: the whole change against the base branch (commits and what is not committed),
    /// with the changed lines that no test runs, which Dilan measures itself (a coverage run, no model). The agent reports what it
    /// finds next to the lines and ends with the commit message and the pull request it proposes.
    /// </summary>
    public static class BranchReview
    {
        /// <summary>A changed file with the changed lines that no test runs.</summary>
        public sealed class Untested
        {
            public string File { get; set; }
            public List<int> Lines { get; } = new List<int>();
            /// <summary>How many of its changed lines the tests can run (code, not blanks or declarations).</summary>
            public int Coverable { get; set; }
        }

        private static readonly string[] CodeExtensions = { ".cs", ".vb", ".fs" };

        /// <summary>
        /// The changed lines of each file that the coverage report knows and no test ran. Files the report does not have (other
        /// languages, projects without tests) are left out: nothing can be said of them.
        /// </summary>
        public static List<Untested> UntestedChanges(BranchDiff diff, IReadOnlyDictionary<string, Dictionary<int, bool>> coverage)
        {
            var result = new List<Untested>();
            if (diff == null || coverage == null) return result;
            foreach (var file in diff.Files)
            {
                if (!CodeExtensions.Contains(Path.GetExtension(file.Key), StringComparer.OrdinalIgnoreCase) || IsTestCode(file.Key)) continue;
                if (!coverage.TryGetValue(file.Key, out var lines) || lines.Count == 0) continue;
                var changed = file.Value.SelectMany(r => Enumerable.Range(r.Start, Math.Max(0, r.Count))).Distinct();
                var item = new Untested { File = file.Key };
                foreach (var line in changed.OrderBy(l => l))
                {
                    if (!lines.TryGetValue(line, out var hit)) continue;
                    item.Coverable++;
                    if (!hit) item.Lines.Add(line);
                }
                if (item.Lines.Count > 0) result.Add(item);
            }
            return result.OrderByDescending(u => u.Lines.Count).ToList();
        }

        /// <summary>The tests themselves: a line of a test helper that no test runs is not a missing test.</summary>
        public static bool IsTestCode(string path)
        {
            var parts = path.Split('\\', '/');
            return parts.Take(parts.Length - 1).Any(p => p.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".Test", StringComparison.OrdinalIgnoreCase)
                                                     || p.Equals("test", StringComparison.OrdinalIgnoreCase) || p.Equals("tests", StringComparison.OrdinalIgnoreCase))
                   || Path.GetFileNameWithoutExtension(path).EndsWith("Tests", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// What Dilan gives the agent: the branch, its commits and files, what no test covers, and how the tests ended in that run
        /// (testsPassed null: they did not run), so the pull request does not say they pass when they do not.
        /// </summary>
        public static string Evidence(BranchDiff diff, List<Untested> untested, string coverageNote, bool? testsPassed = null)
        {
            var text = new StringBuilder("<branch_review>\n");
            text.Append(TestInvestigation.Describe(diff).TrimEnd()).Append('\n');
            if (testsPassed != null)
                text.Append(testsPassed.Value
                    ? "\nDilan ran all the tests (with coverage): they all pass.\n"
                    : "\nDilan ran all the tests (with coverage): SOME FAIL. Say so in the pull request; run runTests to see which.\n");
            text.Append("\nChanged lines that no test runs (measured by Dilan with a coverage run of the tests):\n");
            if (!string.IsNullOrEmpty(coverageNote)) text.Append("  ").Append(coverageNote).Append('\n');
            else if (untested.Count == 0) text.Append("  None: the tests run every changed line they can measure.\n");
            foreach (var item in untested.Take(30))
                text.Append("  ").Append(item.File).Append(": lines ").Append(CoverageReport.Ranges(item.Lines))
                    .Append($" ({item.Lines.Count} of the {item.Coverable} changed lines with code)").Append('\n');
            return text.Append("</branch_review>").ToString();
        }

        public const string Prompt =
            "Review this branch before its pull request: the whole change against the base branch, committed and not (the summary is " +
            "below; read the diff of each file with branchChanges filePath, and the code around when you need it). Look for bugs, " +
            "risks (security, concurrency, error handling, breaking changes for callers) and code that could be simpler; check that " +
            "what each commit says matches what it does. Report each problem with reportFindings (file, line, severity, and in the " +
            "message what is wrong and how to fix it), so the user sees it next to the line and in the Error List. Include as a " +
            "warning each change of behavior that no test runs (the list below), naming the method and the case a test should check. " +
            "Do not change anything, do not commit and do not push. End with: 1) a short summary of the findings by severity; 2) if " +
            "there are changes not committed yet, a commit message for them; 3) the title and description of the pull request " +
            "(what it changes and why, how it was tested, and what the reviewer should look at). Say a test passes only if a run " +
            "below or one of yours shows it.";

        public const string FixAfterReview =
            "Fix the findings of your review that are errors or warnings (and write the tests you said are missing), saying before " +
            "each edit why; build and run the tests until they pass. Do not commit and do not push.";
    }
}
