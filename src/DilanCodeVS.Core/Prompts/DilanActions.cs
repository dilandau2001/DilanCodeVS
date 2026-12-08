namespace DilanCodeVS.Core.Prompts
{
    /// <summary>
    /// The name and the request of every Dilan action, in one place: the editor context menu, the light bulb, Solution
    /// Explorer, the Error List, Test Explorer and Git Changes call the same action the same way and ask the same thing.
    /// </summary>
    public sealed class DilanAction
    {
        private readonly string _template;

        private DilanAction(string name, string template)
        {
            Name = name;
            _template = template;
        }

        /// <summary>The name in menus (without the "Dilan: " of the editor context menu).</summary>
        public string Name { get; }

        /// <summary>The request about something ("the method Pay (lines 10-20 of C:\...\Checkout.cs)"); actions about nothing ignore it.</summary>
        public string Prompt(string about = null) => _template.Replace("{about}", about ?? "the selected code");

        // ---------- code (a selection, a member or type, files) ----------

        public static readonly DilanAction Explain = new DilanAction("Explain",
            "Explain {about}: what it does, how and why. Do not change anything.");

        public static readonly DilanAction FindBugs = new DilanAction("Find Bugs",
            "Review {about} for bugs and risks. Do not change anything.");

        public static readonly DilanAction FindAndFixBugs = new DilanAction("Find and Fix Bugs",
            "Review {about}, fix the bugs you find (say what each one was) and build to check.");

        public static readonly DilanAction WriteTests = new DilanAction("Write Unit Tests",
            "Write unit tests for {about}, following the conventions of the solution, and run them with runTests.");

        public static readonly DilanAction Document = new DilanAction("Add Documentation",
            "Add documentation comments to {about}, following the style of the file.");

        public static readonly DilanAction Simplify = new DilanAction("Simplify",
            "Simplify {about} without changing its behaviour, and build to check.");

        public static readonly DilanAction BetterNames = new DilanAction("Suggest Better Names",
            "Suggest better names for the identifiers in {about}. Do not change anything yet.");

        public static readonly DilanAction AdaptPasted = new DilanAction("Adapt Pasted Code",
            "I pasted {about}. Adapt it to the conventions, types and names of this project, and build.");

        // ---------- one test (light bulb on a test method or class) ----------

        public static readonly DilanAction InvestigateTest = new DilanAction("Investigate Why This Test Fails",
            "Investigate why the test {about} fails, as a developer debugging it would. Do not change anything.\n" +
            "1. Run it with runTests: where it fails (failsAt), what it expects and what it gets, and its output.\n" +
            "2. Find out what changed: whether the code it runs or the test itself was changed by the local changes not committed yet (staged, not staged or new files: git diff HEAD and git status; git diff alone leaves out the staged ones) or by the commits of the current branch (changedInBranch, " +
            "otherChangesInBranch: when an assertion fails, the code under test is not in the stack trace; branchChanges with the commits and the " +
            "diff of those files) and, if not, the recent history of the lines involved (git log -L or git blame), " +
            "to find the change that altered the behaviour.\n" +
            "3. If the cause is still not clear, debug it with debugTest: set breakpoints, or tracepoints (setBreakpoint with logMessage) to " +
            "capture values without stopping, on the path the test runs, and look at the arguments, locals and results that lead to the failure.\n" +
            "4. Weigh the evidence: a test that passed before the branch and whose expectation the branch did not change is evidence that the code " +
            "is wrong. Compare what each commit says it intended (\"refactor\", \"no functional change\", \"same results\") with what it does, and the " +
            "documentation of the method with the result; a comment written with the change only says what its author believed.\n" +
            "Conclude whether the test is wrong (an outdated or incorrect expectation) or a change in the code broke it: name the change " +
            "(commit or uncommitted diff) and the evidence, and propose the fix in the code or in the test, without applying it.");

        public static readonly DilanAction FixTest = new DilanAction("Run and Fix This Test",
            "Run the test {about}. If it fails, investigate why: where it fails (failsAt), whether the code that fails was " +
            "changed by the current branch or by the changes not committed yet, staged or not (changedInBranch, branchChanges, git diff HEAD), and debug it with breakpoints or tracepoints if the cause is " +
            "not clear. Then fix the cause (the code or the test, whichever is wrong, and say which and why) and run it again until it passes. " +
            "When a change broke it (the user says so, or a change in the failing path explains the failure), fix it where that change is: correct or undo the part of the change that broke it, keeping what the change was meant to do. Do not touch code the change did not touch, nor the test, unless the change is right and the old expectation is outdated: then say so and why before changing it.");

        // ---------- all the tests ----------

        // A solution can have thousands of tests: the failing ones are found from their last result, never by running them all.
        private const string FindFailing =
            "Find the failing tests without running the whole suite (it can have thousands of tests): listTests with onlyFailed gives the tests " +
            "whose last run in Test Explorer failed, and the IDE state the last test run. Run only the failing ones (runTests with a filter of their names). ";

        public static readonly DilanAction ExplainFailures = new DilanAction("Explain Failures",
            FindFailing + "Explain why each one fails. Do not change anything.");

        /// <summary>
        /// Many failing tests in one conversation fill the context with test output until the model stops: they are
        /// fixed a group at a time, each group by a subagent that starts with a fresh context.
        /// </summary>
        public const string ManyFailingTests =
            "With more than three failing tests, do not fix them all in one long conversation (the output of the tests fills the context): " +
            "group them by likely cause (the same class, the same message, the same code under test), keep the groups in a to-do list " +
            "(TodoWrite), and give each group to a subagent with the Task tool. Its prompt names the tests, their failure messages and what to " +
            "do (find the cause, fix it, run only those tests again with a filter) and asks it to report what it changed and the result. Then " +
            "mark the group done and go on with the next one. At the end run all of them once more with one filter and say what was fixed and " +
            "what was not.";

        public static readonly DilanAction FixFailingTests = new DilanAction("Fix Failing Tests",
            FindFailing + "Fix them until they pass, running only those tests again (and, if you changed code other tests use, the tests of those classes). " +
            ManyFailingTests);

        // ---------- git ----------

        public static readonly DilanAction WriteCommitMessage = new DilanAction("Write Commit Message",
            "Analyze git status and the changes that will be committed (git diff --cached, the staged ones; if nothing is staged, git diff HEAD " +
            "and the untracked files) and write a commit message: show it and copy it to the clipboard with setClipboard. Do not commit.");

        // git diff alone shows only what is not staged: a change already added with git add would not be reviewed.
        public static readonly DilanAction ReviewChanges = new DilanAction("Review Changes",
            "Review the uncommitted changes, staged and not staged (git diff HEAD, and the untracked files git status lists), for bugs, risks and " +
            "code that could be improved. Report each problem with reportFindings " +
            "(file, line, severity and explanation), so they appear in the Error List, and summarize at the end. Do not change anything.");

        public static readonly DilanAction ResolveConflicts = new DilanAction("Resolve Conflicts",
            "Find the merge conflicts (git status), resolve them keeping the intent of both sides, and build. Do not commit.");

        // ---------- errors ----------

        /// <summary>Explain an error or warning, with its message when it is known (light bulb and editor tooltip).</summary>
        public static string ExplainProblem(string path, int line, string lineText, string message) =>
            $"Explain {(string.IsNullOrWhiteSpace(message) ? "the error or warning" : "the problem \"" + message.Trim() + "\"")} at line {line} of {path}: " +
            $"what it means, why it happens here and how to fix it, without changing anything.\nThe line: {(lineText ?? "").Trim()}";
    }
}
