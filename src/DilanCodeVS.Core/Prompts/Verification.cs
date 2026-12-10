using System.Linq;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// What Dilan checks itself after a task, without the model: the build and the tests. The night shift report shows this next
    /// to the agent's answer, because a model can say "the tests pass" when its last run failed.
    /// </summary>
    public static class Verification
    {
        /// <summary>ok: it builds and no test fails. text: one line for the report.</summary>
        public static (bool Ok, string Text) Summarize(JObject build, JObject tests)
        {
            if (build == null) return (false, "Not verified: the build could not be started.");
            if (build["error"] != null) return (false, "Not verified: " + (string)build["error"]);
            if ((bool?)build["succeeded"] != true)
            {
                var errors = (build["errors"] as JArray)?.Count ?? 0;
                var first = (build["errors"] as JArray)?.FirstOrDefault();
                var what = first == null ? "" : ": " + (first.Type == JTokenType.Object ? (string)first["message"] ?? first.ToString() : (string)first);
                return (false, $"Build failed ({errors} error{(errors == 1 ? "" : "s")}){what}");
            }
            if (tests == null) return (true, "Builds. Tests not run.");
            if (tests["error"] != null) return (true, "Builds. Tests could not run: " + (string)tests["error"]);
            int total = (int?)tests["total"] ?? 0, failed = (int?)tests["failed"] ?? 0, passed = (int?)tests["passed"] ?? 0;
            if (total == 0) return (true, "Builds. No tests found.");
            var notRun = total - passed - failed;
            var rest = notRun > 0 ? $" ({notRun} not run)" : "";
            if (failed == 0) return (true, notRun > 0 ? $"Builds. Tests: {passed} pass, none fail{rest}." : $"Builds. Tests: {passed} of {total} pass.");
            var names = (tests["failures"] as JArray)?.Select(f => (string)f["test"]).Where(n => n != null).Take(5).ToList();
            return (false, $"Builds. Tests: {failed} of {total} FAIL{rest}" + (names?.Count > 0 ? ": " + string.Join(", ", names) : "."));
        }
    }
}
