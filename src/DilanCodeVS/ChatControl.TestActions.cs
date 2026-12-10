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
            if (action == Core.Prompts.TestAction.Fix) Post("fixTests", new { filter, followUp = TestRequests.FixAfterInvestigation(tests) });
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
