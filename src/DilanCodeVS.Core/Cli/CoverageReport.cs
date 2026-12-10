using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>Summarises one or more coverage reports in Cobertura format.</summary>
    public static class CoverageReport
    {
        /// <param name="filter">Part of the file path; with it the uncovered lines are returned.</param>
        public static JObject Summarize(IEnumerable<string> xmlReports, string filter = null, int maxFiles = 40)
        {
            var files = Lines(xmlReports);
            var selected = files
                .Where(f => filter == null || f.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .Where(f => f.Value.Count > 0)
                .Select(f => (file: f.Key, total: f.Value.Count, covered: f.Value.Count(l => l.Value), lines: f.Value))
                .OrderByDescending(f => f.total - f.covered)
                .ToList();
            var total = selected.Sum(f => f.total);
            var covered = selected.Sum(f => f.covered);

            return new JObject
            {
                ["lines"] = total,
                ["covered"] = covered,
                ["percent"] = total == 0 ? 0 : Math.Round(covered * 100.0 / total, 1),
                ["files"] = new JArray(selected.Take(maxFiles).Select(f =>
                {
                    var item = new JObject
                    {
                        ["file"] = f.file,
                        ["percent"] = Math.Round(f.covered * 100.0 / f.total, 1),
                        ["uncoveredLines"] = f.total - f.covered,
                    };
                    if (filter != null) item["uncovered"] = Ranges(f.lines.Where(l => !l.Value).Select(l => l.Key));
                    return item;
                })),
            };
        }

        /// <summary>Each file of the reports with its coverable lines: line number → whether any test ran it.</summary>
        public static Dictionary<string, Dictionary<int, bool>> Lines(IEnumerable<string> xmlReports)
        {
            // A line counts as covered if any run went through it.
            var files = new Dictionary<string, Dictionary<int, bool>>(StringComparer.OrdinalIgnoreCase);
            foreach (var xml in xmlReports)
                foreach (var type in XDocument.Parse(xml).Descendants("class"))
                {
                    var file = (string)type.Attribute("filename");
                    if (file == null) continue;
                    if (!files.TryGetValue(file, out var lines)) files[file] = lines = new Dictionary<int, bool>();
                    foreach (var line in type.Descendants("line"))
                    {
                        var number = (int)line.Attribute("number");
                        lines[number] = lines.TryGetValue(number, out var hit) && hit || (long)line.Attribute("hits") > 0;
                    }
                }
            return files;
        }

        /// <summary>1, 2, 3, 7 → "1-3, 7".</summary>
        public static string Ranges(IEnumerable<int> numbers)
        {
            var parts = new List<string>();
            int? first = null, last = null;
            void Close()
            {
                if (first != null) parts.Add(first == last ? first.ToString() : first + "-" + last);
            }
            foreach (var number in numbers.OrderBy(n => n))
            {
                if (last == null || number != last + 1)
                {
                    Close();
                    first = number;
                }
                last = number;
            }
            Close();
            return string.Join(", ", parts);
        }
    }
}
