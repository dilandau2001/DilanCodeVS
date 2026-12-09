using System;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Agent;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>Where one test went in the code, from the code coverage of a run of it alone.</summary>
    public class TestPathTests : IDisposable
    {
        private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tpath-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private string Pricing => Path.Combine(_root, @"src\calc\pricing.cpp");

        // As Microsoft.CodeCoverage.Console writes it: the same file in several classes, a method per function, hits per line.
        private string Cobertura() =>
            "<coverage><packages><package name=\"calc_tests.exe\"><classes>" +
            $"<class name=\"calc\" filename=\"{Pricing}\"><methods>" +
            "<method name=\"calc::BulkDiscountPercent(int)\"><lines><line number=\"8\" hits=\"1\"/><line number=\"9\" hits=\"1\"/><line number=\"10\" hits=\"1\"/><line number=\"11\" hits=\"1\"/><line number=\"12\" hits=\"0\"/><line number=\"13\" hits=\"1\"/></lines></method>" +
            "<method name=\"calc::OrderTotal(...)\"><lines><line number=\"26\" hits=\"0\"/><line number=\"27\" hits=\"0\"/></lines></method>" +
            "</methods></class>" +
            $"<class name=\"calc2\" filename=\"{Pricing}\"><methods>" +
            "<method name=\"calc::LineTotal(const calc::Line &amp;)\"><lines><line number=\"19\" hits=\"1\"/><line number=\"20\" hits=\"1\"/><line number=\"21\" hits=\"1\"/></lines></method>" +
            "</methods></class>" +
            "<class name=\"gtest\" filename=\"C:\\deps\\gtest.cc\"><methods><method name=\"testing::Run\"><lines><line number=\"1\" hits=\"5\"/></lines></method></methods></class>" +
            "</classes></package></packages></coverage>";

        [Fact]
        public void The_functions_and_lines_that_ran_and_the_branch_not_taken()
        {
            var runs = TestPath.Parse(Cobertura(), f => f.StartsWith(_root, StringComparison.OrdinalIgnoreCase));

            var file = Assert.Single(runs);
            Assert.Equal(new[] { "calc::BulkDiscountPercent", "calc::LineTotal" }, file.Methods.Select(m => m.Method).ToArray());   // OrderTotal did not run
            var failure = new JObject();
            TestPath.Annotate(failure, runs, null, _root);
            Assert.Equal(@"src\calc\pricing.cpp: calc::BulkDiscountPercent (8-11, 13; not run: 12); calc::LineTotal (19-21)", (string)failure["ranThrough"][0]);
            Assert.Null(failure["changedAndRan"]);
        }

        [Fact]
        public void The_changed_lines_the_test_ran_are_the_suspects()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Pricing));
            File.WriteAllText(Pricing, string.Join("\n", Enumerable.Range(1, 30).Select(i => i == 11 ? "    if (quantity > 10) return 5;" : "line " + i)));
            var diff = new BranchDiff { Root = _root };
            diff.Files[Pricing] = new System.Collections.Generic.List<(int, int)> { (11, 1), (27, 1) };
            diff.Local[Pricing] = "staged";
            diff.LocalLines[Pricing] = new System.Collections.Generic.List<(int, int)> { (11, 1) };

            var failure = new JObject();
            TestPath.Annotate(failure, TestPath.Parse(Cobertura(), f => f.StartsWith(_root, StringComparison.OrdinalIgnoreCase)), diff, _root);

            var suspect = Assert.Single((JArray)failure["changedAndRan"]);                     // 27 changed too, but did not run
            Assert.Equal(@"src\calc\pricing.cpp:11: if (quantity > 10) return 5; [not committed yet: staged]", (string)suspect);
        }

        [Fact]
        public void Nothing_changed_that_ran_says_so()
        {
            var failure = new JObject();
            TestPath.Annotate(failure, TestPath.Parse(Cobertura(), f => f.StartsWith(_root, StringComparison.OrdinalIgnoreCase)), new BranchDiff { Root = _root }, _root);
            Assert.Contains("ran no line", (string)failure["changedAndRan"]);
        }

        [Theory]
        [InlineData("Airbus::Mpm::UnitTests::Tools.CommandTests.generate_WithInvalidSourcePath_ExitCodeIsZero", "CommandTests.generate_WithInvalidSourcePath_ExitCodeIsZero")]
        [InlineData("Airbus::Mpm::UnitTests.GenerateMultipleFormatsTests/GenerateCmdTests.createResult/0", "GenerateMultipleFormatsTests/GenerateCmdTests.createResult/0")]
        [InlineData("BulkDiscount.TenUnitsGetFivePercent", "BulkDiscount.TenUnitsGetFivePercent")]
        public void The_Google_Test_name_drops_the_namespace_Test_Explorer_adds(string name, string expected)
        {
            Assert.Equal(expected, TestPath.GoogleTestName(name));
        }

        [Fact]
        public void Line_numbers_are_written_as_ranges()
        {
            Assert.Equal("8-11, 13, 15-17", TestPath.Ranges(new[] { 13, 8, 9, 10, 11, 15, 16, 17, 9 }));
        }
    }
}
