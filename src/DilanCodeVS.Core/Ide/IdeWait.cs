using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DilanCodeVS.Core.Ide
{
    /// <summary>What Visual Studio is doing at a moment: the agent waits on it instead of guessing.</summary>
    public sealed class IdeActivity
    {
        public bool Building { get; set; }
        public bool TestsRunning { get; set; }
        /// <summary>A program runs under the debugger (not paused at a breakpoint).</summary>
        public bool DebuggerRunning { get; set; }

        public override string ToString() =>
            string.Join(", ", new[] { Building ? "building" : null, TestsRunning ? "running tests" : null, DebuggerRunning ? "debugging (running)" : null }
                .Where(s => s != null).DefaultIfEmpty("idle"));
    }

    /// <summary>How a wait ended.</summary>
    public sealed class WaitOutcome
    {
        /// <summary>What it waited for was going on (when called, or it started within the grace time).</summary>
        public bool WasRunning { get; set; }
        /// <summary>It was going on and ended.</summary>
        public bool Finished { get; set; }
        public bool TimedOut { get; set; }
        public TimeSpan Elapsed { get; set; }
    }

    /// <summary>
    /// waitFor: until the build, the test run or the program being debugged ends (or everything does, or a time passes). The user
    /// says "it is building, run the tests when it finishes": the agent waits for the real end, sees the result and goes on.
    /// </summary>
    public static class IdeWait
    {
        public static readonly string[] Targets = { "build", "tests", "debugger", "idle", "time" };

        /// <summary>Whether what <paramref name="until"/> names is going on.</summary>
        public static bool Busy(string until, IdeActivity activity)
        {
            switch (until)
            {
                case "build": return activity.Building;
                case "tests": return activity.TestsRunning;
                case "debugger": return activity.DebuggerRunning;
                case "idle": return activity.Building || activity.TestsRunning || activity.DebuggerRunning;
                default: throw new ArgumentException("until must be one of: " + string.Join(", ", Targets));
            }
        }

        /// <summary>
        /// Waits until it is not going on any more. If it is not going on when called, it waits up to <paramref name="grace"/> for it
        /// to start (the user said "it is building" a moment before the build began), then gives up: nothing to wait for.
        /// </summary>
        public static async Task<WaitOutcome> UntilAsync(string until, Func<Task<IdeActivity>> probe, TimeSpan timeout, TimeSpan grace,
            TimeSpan poll, CancellationToken ct)
        {
            Busy(until, new IdeActivity());
            var started = DateTime.UtcNow;
            var outcome = new WaitOutcome();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var activity = await probe().ConfigureAwait(false);
                var busy = Busy(until, activity);
                outcome.Elapsed = DateTime.UtcNow - started;
                if (busy) outcome.WasRunning = true;
                else if (outcome.WasRunning) { outcome.Finished = true; return outcome; }
                // Test Explorer builds before it runs the tests: a build is the start of the run that is coming.
                else if (outcome.Elapsed >= grace && !(until == "tests" && activity.Building)) return outcome;
                if (outcome.Elapsed >= timeout) { outcome.TimedOut = true; return outcome; }
                await Task.Delay(poll, ct).ConfigureAwait(false);
            }
        }

        /// <summary>The seconds to wait at most: the asked ones within 1 s and 1 h, 15 minutes by default.</summary>
        public static TimeSpan Limit(int? seconds) => TimeSpan.FromSeconds(Math.Max(1, Math.Min(seconds ?? 900, 3600)));

        public const string Description =
            "Wait until Visual Studio finishes something, then see the result: until \"build\" (the build that is running, started by the user " +
            "or not), \"tests\" (a Test Explorer run), \"debugger\" (the program being debugged ends or stops at a breakpoint), \"idle\" (all of " +
            "them) or \"time\" (wait seconds). If it is not going on yet, it waits up to graceSeconds (default 30) for it to start. Returns what " +
            "happened, how long it took and the result (build errors, tests passed/failed, debugger state). Use it when the user asks for " +
            "something after the IDE finishes (\"when it finishes building, run the tests\") or to wait for something you started; never say " +
            "something has finished without having seen it (this result or getIdeState).";
    }
}
