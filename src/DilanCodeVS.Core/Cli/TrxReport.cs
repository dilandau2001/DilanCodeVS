using System;
using System.Linq;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>Summarises a .trx report of "dotnet test" or vstest.console.</summary>
    public static class TrxReport
    {
        public static JObject Parse(string xml, int maxFailures = 30)
        {
            var document = XDocument.Parse(xml);
            var ns = document.Root.Name.Namespace;
            var results = document.Descendants(ns + "UnitTestResult").ToList();
            Func<XElement, string> outcome = r => (string)r.Attribute("outcome") ?? "";

            var failures = results.Where(r => outcome(r) == "Failed").Take(maxFailures).Select(r =>
            {
                var error = r.Descendants(ns + "ErrorInfo").FirstOrDefault();
                return new JObject
                {
                    ["test"] = (string)r.Attribute("testName"),
                    ["message"] = Cut((string)error?.Element(ns + "Message"), 2000),
                    ["stackTrace"] = Cut((string)error?.Element(ns + "StackTrace"), 3000),
                };
            });

            return new JObject
            {
                ["total"] = results.Count,
                ["passed"] = results.Count(r => outcome(r) == "Passed"),
                ["failed"] = results.Count(r => outcome(r) == "Failed"),
                ["skipped"] = results.Count(r => outcome(r) == "NotExecuted"),
                ["failures"] = new JArray(failures),
            };
        }

        private static string Cut(string text, int max) => text != null && text.Length > max ? text.Substring(0, max) + "…" : text;
    }
}
