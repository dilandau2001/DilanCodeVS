using System;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Ide;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS
{
    /// <summary>
    /// waitFor: the agent waits for what Visual Studio is doing (a build, a test run, the program being debugged) to really end,
    /// then sees its result, instead of guessing or saying it ended from an old <c>ide_state</c>.
    /// </summary>
    internal sealed partial class AgentTools
    {
        private TestExplorerBridge.TestActivity _tests;
        /// <summary>Test runs of the agent (runTests) going on.</summary>
        private int _agentTestRuns;

        private IdeTool[] WaitTools() => new[]
        {
            new IdeTool("waitFor", IdeWait.Description, true,
                (a, ct) => WaitForAsync((string)a["until"] ?? "idle", (int?)a["timeoutSeconds"], (int?)a["graceSeconds"], (int?)a["seconds"], ct),
                "until:string:build, tests, debugger, idle or time!", "timeoutSeconds:integer:At most this long (default 900, up to 3600)",
                "graceSeconds:integer:How long to wait for it to start if it is not going on yet (default 30)", "seconds:integer:For until=time"),
        };

        private async System.Threading.Tasks.Task<JToken> WaitForAsync(string until, int? timeoutSeconds, int? graceSeconds, int? seconds, CancellationToken ct)
        {
            until = until.Trim().ToLowerInvariant();
            if (until == "time")
            {
                var wait = IdeWait.Limit(seconds ?? 30);
                await System.Threading.Tasks.Task.Delay(wait, ct);
                return new JObject { ["waited"] = $"{(int)wait.TotalSeconds} s", ["now"] = await ActivityTextAsync() };
            }
            if (!IdeWait.Targets.Contains(until)) throw new ArgumentException("until must be one of: " + string.Join(", ", IdeWait.Targets));
            var outcome = await IdeWait.UntilAsync(until, ActivityAsync, IdeWait.Limit(timeoutSeconds),
                TimeSpan.FromSeconds(Math.Max(0, Math.Min(graceSeconds ?? 30, 600))), TimeSpan.FromSeconds(1), ct);

            var result = new JObject
            {
                ["until"] = until,
                ["waited"] = $"{(int)outcome.Elapsed.TotalSeconds} s",
                ["happened"] = outcome.TimedOut ? $"Still going on after {(int)outcome.Elapsed.TotalSeconds} s: the wait ended (timeoutSeconds). Call waitFor again to keep waiting."
                    : outcome.Finished ? "It was going on and has ended."
                    : $"Nothing to wait for: it was not going on and did not start within {(int)outcome.Elapsed.TotalSeconds} s.",
                ["now"] = await ActivityTextAsync(),
            };
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            // The result of what ended, as the user would look at it.
            if (until == "build" || until == "idle")
            {
                var build = _dte.Solution.IsOpen ? _dte.Solution.SolutionBuild : null;
                if (build != null && build.BuildState == vsBuildState.vsBuildStateDone)
                {
                    var built = BuildResult(null);
                    if (_buildDone is DateTime ended) built["endedAt"] = ended.ToLocalTime().ToString("HH:mm:ss");
                    result["build"] = built;
                }
            }
            if ((until == "tests" || until == "idle") && _tests?.LastEnded is DateTime testsEnded)
            {
                result["testsEndedAt"] = testsEnded.ToString("HH:mm:ss");
                result["tests"] = "Read the results with runTests (it runs them again) or listTests; a run of the user's is in Test Explorer.";
                if (LastTestRun is var last && last != null && last.Value.Time >= testsEnded.AddMinutes(-1)) result["lastRunByDilan"] = last.Value.Report;
            }
            if (until == "debugger" || until == "idle") result["debugger"] = DebugState();
            return result;
        }

        private async System.Threading.Tasks.Task<IdeActivity> ActivityAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            return new IdeActivity
            {
                Building = _dte.Solution.IsOpen && _dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateInProgress,
                TestsRunning = _tests?.Running == true || _agentTestRuns > 0,
                DebuggerRunning = _dte.Debugger.CurrentMode == dbgDebugMode.dbgRunMode,
            };
        }

        private async System.Threading.Tasks.Task<string> ActivityTextAsync() => (await ActivityAsync()).ToString();
    }
}
