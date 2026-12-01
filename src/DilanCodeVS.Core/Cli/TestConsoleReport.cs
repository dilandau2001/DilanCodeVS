using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Summarises the console output of "dotnet test" with Microsoft.Testing.Platform, for projects without the
    /// TrxReport extension. Same shape as <see cref="TrxReport"/>: total, passed, failed, skipped and failures.
    /// </summary>
    public static class TestConsoleReport
    {
        private static readonly Regex Ansi = new Regex(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
        private static readonly Regex Failed = new Regex(@"^\s*failed\s+(.+?)\s+\((?:\d[\d.,]*\s*(?:ms|s|m|h)\s*)+\)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Lines that end the details of a failure: another result, the summary of a test assembly or of the run.
        private static readonly Regex Boundary = new Regex(@"^\s*(passed|failed|skipped)\s+\S|^Test run summary|^Exit code:|^\S.*\.dll \(|^\s*(total|failed|succeeded|skipped|duration):", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Count = new Regex(@"^\s*(total|failed|succeeded|skipped):\s*(\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <returns>The summary, or null when the output has no test summary (a build or argument failure).</returns>
        public static JObject Parse(string output, int maxFailures = 30)
        {
            var lines = Ansi.Replace(output ?? "", "").Replace("\r\n", "\n").Split('\n');
            int total = 0, failed = 0, passed = 0, skipped = 0;
            var summaries = 0;
            var failures = new List<JObject>();
            StringBuilder message = null;

            void Close()
            {
                if (message == null) return;
                failures[failures.Count - 1]["message"] = Cut(message.ToString().Trim(), 3000);
                message = null;
            }

            foreach (var line in lines)
            {
                var failure = Failed.Match(line);
                if (failure.Success)
                {
                    Close();
                    if (failures.Count < maxFailures)
                    {
                        failures.Add(new JObject { ["test"] = failure.Groups[1].Value.Trim() });
                        message = new StringBuilder();
                    }
                    continue;
                }

                var count = Count.Match(line);
                if (count.Success)
                {
                    Close();
                    var value = int.Parse(count.Groups[2].Value);
                    switch (count.Groups[1].Value.ToLowerInvariant())
                    {
                        case "total": total += value; summaries++; break;
                        case "failed": failed += value; break;
                        case "succeeded": passed += value; break;
                        case "skipped": skipped += value; break;
                    }
                    continue;
                }

                if (message == null) continue;
                // The details of a failure are the lines that follow it, without the "from <assembly>" line.
                if (Boundary.IsMatch(line))
                {
                    Close();
                    continue;
                }
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("from ")) continue;
                message.AppendLine(trimmed);
            }
            Close();

            if (summaries == 0) return null;
            return new JObject
            {
                ["total"] = total,
                ["passed"] = passed,
                ["failed"] = failed,
                ["skipped"] = skipped,
                ["failures"] = new JArray(failures.Cast<object>().ToArray()),
            };
        }

        private static string Cut(string text, int max) => text != null && text.Length > max ? text.Substring(0, max) + "…" : text;
    }
}
