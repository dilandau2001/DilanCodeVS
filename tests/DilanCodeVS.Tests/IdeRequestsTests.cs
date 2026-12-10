using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core.Prompts;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The exception and build error requests start from the evidence Visual Studio shows.</summary>
    public class IdeRequestsTests
    {
        [Fact]
        public void An_exception_comes_with_where_it_stopped_the_stack_the_locals_and_the_code()
        {
            var stack = new List<StoppedFrame>
            {
                new StoppedFrame { Function = "System.Linq.Enumerable.First", File = null },
                new StoppedFrame { Function = "Shop.Orders.Reorder", File = @"C:\shop\Orders.cs", Line = 42 },
                new StoppedFrame { Function = "Shop.Program.Main", File = @"C:\shop\Program.cs", Line = 7 },
            };
            var locals = new List<(string, string, string)> { ("order", "Shop.Order", "{Shop.Order}"), ("lines", "int", new string('9', 500)) };
            var code = IdeRequests.CodeAround(new[] { "a", "b", "c", "d", "e" }, 3, 1);
            var text = IdeRequests.ExceptionEvidence("System.InvalidOperationException", "\"Sequence contains no elements\"", stack, locals, code);

            Assert.StartsWith("<exception>", text);
            Assert.Contains("Message: Sequence contains no elements", text);
            // The first frame with source, not the library's.
            Assert.Contains(@"Stopped at: C:\shop\Orders.cs:42", text);
            Assert.Contains(@"Shop.Program.Main  (C:\shop\Program.cs:7)", text);
            Assert.Contains("order (Shop.Order) = {Shop.Order}", text);
            Assert.Contains("…", text);
            Assert.Contains("> 3: c", text);
            Assert.Contains("  2: b", text);
            Assert.DoesNotContain("1: a", text);
        }

        [Fact]
        public void The_code_around_a_line_outside_the_file_is_nothing()
        {
            Assert.Null(IdeRequests.CodeAround(new[] { "a" }, 5));
            Assert.Null(IdeRequests.CodeAround(null, 1));
            Assert.Equal("Type: unknown", IdeRequests.ExceptionEvidence(null, null, null, null, null).Split('\n')[1]);
        }

        [Fact]
        public void Build_errors_come_with_the_line_they_point_at_and_the_bar_says_how_many()
        {
            var errors = Enumerable.Range(1, 30).Select(i => new BuildError
            {
                File = @"C:\shop\Refunds.cs", Line = i, Code = "CS0103", Message = "The name 'fee' does not exist", Project = "Shop", SourceLine = "   return fee;  ",
            }).ToList();
            var text = IdeRequests.BuildEvidence(errors, 31);
            Assert.Contains("The build failed with 31 error(s) (the first 30)", text);
            Assert.Contains(@"- C:\shop\Refunds.cs:1 CS0103 The name 'fee' does not exist [Shop]", text);
            Assert.Contains("    > return fee;", text);
            Assert.Equal(IdeRequests.MaxErrors, text.Split('\n').Count(l => l.StartsWith("- ")));

            Assert.Equal("The build failed with 31 errors: Refunds.cs(1) The name 'fee' does not exist", IdeRequests.BuildFailedSummary(errors, 31));
            Assert.Equal("The build failed with 1 error: no file", IdeRequests.BuildFailedSummary(new[] { new BuildError { Message = "no file" } }, 1));
        }

        [Fact]
        public void Asking_investigates_and_fixing_builds()
        {
            Assert.Contains("without applying it", IdeRequests.ExplainException);
            Assert.Contains("without applying it", IdeRequests.ExplainBuild);
            Assert.Contains("build until it succeeds", IdeRequests.FixException);
            Assert.Contains("buildSolution until it succeeds", IdeRequests.FixBuild);
        }

        [Fact]
        public void The_last_build_or_test_run_says_what_the_agent_may_claim()
        {
            Assert.Null(DilanCodeVS.Core.Agent.NativeAgentSession.FailedCheck("Read", "{}"));
            Assert.Null(DilanCodeVS.Core.Agent.NativeAgentSession.FailedCheck("runTests", "not json"));
            Assert.Equal("", DilanCodeVS.Core.Agent.NativeAgentSession.FailedCheck("mcp__visualstudio__runTests", "{\"total\":4,\"passed\":4,\"failed\":0}"));
            Assert.Equal("The last test run failed: 1 of 4 tests fail (ReturnsTests.Weekend).",
                DilanCodeVS.Core.Agent.NativeAgentSession.FailedCheck("runTests", "{\"total\":4,\"passed\":3,\"failed\":1,\"failures\":[{\"test\":\"ReturnsTests.Weekend\"}]}"));
            Assert.Equal("", DilanCodeVS.Core.Agent.NativeAgentSession.FailedCheck("buildSolution", "{\"succeeded\":true}"));
            Assert.Equal("The last build failed (2 errors).", DilanCodeVS.Core.Agent.NativeAgentSession.FailedCheck("runTests", "{\"succeeded\":false,\"errors\":[\"a\",\"b\"]}"));
        }

        [Fact]
        public void Dilan_checks_the_build_and_the_tests_itself()
        {
            var ok = Newtonsoft.Json.Linq.JObject.Parse("{\"succeeded\":true}");
            Assert.Equal((true, "Builds. Tests: 4 of 4 pass."), Verification.Summarize(ok, Newtonsoft.Json.Linq.JObject.Parse("{\"total\":4,\"passed\":4,\"failed\":0}")));
            var failing = Verification.Summarize(ok, Newtonsoft.Json.Linq.JObject.Parse("{\"total\":4,\"passed\":3,\"failed\":1,\"failures\":[{\"test\":\"T.A\"}]}"));
            Assert.False(failing.Ok);
            Assert.Equal("Builds. Tests: 1 of 4 FAIL: T.A", failing.Text);
            Assert.Equal((false, "Build failed (1 error): CS0103 fee"), Verification.Summarize(Newtonsoft.Json.Linq.JObject.Parse("{\"succeeded\":false,\"errors\":[\"CS0103 fee\"]}"), null));
            Assert.False(Verification.Summarize(null, null).Ok);
            Assert.Equal((true, "Builds. Tests: 5 pass, none fail (14 not run)."), Verification.Summarize(ok, Newtonsoft.Json.Linq.JObject.Parse("{\"total\":19,\"passed\":5,\"failed\":0,\"skipped\":14}")));
            Assert.Equal((true, "Builds. Tests not run."), Verification.Summarize(ok, null));
        }
    }
}
