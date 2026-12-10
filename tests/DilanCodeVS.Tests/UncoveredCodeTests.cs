using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core.Prompts;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class UncoveredCodeTests
    {
        private static Dictionary<string, Dictionary<int, bool>> Coverage() => new Dictionary<string, Dictionary<int, bool>>(System.StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\src\Shop\Fee.cs"] = new Dictionary<int, bool> { [3] = true, [4] = false, [5] = false, [9] = true, [12] = false },
        };

        [Fact]
        public void A_scope_counts_only_its_own_lines_and_lists_those_no_test_runs()
        {
            var measure = UncoveredCode.Of(new UncoveredCode.Scope { File = @"C:\src\Shop\Fee.cs", FirstLine = 3, LastLine = 9 }, Coverage());
            Assert.True(measure.Known);
            Assert.Equal(4, measure.Coverable);
            Assert.Equal(new[] { 4, 5 }, measure.Uncovered);
            Assert.Equal(2, measure.Covered);
        }

        [Fact]
        public void A_constant_is_not_a_line_to_cover()
        {
            var source = Enumerable.Range(1, 12).Select(n => "x();").ToArray();
            source[3] = "    public const decimal LateShare = 0.15m;";
            var measure = UncoveredCode.Of(new UncoveredCode.Scope { File = @"C:\src\Shop\Fee.cs" }, Coverage(), source);
            Assert.Equal(new[] { 5, 12 }, measure.Uncovered);
            Assert.Equal(4, measure.Coverable);
        }

        [Fact]
        public void A_file_written_with_another_path_is_found_by_its_end_and_an_unknown_one_is_not_known()
        {
            Assert.True(UncoveredCode.Of(new UncoveredCode.Scope { File = @"c:/src/Shop/Fee.cs" }, Coverage()).Known);
            Assert.False(UncoveredCode.Of(new UncoveredCode.Scope { File = @"C:\src\Shop\Other.cs" }, Coverage()).Known);
        }

        [Fact]
        public void The_evidence_marks_the_lines_no_test_runs_in_the_code()
        {
            var source = Enumerable.Range(1, 12).Select(n => "line" + n).ToArray();
            var scope = new UncoveredCode.Scope { File = @"C:\src\Shop\Fee.cs", About = "the class Fee" };
            var text = UncoveredCode.Evidence(new[] { (scope, UncoveredCode.Of(scope, Coverage()), source) }, null, false);
            Assert.Contains("The tests run 2 of its 5 executable lines", text);
            Assert.Contains("Lines that no test runs: 4-5, 12.", text);
            Assert.Contains("✗    4  line4", text);
            Assert.Contains("     3  line3", text);
            Assert.Contains("FAIL already", text);
        }

        [Fact]
        public void The_check_at_the_end_says_before_and_after()
        {
            var scope = new UncoveredCode.Scope { File = @"C:\src\Shop\Fee.cs" };
            var before = UncoveredCode.Of(scope, Coverage());
            var later = Coverage();
            later[@"C:\src\Shop\Fee.cs"][4] = true;
            later[@"C:\src\Shop\Fee.cs"][5] = true;
            var text = UncoveredCode.Summary(new[] { (scope, before, UncoveredCode.Of(scope, later)) }, true);
            Assert.Equal("Fee.cs: 2 of 5 (40%) → 4 of 5 lines run by tests (80%). Still not run: lines 12.", text);
        }

        [Fact]
        public void Only_the_files_with_lines_no_test_runs_are_given_the_most_first()
        {
            UncoveredCode.Measure M(int coverable, params int[] uncovered)
            {
                var m = new UncoveredCode.Measure { Known = true, Coverable = coverable };
                m.Uncovered.AddRange(uncovered);
                return m;
            }
            var worth = UncoveredCode.Worth(new[]
            {
                (new UncoveredCode.Scope { File = "a" }, M(3)),
                (new UncoveredCode.Scope { File = "b" }, M(5, 1)),
                (new UncoveredCode.Scope { File = "c" }, M(5, 1, 2, 3)),
            });
            Assert.Equal(new[] { "c", "b" }, worth.Select(w => w.Scope.File));
        }
    }

    public class ConventionsTests
    {
        [Fact]
        public void A_rule_goes_at_the_end_of_the_conventions_section()
        {
            var content = "# Shop\r\n\r\n## Conventions\r\n\r\n- Money is decimal.\r\n\r\n## Build\r\n\r\ndotnet build\r\n";
            var result = Conventions.Add(content, "Return Result<T> instead of throwing in the services");
            Assert.Equal("# Shop\r\n\r\n## Conventions\r\n\r\n- Money is decimal.\r\n- Return Result<T> instead of throwing in the services\r\n\r\n## Build\r\n\r\ndotnet build\r\n", result);
        }

        [Fact]
        public void Without_a_section_it_is_created_at_the_end_and_a_file_can_start_empty()
        {
            Assert.Equal("# Shop\n\n## Conventions\n\n- Use xUnit.\n", Conventions.Add("# Shop\n", "Use xUnit."));
            Assert.Equal("## Conventions\n\n- Use xUnit.\n", Conventions.Add(null, "  \"Use xUnit.\" "));
        }

        [Theory]
        [InlineData("Ojo: en este proyecto el dinero siempre se redondea con Rounding.Cents", true)]
        [InlineData("Here we use Result<T> instead of exceptions", true)]
        [InlineData("No uses Math.Round", true)]
        [InlineData("Fix the failing test in TaxTests", false)]
        [InlineData("¿Por qué falla el build?", false)]
        public void A_message_that_may_state_a_rule_is_recognised(string text, bool teaches) => Assert.Equal(teaches, Conventions.MayTeach(text));

        [Fact]
        public void The_rule_is_taken_from_the_sentences_of_the_message_that_state_it()
        {
            Assert.Equal("En este proyecto el dinero siempre se redondea con Rounding.Cents, nunca con Math.Round.",
                Conventions.FromMessage("Añade un método MemberPrice con un 10% de descuento. Ojo: en este proyecto el dinero siempre se redondea con Rounding.Cents, nunca con Math.Round."));
            Assert.Null(Conventions.FromMessage("Añade un método MemberPrice."));
        }

        [Fact]
        public void A_rule_already_there_is_not_added_again()
        {
            var content = "## Conventions\n\n- Use   xUnit\n";
            Assert.Null(Conventions.Add(content, "use xunit."));
            Assert.True(Conventions.Contains(content, "Use xUnit."));
            Assert.Null(Conventions.Add(content, "   "));
        }
    }
}
