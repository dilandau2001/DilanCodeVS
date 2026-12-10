using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Prompts;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>
    /// Explain, Debug and Fix of Test Explorer. Dilan runs the tests first and gives the agent the result (failure, the lines
    /// the test ran, the changes on its path), so it starts from the evidence instead of spending steps on finding it. Explain
    /// and Debug only investigate (no edits) and end with "Fix it", which applies the proposal in the same conversation;
    /// Fix with Dilan goes to that conversation too when there is one.
    /// </summary>
    internal sealed partial class ChatControl
    {
        private readonly Dictionary<string, List<PickedTest>> _testRequests = new Dictionary<string, List<PickedTest>>();

        internal void TestAction(TestAction action, List<PickedTest> tests)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var filter = TestRequests.Filter(tests);
            _testRequests[filter] = tests;
            // The page knows which conversation investigated these tests: it continues there, or asks for a new run.
            // Many failing: grouped by cause, each group in a conversation of its own (one context cannot hold them all).
            if (action == Core.Prompts.TestAction.Fix && tests.Count(t => t.Failed) > Core.Prompts.FailingTestGroups.OneConversation)
                _package.Run(() => FixFailingTestsAsync(1, 0, null, filter));
            else if (action == Core.Prompts.TestAction.Fix) Post("fixTests", new { filter, followUp = TestRequests.FixAfterInvestigation(tests) });
            else _package.Run(() => PrepareAndAskAsync(action, filter));
        }

        private async Task PrepareAndAskAsync(TestAction action, string filter)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!_testRequests.TryGetValue(filter, out var tests)) return;
            var names = tests.Count == 1 ? tests[0].Name : $"the {tests.Count} tests";
            Post("preparing", new { text = $"⏳ Running {names} first, to give Dilan the result, the lines it ran and the changes on its path…" });
            string run;
            try
            {
                using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
                {
                    var result = await _package.Server.CallAsync("runTests", new JObject { ["filter"] = filter }, limit.Token);
                    run = string.Join("\n", (result["content"] as JArray ?? new JArray()).Select(c => (string)c["text"]));
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                run = "Dilan could not run them: " + ex.Message;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var investigation = action != Core.Prompts.TestAction.Fix;
            Post("prompt", new
            {
                text = TestRequests.PromptAfterRun(action, tests),
                extra = TestRequests.Evidence(run),
                filter,
                readOnly = investigation,
                followUp = investigation ? TestRequests.FixAfterInvestigation(tests) : null,
            });
        }

        /// <summary>
        /// Review the branch before the pull request: Dilan gathers the change against the base branch and measures which changed
        /// lines no test runs (no model), then the agent reviews it without editing and ends with Fix it.
        /// </summary>
        // Write Unit Tests: what each request covered before, measured again when its turn ends.
        private readonly Dictionary<string, (List<UncoveredCode.Scope> Scopes, List<UncoveredCode.Measure> Before)> _coverageChecks =
            new Dictionary<string, (List<UncoveredCode.Scope>, List<UncoveredCode.Measure>)>();

        /// <summary>
        /// Write Unit Tests: Dilan runs the tests with coverage first (no model) and gives the agent the lines of that code no test
        /// runs; when the turn ends it measures again and shows what the new tests cover. Without coverage (C++, the testing
        /// platform, no tests) it asks as before, saying why.
        /// </summary>
        internal void WriteTests(List<UncoveredCode.Scope> scopes, string about)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post("preparing", new { text = "⏳ Running the tests with coverage first, to see which lines no test runs…" });
                Dictionary<string, Dictionary<int, bool>> coverage = null;
                string note;
                bool? passed = null;
                try
                {
                    var tools = AgentTools.Instance ?? throw new InvalidOperationException("The Visual Studio tools are not ready yet.");
                    using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                        (coverage, note, passed) = await tools.MeasureCoverageAsync(limit.Token);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { note = "Not measured: " + ex.Message; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (coverage == null)
                {
                    Post("prompt", new { text = DilanAction.WriteTests.Prompt(about), extra = "<coverage>\n" + note + " Write the tests from the code.\n</coverage>" });
                    return;
                }
                var all = scopes.Select(s => (Scope: s, Measure: UncoveredCode.Of(s, coverage, ReadLines(s.File)))).ToList();
                var worth = UncoveredCode.Worth(all);
                if (worth.Count == 0)
                {
                    Post("info", new { text = "✅ The tests already run every line of " + about + ". Nothing to add (ask in the chat for more cases if you want them)." });
                    return;
                }
                // A file whose project no test reaches has no lines in the report: listed, but only when nothing measured needs tests.
                if (worth.Any(w => w.Measure.Known)) worth = worth.Where(w => w.Measure.Known).ToList();
                var measured = worth.Select(w => (w.Scope, w.Measure, Source: ReadLines(w.Scope.File))).ToList();
                if (all.Count > measured.Count)
                    note = (note == null ? "" : note + " ") + $"Of the {all.Count} files, these {measured.Count} have the most lines no test runs: start with them.";
                var id = Guid.NewGuid().ToString("N");
                _coverageChecks[id] = (measured.Select(m => m.Scope).ToList(), measured.Select(m => m.Measure).ToList());
                Post("prompt", new { text = UncoveredCode.Prompt(about), extra = UncoveredCode.Evidence(measured, note, passed), coverageCheck = id });
            });
        }

        private static string[] ReadLines(string path)
        {
            try { return System.IO.File.ReadAllLines(path); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { return null; }
        }

        /// <summary>The turn of a Write Unit Tests request ended: the coverage of the same code, before and after.</summary>
        private async Task CoverageCheckAsync(string tab, string id)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (id == null || !_coverageChecks.TryGetValue(id, out var check)) return;
            _coverageChecks.Remove(id);
            PostTo(tab, "info", new { text = "⏳ Measuring the coverage again, to see what the new tests cover…" });
            string text;
            try
            {
                var tools = AgentTools.Instance ?? throw new InvalidOperationException("The Visual Studio tools are not ready.");
                using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                {
                    var (coverage, note, passed) = await tools.MeasureCoverageAsync(limit.Token);
                    text = coverage == null ? note
                        : UncoveredCode.Summary(check.Scopes.Select((s, i) => (s, check.Before[i], UncoveredCode.Of(s, coverage, ReadLines(s.File)))).ToList(), passed);
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { text = "Not measured: " + ex.Message; }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            PostTo(tab, "info", new { text = "🧪 Checked by Dilan (coverage, not the model): " + text });
        }

        internal void ReviewBranch()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post("preparing", new { text = "⏳ Gathering the changes of the branch and running the tests with coverage, to see which changes no test runs…" });
                string extra;
                try
                {
                    var tools = AgentTools.Instance ?? throw new InvalidOperationException("The Visual Studio tools are not ready yet.");
                    using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                    {
                        var (diff, coverage, note, passed) = await tools.BranchReviewEvidenceAsync(limit.Token);
                        extra = BranchReview.Evidence(diff, BranchReview.UntestedChanges(diff, coverage), note, passed);
                    }
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    extra = "<branch_review>\nDilan could not gather it (" + ex.Message + "): use branchChanges.\n</branch_review>";
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post("prompt", new { text = BranchReview.Prompt, extra, readOnly = true, followUp = BranchReview.FixAfterReview, requireTool = "reportFindings" });
            });
        }

        /// <summary>
        /// Profile with Dilan: the tests run under Visual Studio's CPU profiler and the page shows the call tree; no model is
        /// asked. "Explain with Dilan" on the result sends its summary to the agent.
        /// </summary>
        internal void ProfileTests(List<PickedTest> tests)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var names = tests.Take(TestRequests.MaxNamed).Select(t => t.Name).ToList();
            _package.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var label = names.Count == 1 ? names[0] : $"{names.Count} tests";
                Post("preparing", new { text = $"⏱ Profiling {label} (CPU, with Visual Studio's profiler)…" });
                JObject result;
                try
                {
                    var tools = AgentTools.Instance ?? throw new InvalidOperationException("The Visual Studio tools are not ready yet.");
                    result = await tools.ProfileTestsAsync(names, text => _package.Run(async () =>
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        Post("profileProgress", new { text });
                    }), CancellationToken.None);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    result = new JObject { ["error"] = "Could not profile: " + ex.Message };
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                result["label"] = label;
                // For diagnosing: with DILAN_DUMP set to a folder, the profile as the page gets it.
                var dump = Environment.GetEnvironmentVariable("DILAN_DUMP");
                if (!string.IsNullOrEmpty(dump) && System.IO.Directory.Exists(dump))
                    try { System.IO.File.WriteAllText(System.IO.Path.Combine(dump, $"{DateTime.Now:HHmmss}.profile.json"), result.ToString()); }
                    catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { }
                result["explain"] = "Explain this CPU profile of " + label + ": where the time goes and why, from the code of the hot functions " +
                                    "(Read them, findReferences / callHierarchy to see how often they are called), and propose concrete " +
                                    "optimizations, without applying them.";
                Post("profile", result);
            });
        }

        /// <summary>Opens a profile in Visual Studio's own profiler report (call tree, flame graph, source).</summary>
        private void OpenProfile(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
            var dte = (EnvDTE.DTE)Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(EnvDTE.DTE));
            dte?.ItemOperations.OpenFile(path);
        }

        /// <summary>The page found no conversation that investigated the tests: a new request, with a run first.</summary>
        private void PrepareTests(JObject message)
        {
            if (Enum.TryParse((string)message["action"], out TestAction action))
                _package.Run(() => PrepareAndAskAsync(action, (string)message["filter"] ?? ""));
        }
    }
}
