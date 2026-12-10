using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core.Prompts;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The Test Explorer context menu: which actions apply and what they ask, without running the whole suite.</summary>
    public class TestRequestsTests
    {
        private static readonly List<KnownTest> Known = new List<KnownTest>
        {
            new KnownTest { Name = "BulkDiscount.FewUnitsHaveNoDiscount", Project = "calc_tests" },
            new KnownTest { Name = "BulkDiscount.TenUnitsGetFivePercent", Project = "calc_tests", Failed = true, Message = "Expected 5\nWhich is: 0" },
            new KnownTest { Name = "LineTotal.AppliesBulkDiscount", Project = "calc_tests", Failed = true, Message = "Expected 14.25" },
            new KnownTest { Name = "Shop.Tests.OrderTests.Total", Project = "Shop.Tests" },
        };

        [Theory]
        [InlineData(TestAction.Explain, false, false, true)]   // nothing selected: the failing tests of Test Explorer
        [InlineData(TestAction.Fix, false, false, true)]
        [InlineData(TestAction.Explain, true, false, false)]   // only passing tests selected
        [InlineData(TestAction.Fix, true, true, true)]
        [InlineData(TestAction.Debug, false, false, false)]    // Debug and Profile need a selection
        [InlineData(TestAction.Debug, true, false, true)]      // Debug: tests that pass
        [InlineData(TestAction.Debug, true, true, false)]      // a failure is for Explain
        [InlineData(TestAction.Profile, true, false, true)]
        public void Each_action_applies_to_its_selection(TestAction action, bool anySelected, bool anyFailed, bool applies) =>
            Assert.Equal(applies, TestRequests.Applies(action, anySelected, anyFailed));

        [Fact]
        public void A_selected_group_is_its_tests_and_explain_takes_only_the_failed_ones()
        {
            var nodes = new[] { new SelectedTestNode { Name = "BulkDiscount", Project = "calc_tests", Failed = true } };

            var tests = TestRequests.Subject(TestAction.Explain, TestRequests.Expand(nodes, Known));

            Assert.Equal(new[] { "BulkDiscount.TenUnitsGetFivePercent" }, tests.Select(t => t.Name));
            Assert.Equal("Expected 5\nWhich is: 0", tests[0].Message);
        }

        [Fact]
        public void A_selected_project_is_its_tests()
        {
            var nodes = new[] { new SelectedTestNode { Name = "", Project = "Shop.Tests" } };

            Assert.Equal(new[] { "Shop.Tests.OrderTests.Total" }, TestRequests.Expand(nodes, Known).Select(t => t.Name));
        }

        [Fact]
        public void With_nothing_selected_fix_is_about_all_the_failing_tests()
        {
            var tests = TestRequests.Subject(TestAction.Fix, TestRequests.Expand(new SelectedTestNode[0], Known));

            Assert.Equal(2, tests.Count);
        }

        [Fact]
        public void A_selected_test_keeps_its_duration_and_profile_names_it()
        {
            var nodes = new[] { new SelectedTestNode { Name = "Shop.Tests.OrderTests.Total", IsTest = true, DurationMs = 4200 } };

            var prompt = TestRequests.Prompt(TestAction.Profile, TestRequests.Subject(TestAction.Profile, TestRequests.Expand(nodes, Known)));

            Assert.Contains("the test Shop.Tests.OrderTests.Total", prompt);
            Assert.Contains("in 4200 ms", prompt);
        }

        [Theory]
        [InlineData(TestAction.Explain)]
        [InlineData(TestAction.Debug)]
        [InlineData(TestAction.Profile)]
        [InlineData(TestAction.Fix)]
        public void Every_request_names_the_tests_and_never_runs_the_whole_suite(TestAction action)
        {
            var tests = TestRequests.Subject(action, TestRequests.Expand(new SelectedTestNode[0], Known));

            var prompt = TestRequests.Prompt(action, tests);

            Assert.Contains("BulkDiscount.TenUnitsGetFivePercent", prompt);
            Assert.Contains("Expected 5 Which is: 0", prompt);
            if (action != TestAction.Debug) Assert.Contains("never the whole suite", prompt);
            if (action == TestAction.Explain || action == TestAction.Debug) Assert.Contains("Do not change anything", prompt);
        }

        [Fact]
        public void The_request_names_the_tests_once()
        {
            var one = TestRequests.Prompt(TestAction.Explain, new[] { new PickedTest { Name = "A.B", Failed = true } });
            var two = TestRequests.Prompt(TestAction.Fix, new[] { new PickedTest { Name = "A.B", Failed = true }, new PickedTest { Name = "A.C", Failed = true } });

            Assert.Contains("why the test A.B fails", one);
            Assert.DoesNotContain("the test the", one);
            Assert.Contains("Run the 2 tests A.B, A.C.", two);
            Assert.DoesNotContain("the test the", two);
            var both = TestRequests.Prompt(TestAction.Explain, new[] { new PickedTest { Name = "A.B", Failed = true }, new PickedTest { Name = "A.C", Failed = true } });
            Assert.Contains("why the 2 tests A.B, A.C fail,", both);
        }

        [Fact]
        public void Many_failing_tests_are_fixed_a_group_at_a_time_by_subagents()
        {
            var many = Enumerable.Range(1, 5).Select(i => new PickedTest { Name = "Shop.Tests.T" + i, Failed = true }).ToList();
            var few = many.Take(2).ToList();

            Assert.Contains("Task tool", TestRequests.Prompt(TestAction.Fix, many));
            Assert.DoesNotContain("Task tool", TestRequests.Prompt(TestAction.Fix, few));
            Assert.Contains("Task tool", DilanAction.FixFailingTests.Prompt());
        }

        [Fact]
        public void No_test_means_no_request()
        {
            Assert.Null(TestRequests.Prompt(TestAction.Fix, new List<PickedTest>()));
            Assert.Null(TestRequests.Prompt(TestAction.Explain, TestRequests.Subject(TestAction.Explain, new[] { new PickedTest { Name = "A" } })));
        }

        [Fact]
        public void The_old_requests_find_the_failing_tests_without_running_all_of_them()
        {
            Assert.Contains("onlyFailed", DilanAction.FixFailingTests.Prompt());
            Assert.DoesNotContain("Run the tests with runTests and fix", DilanAction.FixFailingTests.Prompt());
        }
    }
}
