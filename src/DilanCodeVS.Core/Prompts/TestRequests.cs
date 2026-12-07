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
        /// Explorer, which are looked up when it runs), Debug and Profile to a selection.
        /// </summary>
        public static bool Applies(TestAction action, bool anySelected, bool anySelectedFailed) =>
            action == TestAction.Explain || action == TestAction.Fix ? anySelectedFailed || !anySelected : anySelected;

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
