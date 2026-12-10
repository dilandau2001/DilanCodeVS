using System;
using System.Collections.Generic;
using System.Linq;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>A test chosen in Test Explorer, with what Test Explorer knows of its last run.</summary>
    public sealed class PickedTest
    {
        public string Name { get; set; }
        public bool Failed { get; set; }
        /// <summary>The message of the last failure, if any.</summary>
        public string Message { get; set; }
        /// <summary>How long the last run took, 0 if unknown.</summary>
        public long DurationMs { get; set; }
    }

    /// <summary>A node selected in Test Explorer: a test, or a group (project, namespace, class) of tests.</summary>
    public sealed class SelectedTestNode
    {
        /// <summary>The full name of the test, or of the namespace or class of a group (empty for a project).</summary>
        public string Name { get; set; }
        public bool IsTest { get; set; }
        public string Project { get; set; }
        /// <summary>The test failed, or the group has failed tests.</summary>
        public bool Failed { get; set; }
        public long DurationMs { get; set; }
    }

    /// <summary>A test that Test Explorer knows, with its last result.</summary>
    public sealed class KnownTest
    {
        public string Name { get; set; }
        public string Project { get; set; }
        public bool Failed { get; set; }
        public string Message { get; set; }
    }

    /// <summary>The four actions of the Test Explorer context menu.</summary>
    public enum TestAction { Explain, Debug, Profile, Fix }

    /// <summary>
    /// The requests of the Test Explorer context menu (Explain Failure, Debug, Profile and Fix with Dilan) about the
    /// selected tests, or about the failing ones when nothing is selected. They name the tests and give their last result,
    /// so the agent runs only those: a solution can have thousands of tests, and running all of them is never needed.
    /// </summary>
    public static class TestRequests
    {
        public const int MaxNamed = 30;

        /// <summary>The caption of each action in Test Explorer.</summary>
        public static string Caption(TestAction action)
        {
            switch (action)
            {
                case TestAction.Explain: return "Explain Failure with Dilan";
                case TestAction.Debug: return "Debug with Dilan";
                case TestAction.Profile: return "Profile with Dilan";
                default: return "Fix with Dilan";
            }
        }

        /// <summary>
        /// Whether the action applies: Explain and Fix to failed tests (with nothing selected, to the failing tests of Test
        /// Explorer, which are looked up when it runs), Profile to a selection, and Debug to a selection without failed
        /// tests (to walk through a test that passes: for a failure, Explain already debugs when the evidence is not enough).
        /// </summary>
        public static bool Applies(TestAction action, bool anySelected, bool anySelectedFailed)
        {
            switch (action)
            {
                case TestAction.Explain:
                case TestAction.Fix: return anySelectedFailed || !anySelected;
                case TestAction.Debug: return anySelected && !anySelectedFailed;
                default: return anySelected;
            }
        }

        /// <summary>The tests the action is about: the failed ones for Explain and Fix, else all of them, failed first.</summary>
        public static List<PickedTest> Subject(TestAction action, IEnumerable<PickedTest> tests)
        {
            var list = tests.Where(t => !string.IsNullOrWhiteSpace(t.Name)).GroupBy(t => t.Name).Select(g => g.First()).ToList();
            return action == TestAction.Explain || action == TestAction.Fix
                ? list.Where(t => t.Failed).ToList()
                : list.OrderByDescending(t => t.Failed).ToList();
        }

        /// <summary>
        /// The tests of a selection: each selected test, and the tests of each selected group (by namespace or class
        /// name, or by project), with the last result Test Explorer has for them. With nothing selected, all the tests.
        /// </summary>
        public static List<PickedTest> Expand(IReadOnlyCollection<SelectedTestNode> nodes, IReadOnlyCollection<KnownTest> known)
        {
            var byName = known.Where(k => !string.IsNullOrEmpty(k.Name)).GroupBy(k => k.Name).ToDictionary(g => g.Key, g => g.First());
            if (nodes == null || nodes.Count == 0) return known.Select(k => Pick(k, 0)).ToList();
            var result = new List<PickedTest>();
            foreach (var node in nodes)
            {
                if (node.IsTest)
                {
                    byName.TryGetValue(node.Name ?? "", out var test);
                    result.Add(new PickedTest { Name = node.Name, Failed = node.Failed || test?.Failed == true, Message = test?.Message, DurationMs = node.DurationMs });
                    continue;
                }
                result.AddRange(known.Where(k => InGroup(node, k)).Select(k => Pick(k, 0)));
            }
            return result.GroupBy(t => t.Name).Select(g => g.First()).ToList();
        }

        private static PickedTest Pick(KnownTest test, long duration) =>
            new PickedTest { Name = test.Name, Failed = test.Failed, Message = test.Message, DurationMs = duration };

        private static bool InGroup(SelectedTestNode group, KnownTest test)
        {
            var name = test.Name ?? "";
            if (!string.IsNullOrEmpty(group.Name))
                return name.StartsWith(group.Name + ".", StringComparison.Ordinal) || name.StartsWith(group.Name + "::", StringComparison.Ordinal)
                       || name.StartsWith(group.Name + "/", StringComparison.Ordinal);
            return !string.IsNullOrEmpty(group.Project) && string.Equals(group.Project, test.Project, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The request, or null when there is no test to act on.</summary>
        public static string Prompt(TestAction action, IReadOnlyList<PickedTest> tests)
        {
            if (tests == null || tests.Count == 0) return null;
            var named = tests.Take(MaxNamed).ToList();
            var filter = string.Join("|", named.Select(t => t.Name));
            var names = string.Join(", ", named.Select(t => t.Name)) + (tests.Count > MaxNamed ? $" and {tests.Count - MaxNamed} more" : "");
            var about = (tests.Count == 1 ? "the test " : $"the {tests.Count} tests ") + names;
            // The single-test requests already say "the test {about}": they get the names and, for several, "the tests".
            string ForEach(DilanAction single) =>
                tests.Count == 1 ? single.Prompt(names)
                    : single.Prompt(names).Replace("the test " + names + " fails", about + " fail").Replace("the test " + names, about);
            var results = "Their last result in Test Explorer:\n" + string.Join("\n", named.Select(Describe));
            var onlyThese = $"Run only these tests (runTests with filter \"{filter}\"), never the whole suite: it can have thousands of tests.";

            switch (action)
            {
                case TestAction.Explain:
                    return ForEach(DilanAction.InvestigateTest) + "\n" + results + "\n" + onlyThese;
                case TestAction.Debug:
                    return $"Debug {about} with debugTest to find out what happens in it, as a developer at the debugger would. Do not change anything.\n" +
                           "Before each run, set breakpoints (setBreakpoint), or tracepoints (setBreakpoint with logMessage) to capture values without " +
                           "stopping, on the path the test runs: the code under test, not only the test. When it stops, look at the call stack, the " +
                           "arguments and the locals (debugState, evaluateExpression), step with debugControl, and follow the value that goes wrong to " +
                           "where it is computed. Debug one test at a time, the failed ones first.\n" + results + "\n" +
                           "Say what you saw (the values and where they go wrong) and the cause, and propose the fix without applying it.";
                case TestAction.Profile:
                    return $"Find where the time goes in {about}, without changing anything.\n" + results + "\n" +
                           "Read the test and the code it runs, and look for what is expensive: work repeated in loops, I/O, waits and timeouts, " +
                           "sleeps, slow setup or fixtures, allocations, quadratic searches. To measure, run the test with runTests (with filter) and use " +
                           "tracepoints (setBreakpoint with logMessage) that log the time ({DateTime.Now:HH:mm:ss.fff} in .NET, a clock call in C++) at the " +
                           "start and end of the suspect parts; debugTest runs it with them. " +
                           "Report the slowest parts with the evidence and propose concrete optimizations, without applying them. " + onlyThese;
                default:
                    return ForEach(DilanAction.FixTest) + "\n" + results + "\n" + onlyThese +
                           " When they pass, if you changed code that other tests use, run only the tests of those classes (runTests with filter)." +
                           (tests.Count(t => t.Failed) > 3 ? " " + DilanAction.ManyFailingTests : "");
            }
        }

        /// <summary>The runTests filter of the tests (their names, at most <see cref="MaxNamed"/>).</summary>
        public static string Filter(IReadOnlyList<PickedTest> tests) => string.Join("|", tests.Take(MaxNamed).Select(t => t.Name));

        private static string About(IReadOnlyList<PickedTest> tests)
        {
            var named = tests.Take(MaxNamed).ToList();
            var names = string.Join(", ", named.Select(t => t.Name)) + (tests.Count > MaxNamed ? $" and {tests.Count - MaxNamed} more" : "");
            return (tests.Count == 1 ? "the test " : $"the {tests.Count} tests ") + names;
        }

        private const string StartFromEvidence =
            "Dilan already ran it before asking you: the result is attached (<test_run>): the failure, checks (each failed check in one line: the value the code computed and the one the test expects), failsAt, the stack, ranThrough (the " +
            "lines of the solution it ran, as a profiler shows them) and changedAndRan / changedInBranch (the changes it went through: the first " +
            "suspects). Start from that evidence instead of running it again. Read the code at failsAt and at each changed line it ran (Read " +
            "gives the whole file), follow calls as a developer does with findReferences (Shift+F12) and findImplementations (Ctrl+F12), and use " +
            "branchChanges for the diff and the commits of a change.";

        private const string NoChanges =
            " Do not change any file: this is an investigation. End with the cause (the change or line, with the evidence), whether the code or " +
            "the test is wrong, and the fix you propose (file, line, what to change): the user applies it with Fix it.";

        /// <summary>
        /// The request when Dilan ran the tests first and attaches the result (<see cref="Evidence"/>): the agent starts from it,
        /// instead of spending steps on finding and running them. Null for Profile, which does not ask the agent.
        /// </summary>
        public static string PromptAfterRun(TestAction action, IReadOnlyList<PickedTest> tests)
        {
            if (tests == null || tests.Count == 0) return null;
            var about = About(tests);
            var again = $"To run them again, runTests with filter \"{Filter(tests)}\" (only these, never the whole suite).";
            switch (action)
            {
                case TestAction.Explain:
                    return $"Explain why {about} fails. " + StartFromEvidence +
                           " Debug it with debugTest (breakpoints, or tracepoints with logMessage) only if the evidence does not show the cause. " +
                           again + NoChanges;
                case TestAction.Debug:
                    return $"Debug {about} to see what happens in it and the values it goes through, as a developer at the debugger would. " + StartFromEvidence +
                           " Use it to choose where to stop: breakpoints (or tracepoints with logMessage) at failsAt (if it fails) and at the changed lines it ran, " +
                           "then debugTest, and look at the arguments, locals and results (debugState, evaluateExpression), stepping with debugControl " +
                           "to follow the value that goes wrong to where it is computed. " + again + NoChanges;
                case TestAction.Fix:
                    return $"Fix {about}. " + StartFromEvidence +
                           " Find the cause, then fix it where it is: when a change broke it, correct or undo the part of that change that broke it, " +
                           "keeping what the change was meant to do; do not touch code the change did not touch, nor the test, unless the test's " +
                           "expectation is outdated (then say so and why). Say which was wrong and why. Then run it again until it passes. " + again +
                           (tests.Count(t => t.Failed) > 3 ? " " + DilanAction.ManyFailingTests : "");
                default:
                    return null;
            }
        }

        /// <summary>The result of the run that Dilan made before asking, attached to the request.</summary>
        public static string Evidence(string runResult) =>
            "<test_run>\nThe result of runTests, run by Dilan just before this request:\n" + (runResult ?? "").Trim() + "\n</test_run>";

        /// <summary>"Fix it" after an investigation in the same conversation: apply the fix proposed.</summary>
        public static string FixAfterInvestigation(IReadOnlyList<PickedTest> tests) =>
            $"Go ahead: apply the fix you proposed for {About(tests)}. Then run it again with runTests (filter \"{Filter(tests)}\") until it passes; " +
            "if your fix does not make it pass, investigate further and say what you found.";

        private static string Describe(PickedTest test)
        {
            var text = "- " + test.Name + ": " + (test.Failed ? "failed" : "passed or not run");
            if (test.DurationMs > 0) text += $" in {test.DurationMs} ms";
            var message = (test.Message ?? "").Trim().Replace("\r\n", "\n");
            if (message.Length > 0) text += ": " + (message.Length > 300 ? message.Substring(0, 300) + "…" : message).Replace("\n", " ");
            return text;
        }
    }
}
