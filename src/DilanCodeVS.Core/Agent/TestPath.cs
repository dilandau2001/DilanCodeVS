using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Where one test went in the code, from a code coverage report (Cobertura) of a run of that test alone: the functions
    /// and lines of the solution's code that ran, the lines of those functions that did not (the branch not taken), and
    /// the changed lines it ran (the first suspects). No breakpoint needed, as a profiler's report.
    /// </summary>
    public static class TestPath
    {
        public sealed class FileRun
        {
            public string File { get; set; }
            /// <summary>The functions that ran, with their lines that ran and those that did not.</summary>
            public List<(string Method, SortedSet<int> Ran, SortedSet<int> NotRun)> Methods { get; } = new List<(string, SortedSet<int>, SortedSet<int>)>();
            public SortedSet<int> Ran { get; } = new SortedSet<int>();
        }

        /// <summary>The files of a Cobertura report with something that ran, merged by file (a file may come in several classes).</summary>
        public static List<FileRun> Parse(string cobertura, Func<string, bool> include)
        {
            var files = new Dictionary<string, FileRun>(StringComparer.OrdinalIgnoreCase);
            var methods = new Dictionary<(string, string), (SortedSet<int> Ran, SortedSet<int> NotRun)>();
            var document = XDocument.Parse(cobertura);
            foreach (var type in document.Descendants("class"))
            {
                var file = (string)type.Attribute("filename");
                if (string.IsNullOrEmpty(file) || (include != null && !include(file))) continue;
                foreach (var method in type.Descendants("method"))
                {
                    var name = Simplify((string)method.Attribute("name") ?? "?");
                    var lines = method.Descendants("line").Select(l => (Number: (int?)l.Attribute("number") ?? 0, Hits: (long?)l.Attribute("hits") ?? 0)).ToList();
                    if (!lines.Any(l => l.Hits > 0)) continue;
                    if (!files.TryGetValue(file, out var run)) files[file] = run = new FileRun { File = file };
                    if (!methods.TryGetValue((file, name), out var sets))
                    {
                        sets = (new SortedSet<int>(), new SortedSet<int>());
                        methods[(file, name)] = sets;
                        run.Methods.Add((name, sets.Ran, sets.NotRun));
                    }
                    foreach (var line in lines)
                    {
                        if (line.Hits > 0) { sets.Ran.Add(line.Number); run.Ran.Add(line.Number); }
                        else sets.NotRun.Add(line.Number);
                    }
                }
            }
            // A line that ran in one instance of a template or an inlined copy ran.
            foreach (var pair in methods) pair.Value.NotRun.ExceptWith(pair.Value.Ran);
            return files.Values.ToList();
        }

        // "Airbus::Mpm::GenerateCmd::generateObstacles(...)" → "GenerateCmd::generateObstacles": enough to know it, and short.
        private static string Simplify(string method)
        {
            var name = Regex.Replace(method, @"\(.*$", "");
            var parts = name.Split(new[] { "::" }, StringSplitOptions.None);
            return parts.Length > 2 ? string.Join("::", parts.Skip(parts.Length - 2)) : name;
        }

        /// <summary>Line numbers as ranges: 8-11, 13.</summary>
        public static string Ranges(IEnumerable<int> lines, int max = 12)
        {
            var list = lines.Distinct().OrderBy(l => l).ToList();
            var parts = new List<string>();
            for (var i = 0; i < list.Count;)
            {
                var start = list[i];
                while (i + 1 < list.Count && list[i + 1] == list[i] + 1) i++;
                parts.Add(start == list[i] ? start.ToString() : $"{start}-{list[i]}");
                i++;
            }
            return string.Join(", ", parts.Take(max)) + (parts.Count > max ? ", …" : "");
        }

        /// <summary>
        /// Adds to the failure where the test went (ranThrough) and the changed lines it ran (changedAndRan), with their text.
        /// The code under test first and the test files after; at most maxFiles files.
        /// </summary>
        public static void Annotate(JObject failure, List<FileRun> runs, BranchDiff diff, string root, int maxFiles = 15)
        {
            if (failure == null || runs == null || runs.Count == 0) return;
            bool IsTest(string f) => Regex.IsMatch(Path.GetFileName(f), @"test", RegexOptions.IgnoreCase) || Regex.IsMatch(f, @"[\\/]tests?[\\/]", RegexOptions.IgnoreCase);
            bool Changed(string f) => diff != null && (diff.Files.ContainsKey(f) || diff.Untracked.Contains(f, StringComparer.OrdinalIgnoreCase));
            var ordered = runs.OrderBy(r => Changed(r.File) ? 0 : 1).ThenBy(r => IsTest(r.File) ? 1 : 0).ThenBy(r => r.File, StringComparer.OrdinalIgnoreCase).ToList();
            failure["ranThrough"] = new JArray(ordered.Take(maxFiles).Select(r =>
                Relative(root, r.File) + ": " + string.Join("; ", r.Methods.Take(8).Select(m =>
                    m.Method + " (" + Ranges(m.Ran) + (m.NotRun.Count > 0 ? "; not run: " + Ranges(m.NotRun, 6) : "") + ")"))
                + (r.Methods.Count > 8 ? $"; … {r.Methods.Count - 8} more functions" : "")));
            if (ordered.Count > maxFiles) failure["ranThroughMore"] = $"{ordered.Count - maxFiles} more files of the solution ran";

            if (diff == null) return;
            var suspects = new List<string>();
            foreach (var run in ordered)
            {
                if (diff.Untracked.Contains(run.File, StringComparer.OrdinalIgnoreCase))
                {
                    suspects.Add($"{Relative(root, run.File)}: lines {Ranges(run.Ran)} [new file, not in git yet]");
                    continue;
                }
                if (!diff.Files.TryGetValue(run.File, out var ranges)) continue;
                foreach (var line in run.Ran.Where(l => ranges.Any(r => l >= r.Start && l < r.Start + Math.Max(1, r.Count))).Take(10))
                    suspects.Add($"{Relative(root, run.File)}:{line}: {LineText(run.File, line)}{TestInvestigation.CommitsOf(diff, run.File, 1)}{diff.LocalNote(run.File, line)}");
                if (suspects.Count >= 25) break;
            }
            failure["changedAndRan"] = suspects.Count > 0
                ? new JArray(suspects)
                : (JToken)"the test ran no line that the branch or the changes not committed yet changed: the cause is in code that did not change (or in its data)";
        }

        private static string Relative(string root, string file) =>
            root != null && file.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ? file.Substring(root.TrimEnd('\\').Length + 1) : file;

        private static string LineText(string file, int line)
        {
            try
            {
                var text = File.ReadLines(file).Skip(line - 1).FirstOrDefault()?.Trim() ?? "";
                return text.Length > 160 ? text.Substring(0, 160) + "…" : text;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { return ""; }
        }

        /// <summary>
        /// A Google Test's name for --gtest_filter from the name Test Explorer gives it: the namespace it adds goes
        /// ("Airbus::Mpm::UnitTests::Tools.CommandTests.generate_X" → "CommandTests.generate_X";
        /// "Ns::UnitTests.Formats/GenerateCmdTests.createResult/0" → "Formats/GenerateCmdTests.createResult/0").
        /// </summary>
        public static string GoogleTestName(string fullyQualifiedName)
        {
            var name = (fullyQualifiedName ?? "").Trim();
            var colons = name.LastIndexOf("::", StringComparison.Ordinal);
            if (colons < 0) return name;
            var parts = name.Substring(colons + 2).Split('.');
            return parts.Length > 2 ? parts[parts.Length - 2] + "." + parts[parts.Length - 1] : string.Join(".", parts);
        }
    }
}
