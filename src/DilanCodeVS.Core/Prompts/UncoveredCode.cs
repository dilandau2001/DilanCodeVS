using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DilanCodeVS.Core.Cli;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// Write Unit Tests, starting from what no test runs: Dilan measures the coverage itself (a test run, no model), the agent
    /// gets the lines of the code that no test runs, writes tests for them and runs them, and Dilan measures again at the end
    /// to show what the new tests cover.
    /// </summary>
    public static class UncoveredCode
    {
        /// <summary>The code to test: lines FirstLine-LastLine (1-based, inclusive) of a file, or all of it.</summary>
        public sealed class Scope
        {
            public string File { get; set; }
            public int FirstLine { get; set; } = 1;
            public int LastLine { get; set; } = int.MaxValue;
            /// <summary>How the request names it ("the method Pay (lines 10-20 of C:\...\Checkout.cs)").</summary>
            public string About { get; set; }
        }

        private static readonly string[] CodeExtensions = { ".cs", ".vb", ".fs" };
        private static readonly string[] NotSource = { "bin", "obj", ".vs", ".git", "node_modules", "packages", "TestResults" };

        /// <summary>
        /// The files of what is selected in Solution Explorer: a code file as it is, a project (its file) or a folder by the
        /// code files under it, without build output or test code.
        /// </summary>
        public static List<Scope> ScopesFor(IEnumerable<string> paths)
        {
            var files = new List<string>();
            foreach (var path in paths)
            {
                if (System.IO.File.Exists(path) && CodeExtensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) { files.Add(path); continue; }
                var folder = System.IO.Directory.Exists(path) ? path : System.IO.File.Exists(path) ? System.IO.Path.GetDirectoryName(path) : null;
                if (folder == null) continue;
                var pending = new Stack<string>(new[] { folder });
                while (pending.Count > 0 && files.Count < 2000)
                {
                    var current = pending.Pop();
                    try
                    {
                        files.AddRange(System.IO.Directory.EnumerateFiles(current).Where(f => CodeExtensions.Contains(System.IO.Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)));
                        foreach (var sub in System.IO.Directory.EnumerateDirectories(current))
                            if (!NotSource.Contains(System.IO.Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) pending.Push(sub);
                    }
                    catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { }
                }
            }
            return files.Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !BranchReview.IsTestCode(f))
                .Select(f => new Scope { File = f, About = "the file " + f }).ToList();
        }

        /// <summary>The scopes to give the agent: those with lines no test runs, the most first (a whole project can have hundreds).</summary>
        public static List<(Scope Scope, Measure Measure)> Worth(IEnumerable<(Scope Scope, Measure Measure)> measured, int max = 8) =>
            measured.Where(m => !m.Measure.Known || m.Measure.Uncovered.Count > 0 && m.Measure.Coverable > 0)
                .OrderByDescending(m => m.Measure.Known ? m.Measure.Uncovered.Count : 0).ThenBy(m => m.Measure.Known ? 1 : 0)
                .Take(max).ToList();

        /// <summary>Coverable lines of a scope and those that no test runs.</summary>
        public sealed class Measure
        {
            public int Coverable { get; set; }
            public List<int> Uncovered { get; } = new List<int>();
            /// <summary>False when the coverage report has nothing of that file (no test reaches its project).</summary>
            public bool Known { get; set; }
            public int Covered => Coverable - Uncovered.Count;
        }

        private static readonly System.Text.RegularExpressions.Regex Constant =
            new System.Text.RegularExpressions.Regex(@"^\s*(?:(?:public|private|protected|internal|new)\s+)*(?:const\s|Const\s|(?:Public|Private|Friend|Protected)\s+Const\s)");

        /// <summary>What the coverage says of the scope.</summary>
        public static Measure Of(Scope scope, IReadOnlyDictionary<string, Dictionary<int, bool>> coverage, string[] source = null)
        {
            var result = new Measure();
            var lines = Find(coverage, scope.File);
            if (lines == null) return result;
            result.Known = true;
            foreach (var line in lines.Where(l => l.Key >= scope.FirstLine && l.Key <= scope.LastLine).OrderBy(l => l.Key))
            {
                // A constant is listed by the report but never runs: no test can cover it.
                if (source != null && line.Key <= source.Length && Constant.IsMatch(source[line.Key - 1])) continue;
                result.Coverable++;
                if (!line.Value) result.Uncovered.Add(line.Key);
            }
            return result;
        }

        // The report names files with absolute paths; a path written differently (another drive letter case, a link) is found by its end.
        private static Dictionary<int, bool> Find(IReadOnlyDictionary<string, Dictionary<int, bool>> coverage, string file)
        {
            if (coverage == null || string.IsNullOrEmpty(file)) return null;
            if (coverage.TryGetValue(file, out var exact)) return exact;
            var name = file.Replace('/', '\\');
            return coverage.FirstOrDefault(c => c.Key.Replace('/', '\\').EndsWith("\\" + System.IO.Path.GetFileName(name), StringComparison.OrdinalIgnoreCase) &&
                                                (name.EndsWith(c.Key.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase) ||
                                                 c.Key.Replace('/', '\\').EndsWith(name, StringComparison.OrdinalIgnoreCase))).Value;
        }

        /// <summary>
        /// The block given with the request: per scope, how much the tests run and the code with the lines no test runs marked
        /// (only around them when the scope is long).
        /// </summary>
        public static string Evidence(IReadOnlyList<(Scope Scope, Measure Measure, string[] Source)> scopes, string note, bool? testsPassed)
        {
            var text = new StringBuilder("<coverage>\n");
            if (note != null) text.Append(note).Append('\n');
            if (testsPassed == false) text.Append("Some tests of the solution FAIL already (before your changes): do not try to fix them, only add tests.\n");
            foreach (var (scope, measure, source) in scopes)
            {
                text.Append('\n').Append(scope.About ?? scope.File).Append(":\n");
                if (!measure.Known)
                {
                    text.Append("No test runs any of this code (its project is not reached by any test). Write tests for it from scratch.\n");
                    continue;
                }
                if (measure.Coverable == 0) { text.Append("Nothing here that tests can run (no executable lines).\n"); continue; }
                text.Append($"The tests run {measure.Covered} of its {measure.Coverable} executable lines. ");
                if (measure.Uncovered.Count == 0) { text.Append("All of them are covered already.\n"); continue; }
                text.Append("Lines that no test runs: ").Append(CoverageReport.Ranges(measure.Uncovered)).Append(".\n");
                if (source != null) text.Append(Marked(source, scope, measure.Uncovered));
            }
            return text.Append("</coverage>").ToString();
        }

        /// <summary>The code of the scope with "✗" on the lines no test runs; a long scope only around them.</summary>
        public static string Marked(string[] source, Scope scope, IReadOnlyCollection<int> uncovered)
        {
            var first = Math.Max(1, scope.FirstLine);
            var last = Math.Min(source.Length, scope.LastLine);
            var missing = new HashSet<int>(uncovered);
            var shown = new HashSet<int>();
            if (last - first < 80) for (var n = first; n <= last; n++) shown.Add(n);
            else foreach (var line in uncovered) for (var n = Math.Max(first, line - 3); n <= Math.Min(last, line + 3); n++) shown.Add(n);
            var text = new StringBuilder("```\n");
            var previous = 0;
            foreach (var n in shown.OrderBy(n => n).Take(400))
            {
                if (previous != 0 && n > previous + 1) text.Append("   ...\n");
                text.Append(missing.Contains(n) ? "✗ " : "  ").Append(n.ToString().PadLeft(4)).Append("  ").Append(source[n - 1]).Append('\n');
                previous = n;
            }
            return text.Append("```\n").ToString();
        }

        public static string Prompt(string about) =>
            $"Write unit tests for {about}, aimed at the lines that no test runs yet (marked ✗ in the coverage below, which Dilan measured " +
            "by running the tests). Put them where the tests of this code already are (or in the test project of its project), following " +
            "their conventions (framework, names, helpers). Think of the inputs that reach each of those lines and of the edge cases, and " +
            "assert the results, not only that nothing throws. Run the new tests with runTests until they pass. Only add tests: do not " +
            "change the existing tests (not even those that fail) nor the code under test. If a test shows a bug, keep the test asserting " +
            "what the code should give, and say so (with the input, what it gives and what it should give) instead of fixing the code or " +
            "changing the test to pass. " +
            "End with the tests you added and which lines or branches each one now covers. Dilan measures the coverage again afterwards.";

        /// <summary>The check at the end: the coverage of each scope before and after.</summary>
        public static string Summary(IReadOnlyList<(Scope Scope, Measure Before, Measure After)> scopes, bool? testsPassed)
        {
            var text = new StringBuilder();
            foreach (var (scope, before, after) in scopes)
            {
                var name = System.IO.Path.GetFileName(scope.File) + (scope.FirstLine > 1 || scope.LastLine < int.MaxValue ? $" (lines {scope.FirstLine}-{scope.LastLine})" : "");
                if (!after.Known || after.Coverable == 0) { text.Append($"{name}: no test runs it yet.\n"); continue; }
                text.Append($"{name}: {Percent(before)} → {after.Covered} of {after.Coverable} lines run by tests ({after.Covered * 100 / after.Coverable}%).");
                text.Append(after.Uncovered.Count == 0 ? " All covered.\n" : " Still not run: lines " + CoverageReport.Ranges(after.Uncovered) + ".\n");
            }
            if (testsPassed == false) text.Append("⚠️ Some tests fail: look at the Test Explorer.\n");
            return text.ToString().TrimEnd();
        }

        private static string Percent(Measure m) => !m.Known || m.Coverable == 0 ? "0" : $"{m.Covered} of {m.Coverable} ({m.Covered * 100 / m.Coverable}%)";
    }
}
