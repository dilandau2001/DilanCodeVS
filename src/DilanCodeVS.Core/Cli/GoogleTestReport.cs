using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Google Test without Test Explorer: the --gtest_filter for some test names and the summary of the XML report
    /// of a test executable (--gtest_output=xml), in the shape of the other test reports.
    /// </summary>
    public static class GoogleTestReport
    {
        /// <summary>"Suite.Test|Other" as a --gtest_filter value ("*Suite.Test*:*Other*"); null runs every test.</summary>
        public static string Filter(IReadOnlyCollection<string> names) =>
            names == null || names.Count == 0 ? null : string.Join(":", names.Select(n => n.Contains("*") ? n : "*" + Name(n) + "*"));

        /// <summary>
        /// A test name as Google Test filters it: "Suite::Name" → "Suite.Name", and the class it generates, as the call stack shows it
        /// ("Suite_Name_Test::TestBody"), with ? for its underscores, since a suite or a test may have some of its own.
        /// </summary>
        private static string Name(string name)
        {
            var generated = Regex.Match(name.Trim(), @"^(?:.*::)?(\w+?)_Test(?:::TestBody(?:\(\))?)?$");
            if (generated.Success && generated.Groups[1].Value.Contains("_")) return generated.Groups[1].Value.Replace('_', '?');
            return name.Replace("::", ".");
        }

        /// <summary>Whether a test executable's output says it ran no test (the filter matched none).</summary>
        public static bool RanNothing(string output) =>
            output != null && Regex.IsMatch(output, @"Running 0 tests? from|0 tests? from 0 test (suites|cases) ran");

        // "C:\src\calc_test.cpp:12" or "C:\src\calc_test.cpp(12)" at the start of a failure message.
        private static readonly Regex Place = new Regex(@"(?<file>(?:[A-Za-z]:[\\/]|\\\\|/)[^\r\n:*?""<>|]+?\.\w{1,5})(?::(?<line>\d+)|\((?<line>\d+)\))", RegexOptions.Compiled);

        public static JObject Parse(string xml, int maxFailures = 30)
        {
            var document = XDocument.Parse(xml);
            var cases = document.Descendants("testcase").ToList();
            bool Failed(XElement c) => c.Elements("failure").Any() || c.Elements("error").Any();
            bool Skipped(XElement c) => (string)c.Attribute("result") == "skipped" || (string)c.Attribute("status") == "notrun" || c.Elements("skipped").Any();
            var failures = cases.Where(Failed).Take(maxFailures).Select(c =>
            {
                var name = (string)c.Attribute("classname") + "." + (string)c.Attribute("name");
                var messages = c.Elements("failure").Concat(c.Elements("error"))
                    .Select(f => ((string)f.Attribute("message") ?? f.Value ?? "").Trim()).Where(m => m.Length > 0).ToList();
                var message = string.Join("\n\n", messages);
                // Where it failed, written as a stack frame so failsAt and changedInBranch find it.
                var frames = messages.Select(m => Place.Match(m)).Where(m => m.Success)
                    .Select(m => $"   at {name}() in {m.Groups["file"].Value.Replace('/', '\\')}:line {m.Groups["line"].Value}").Distinct();
                return new JObject
                {
                    ["test"] = name,
                    ["message"] = Cut(message, 2000),
                    ["stackTrace"] = string.Join("\n", frames),
                };
            });
            return new JObject
            {
                ["total"] = cases.Count,
                ["passed"] = cases.Count(c => !Failed(c) && !Skipped(c)),
                ["failed"] = cases.Count(Failed),
                ["skipped"] = cases.Count(c => !Failed(c) && Skipped(c)),
                ["failures"] = new JArray(failures),
            };
        }

        /// <summary>Several reports (one per test executable) as one.</summary>
        public static JObject Merge(IEnumerable<JObject> reports)
        {
            var all = reports.Where(r => r != null).ToList();
            return new JObject
            {
                ["total"] = all.Sum(r => (int?)r["total"] ?? 0),
                ["passed"] = all.Sum(r => (int?)r["passed"] ?? 0),
                ["failed"] = all.Sum(r => (int?)r["failed"] ?? 0),
                ["skipped"] = all.Sum(r => (int?)r["skipped"] ?? 0),
                ["failures"] = new JArray(all.SelectMany(r => r["failures"] as JArray ?? new JArray())),
            };
        }

        private static string Cut(string text, int max) => text != null && text.Length > max ? text.Substring(0, max) + "…" : text;
    }
}
