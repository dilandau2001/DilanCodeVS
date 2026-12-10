using System.Collections.Generic;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Prompts;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The branch review says which changed lines no test runs, measured, not guessed by the model.</summary>
    public class BranchReviewTests
    {
        private const string Calendar = @"C:\shop\Shop\Returns\Calendar.cs";

        private static BranchDiff Diff()
        {
            var diff = new BranchDiff { Base = "origin/main", Branch = "feature/returns", Root = @"C:\shop", MergeBase = "abc" };
            diff.Commits.Add("1234567 Returns window in business days");
            diff.Files[Calendar] = new List<(int, int)> { (8, 3), (20, 0) };
            diff.Files[@"C:\shop\Shop\Returns\Refunds.cs"] = new List<(int, int)> { (5, 2) };
            diff.Files[@"C:\shop\README.md"] = new List<(int, int)> { (1, 4) };
            diff.Files[@"C:\shop\Shop\Native\calc.cpp"] = new List<(int, int)> { (1, 4) };
            diff.Files[@"C:\shop\Shop.Tests\ReturnsTests.cs"] = new List<(int, int)> { (30, 2) };
            return diff;
        }

        [Fact]
        public void Only_the_changed_lines_the_tests_can_run_and_did_not_count()
        {
            var coverage = new Dictionary<string, Dictionary<int, bool>>(System.StringComparer.OrdinalIgnoreCase)
            {
                // Line 9 is a blank or a declaration: the report does not have it.
                [Calendar.ToLowerInvariant()] = new Dictionary<int, bool> { [8] = false, [10] = false, [11] = true, [30] = false },
                [@"C:\shop\Shop\Returns\Refunds.cs"] = new Dictionary<int, bool> { [5] = true, [6] = true },
                // A helper of the tests that no test runs is not a missing test.
                [@"C:\shop\Shop.Tests\ReturnsTests.cs"] = new Dictionary<int, bool> { [30] = false, [31] = false },
            };
            var untested = BranchReview.UntestedChanges(Diff(), coverage);

            var only = Assert.Single(untested);
            Assert.Equal(Calendar, only.File);
            Assert.Equal(new[] { 8, 10 }, only.Lines);
            Assert.Equal(2, only.Coverable);
        }

        [Fact]
        public void The_evidence_lists_them_or_says_why_it_could_not_measure()
        {
            var untested = new List<BranchReview.Untested> { new BranchReview.Untested { File = Calendar, Coverable = 3 } };
            untested[0].Lines.AddRange(new[] { 8, 9, 10 });
            var text = BranchReview.Evidence(Diff(), untested, null);
            Assert.StartsWith("<branch_review>", text);
            Assert.Contains(Calendar + ": lines 8-10 (3 of the 3 changed lines with code)", text);
            Assert.Contains("origin/main", text);

            Assert.Contains("None: the tests run every changed line", BranchReview.Evidence(Diff(), new List<BranchReview.Untested>(), null));
            Assert.Contains("Not measured: C++", BranchReview.Evidence(Diff(), new List<BranchReview.Untested>(), "Not measured: C++"));
            Assert.Empty(BranchReview.UntestedChanges(Diff(), null));
            Assert.Contains("SOME FAIL", BranchReview.Evidence(Diff(), untested, null, false));
            Assert.Contains("they all pass", BranchReview.Evidence(Diff(), untested, null, true));
            Assert.True(BranchReview.IsTestCode(@"C:\shop\tests\Calc.cs"));
            Assert.True(BranchReview.IsTestCode(@"C:\shop\Shop\CalendarTests.cs"));
            Assert.False(BranchReview.IsTestCode(@"C:\shop\Shop\Returns\Calendar.cs"));
        }

        [Fact]
        public void The_coverage_report_gives_every_line_with_whether_a_test_ran_it()
        {
            const string a = "<coverage><packages><package><classes><class filename=\"C:\\a.cs\"><lines><line number=\"1\" hits=\"0\"/><line number=\"2\" hits=\"3\"/></lines></class></classes></package></packages></coverage>";
            const string b = "<coverage><packages><package><classes><class filename=\"c:\\A.cs\"><lines><line number=\"1\" hits=\"1\"/></lines></class></classes></package></packages></coverage>";
            var lines = CoverageReport.Lines(new[] { a, b });
            Assert.True(lines[@"C:\a.cs"][1]);
            Assert.True(lines[@"C:\a.cs"][2]);
        }

        [Fact]
        public void The_review_reports_next_to_the_lines_and_changes_nothing()
        {
            Assert.Contains("reportFindings", BranchReview.Prompt);
            Assert.Contains("Do not change anything", BranchReview.Prompt);
            Assert.Contains("pull request", BranchReview.Prompt);
            Assert.Contains("Do not commit", BranchReview.FixAfterReview);
        }
    }
}
