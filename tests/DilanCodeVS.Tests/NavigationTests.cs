using System;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Prompts;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>Reading and navigating code as a developer does: whole files, Shift+F12 and Ctrl+F12 for C++.</summary>
    public class NavigationTests : IDisposable
    {
        private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "nav-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private string Write(string name, string text)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllText(path, text);
            return path;
        }

        [Fact]
        public void A_small_window_of_a_file_that_fits_gives_the_whole_file()
        {
            var lines = Enumerable.Range(1, 300).Select(i => "line " + i).ToArray();
            var window = ReadWindow.Choose(lines, 120, 20, 100_000);
            Assert.Equal(1, window.Offset);
            Assert.Equal(300, window.Limit);
            Assert.Contains("120-139", window.Note);
        }

        [Fact]
        public void A_big_file_gives_as_many_lines_around_the_window_as_fit()
        {
            var lines = Enumerable.Range(1, 5000).Select(i => "some code on line " + i).ToArray();
            var window = ReadWindow.Choose(lines, 2500, 10, 20_000);
            Assert.True(window.Offset < 2500 && window.Offset + window.Limit > 2510);
            Assert.True(window.Limit > 300 && window.Limit < 1000);
            Assert.Contains("of 5000", window.Note);
        }

        [Fact]
        public void Without_a_known_budget_the_window_is_the_one_asked_for()
        {
            var lines = Enumerable.Range(1, 300).Select(i => "x").ToArray();
            var window = ReadWindow.Choose(lines, 10, 5, 0);
            Assert.Equal(10, window.Offset);
            Assert.Equal(5, window.Limit);
            Assert.Null(window.Note);
        }

        private string[] Sources() => new[]
        {
            Write("pricing.h", "#pragma once\nclass Pricing {\npublic:\n    virtual double discount(int quantity) const;\n    int total(int q);\n};\n" +
                               "class Bulk : public Pricing {\npublic:\n    double discount(int quantity) const override { return 0.2; }\n};\n"),
            Write("pricing.cpp", "#include \"pricing.h\"\n// discount( is in a comment\ndouble Pricing::discount(int quantity) const\n{\n" +
                                 "    if (quantity > 10) return 0.1;\n    return 0;\n}\n\nint Pricing::total(int q)\n{\n    auto d = discount(q);\n" +
                                 "    const char* s = \"discount(\";\n    return (int)(q * (1 - d));\n}\n"),
            Write("tests.cpp", "TEST(PricingTests, Discount)\n{\n    Pricing p;\n    EXPECT_EQ(0.1, p.discount(11));\n}\n"),
        };

        [Fact]
        public void References_in_cpp_say_what_each_use_is_and_the_function_it_is_in()
        {
            var hits = NativeNavigation.References(Sources(), "discount", null);
            Assert.DoesNotContain(hits, h => h.Text.Contains("in a comment") || h.Text.Contains("\"discount(\""));
            var definition = hits.Single(h => h.File.EndsWith("pricing.cpp") && h.Kind == "definition");
            Assert.Equal(3, definition.Line);
            Assert.Contains(hits, h => h.Kind == "call" && h.In == "Pricing::total" && h.Line == 11);
            Assert.Contains(hits, h => h.Kind == "call" && h.In == "TEST(PricingTests, Discount)");
            Assert.Contains(hits, h => h.Kind == "declaration" && h.File.EndsWith("pricing.h") && h.Container == "Pricing");
        }

        [Fact]
        public void Implementations_in_cpp_are_the_bodies_and_the_overrides()
        {
            var hits = NativeNavigation.Implementations(Sources(), "Pricing::discount", null);
            Assert.Contains(hits, h => h.Kind == "definition" && h.File.EndsWith("pricing.cpp") && h.Line == 3);
            Assert.Contains(hits, h => h.Kind == "override" && h.Container == "Bulk");
            Assert.DoesNotContain(hits, h => h.File.EndsWith("tests.cpp"));
        }

        [Fact]
        public void The_classes_derived_from_a_cpp_class_are_its_implementations()
        {
            var hits = NativeNavigation.Implementations(Sources(), "Pricing", null);
            Assert.Contains(hits, h => h.Kind == "derived class" && h.Text.Contains("Bulk"));
        }

        [Fact]
        public void The_callers_of_a_cpp_function_are_grouped_by_function()
        {
            var callers = NativeNavigation.Callers(Sources(), "discount", "Pricing");
            Assert.Contains(callers, c => c.Function == "Pricing::total");
            Assert.Contains(callers, c => c.Function == "TEST(PricingTests, Discount)");
        }

        [Fact]
        public void A_rejection_with_words_asks_the_agent_to_answer_them_first()
        {
            var reject = PermissionDecision.Reject("¿por qué este cambio?");
            Assert.Equal("¿por qué este cambio?", reject.UserMessage);
            Assert.Contains("answer it now in text", reject.DenyMessage);
            Assert.Null(PermissionDecision.Reject("  ").UserMessage);
        }

        [Fact]
        public void Test_actions_after_a_run_start_from_the_evidence_and_only_fix_does_changes()
        {
            var tests = new[] { new PickedTest { Name = "PricingTests.Discount", Failed = true } };
            var explain = TestRequests.PromptAfterRun(TestAction.Explain, tests);
            Assert.Contains("already ran it", explain);
            Assert.Contains("Do not change any file", explain);
            Assert.Contains("Do not change any file", TestRequests.PromptAfterRun(TestAction.Debug, tests));
            Assert.DoesNotContain("Do not change any file", TestRequests.PromptAfterRun(TestAction.Fix, tests));
            Assert.Null(TestRequests.PromptAfterRun(TestAction.Profile, tests));
            Assert.Contains("<test_run>", TestRequests.Evidence("{}"));
            Assert.Contains("apply the fix you proposed", TestRequests.FixAfterInvestigation(tests));
        }
    
        [Fact]
        public void Google_test_checks_are_one_line_each_with_what_the_code_computed()
        {
            var message = @"C:\src\invoice_test.cpp:27
Expected equality of these values:
  19.90
    Which is: 19.899999999999999
  invoice.shipping
    Which is: 39.899999999999999
"
                + @"C:\src\invoice_test.cpp:28
Expected equality of these values:
  invoice.count
  count
    Which is: 3
"
                + @"Value of: order.empty()
  Actual: false
Expected: true
"
                + @"Expected: (total) > (0), actual: 0 vs 0
"
                + @"The difference between total and 54.37 is 24.6, which exceeds 0.01, where
total evaluates to 78.97,
54.37 evaluates to 54.37, and
0.01 evaluates to 0.01.";
            var checks = DilanCodeVS.Core.Agent.AssertionText.Read(message);
            Assert.Contains("invoice.shipping is 39.899999999999999, expected 19.90", checks);
            Assert.Contains("invoice.count (invoice.count) and count (3) are not equal", checks);
            Assert.Contains("order.empty() is false, expected true", checks);
            Assert.Contains("total > 0 is false: total is 0, 0 is 0", checks);
            Assert.Contains("total is 78.97, expected 54.37", checks);
            Assert.Empty(DilanCodeVS.Core.Agent.AssertionText.Read(@"Assert.Equal() Failure: Values differ
Expected: 19.9
Actual:   39.9"));
        }
}
}
