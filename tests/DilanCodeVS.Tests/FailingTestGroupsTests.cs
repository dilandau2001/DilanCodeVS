using System.Linq;
using DilanCodeVS.Core.Prompts;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>Many failing tests are grouped by likely cause, each group for a conversation of its own.</summary>
    public class FailingTestGroupsTests
    {
        private static string Stack(string inner) =>
            (inner == null ? "" : $"   at {inner}(DateOnly day) in C:\\shop\\Shop\\Returns\\Calendar.cs:line 9\r\n") +
            "   at ReturnsTests.Some_test() in C:\\shop\\Shop.Tests\\ReturnsTests.cs:line 30\r\n";

        private static FailingTestGroups.Failure F(string test, string message, string inner) =>
            new FailingTestGroups.Failure { Test = test, Message = message, StackTrace = Stack(inner) };

        [Fact]
        public void Failures_with_the_same_message_once_values_are_left_out_and_the_same_code_go_together()
        {
            var failures = new[]
            {
                F("ReturnsTests.A", "Assert.Equal() Failure: Values differ\nExpected: 1\nActual:   0", "Shop.Returns.Calendar.BusinessDaysBetween"),
                F("ReturnsTests.B", "Assert.Equal() Failure: Values differ\nExpected: 5\nActual:   2", "Shop.Returns.Calendar.BusinessDaysBetween"),
                F("OrdersTests.C", "System.NullReferenceException: Object reference not set", "Shop.Orders.Reorder"),
                F("OrdersTests.D", "Expected \"ES12\" but was \"\"", null),
            };
            var groups = FailingTestGroups.Make(failures);

            Assert.Equal(3, groups.Count);
            Assert.Equal("ReturnsTests.A|ReturnsTests.B", groups[0].Filter);
            Assert.Equal("2 tests: fail in Calendar.BusinessDaysBetween (Assert.Equal() Failure: Values differ)", groups[0].Title);
            Assert.Contains(groups, g => g.Title.StartsWith("1 test: OrdersTests ("));
        }

        [Fact]
        public void A_big_group_is_split_so_each_conversation_has_a_few()
        {
            var failures = Enumerable.Range(1, 20).Select(i => F("T.Test" + i, "Boom " + i, "Shop.X.Y")).ToList();
            var groups = FailingTestGroups.Make(failures);
            Assert.Equal(new[] { 8, 8, 4 }, groups.Select(g => g.Tests.Count));
        }

        [Fact]
        public void The_request_of_a_group_names_its_tests_their_failures_and_runs_only_them()
        {
            var group = FailingTestGroups.Make(new[] { F("ReturnsTests.A", "Expected: 1\nActual: 0", "Shop.Returns.Calendar.IsBusinessDay") })[0];
            var prompt = FailingTestGroups.Prompt(group, 2, 5);
            Assert.Contains("group 2 of 5", prompt);
            Assert.Contains("runTests filter \"ReturnsTests.A\"", prompt);
            Assert.Contains("- ReturnsTests.A\n  Expected: 1\n  Actual: 0", prompt);
            Assert.Contains("Shop.Returns.Calendar.IsBusinessDay (Calendar.cs:9) <- ReturnsTests.Some_test (ReturnsTests.cs:30)", prompt);
        }

        [Fact]
        public void Values_quotes_and_numbers_do_not_split_a_cause()
        {
            Assert.Equal(FailingTestGroups.Shape("Expected \"a\" but was 'b' at 0x1F, 3.5"), FailingTestGroups.Shape("Expected \"zz\" but was 'q' at 0xAB, 12"));
            Assert.Null(FailingTestGroups.CodeUnderTest(new FailingTestGroups.Failure { StackTrace = Stack(null) }));
            var read = FailingTestGroups.Read(JObject.Parse("{\"failures\":[{\"test\":\"T.A\",\"message\":\"m\"},{\"message\":\"no name\"}]}"));
            Assert.Equal("T.A", Assert.Single(read).Test);
        }
    }
}
