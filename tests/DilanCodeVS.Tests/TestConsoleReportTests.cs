using DilanCodeVS.Core.Cli;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class TestConsoleReportTests
    {
        // Real output of "dotnet test --no-ansi" with Microsoft.Testing.Platform and xUnit v3 (paths shortened).
        private const string Output = @"Running tests from C:\src\Demo\bin\Debug\net10.0\Fail.Tests.dll (net10.0|x64)
skipped Demo.Calculator.Divides
  not yet
  from C:\src\Demo\bin\Debug\net10.0\Fail.Tests.dll (net10.0|x64)
failed Demo.Calculator.Subtracts (4ms)
  Assert.Equal() Failure: Values differ
Expected: 1
Actual:   2
  from C:\src\Demo\bin\Debug\net10.0\Fail.Tests.dll (net10.0|x64)
  Assert.Equal() Failure: Values differ
  Expected: 1
  Actual:   2
    at Demo.Calculator.Subtracts() in C:\src\Demo\Tests.cs:6
    at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
C:\src\Demo\bin\Debug\net10.0\Fail.Tests.dll (net10.0|x64) failed with 1 error(s) [+1/x1/?1] (621ms)
Exit code: 2
  Standard output: xUnit.net v3 Microsoft.Testing.Platform v1 Runner v3.2.2+728c1dce01 (64-bit .NET 10.0.15)
  
  Telemetry
  ---------
  Microsoft Testing Platform collects usage data in order to help us improve your experience. The data is collected by Microsoft and are not shared with anyone.
  You can opt-out of telemetry by setting the TESTINGPLATFORM_TELEMETRY_OPTOUT or DOTNET_CLI_TELEMETRY_OPTOUT environment variable to '1' or 'true' using your favorite shell.
  
  Read more about Microsoft Testing Platform telemetry: https://aka.ms/testingplatform/telemetry

Test run summary: Failed!
  total: 3
  failed: 1
  succeeded: 1
  skipped: 1
  duration: 1s 070ms
Test run completed with non-success exit code: 2. At least one test failed. See: https://aka.ms/testingplatform/exitcodes";

        [Fact]
        public void Counts_and_failures_are_read_from_the_console()
        {
            var report = TestConsoleReport.Parse(Output);

            Assert.Equal(3, (int)report["total"]);
            Assert.Equal(1, (int)report["passed"]);
            Assert.Equal(1, (int)report["failed"]);
            Assert.Equal(1, (int)report["skipped"]);
            var failure = Assert.Single(report["failures"]);
            Assert.Equal("Demo.Calculator.Subtracts", (string)failure["test"]);
            Assert.Contains("Expected: 1", (string)failure["message"]);
            Assert.Contains("Tests.cs:6", (string)failure["message"]);
            Assert.DoesNotContain("Telemetry", (string)failure["message"]);
        }

        [Fact]
        public void Several_assemblies_are_added_up()
        {
            var output = "Test run summary: Passed!\n  total: 5\n  failed: 0\n  succeeded: 5\n  skipped: 0\n" +
                         "Test run summary: Passed!\n  total: 2\n  failed: 0\n  succeeded: 2\n  skipped: 0\n";

            var report = TestConsoleReport.Parse(output);

            Assert.Equal(7, (int)report["total"]);
            Assert.Equal(7, (int)report["passed"]);
        }

        [Fact]
        public void A_build_failure_has_no_summary()
        {
            Assert.Null(TestConsoleReport.Parse("Tests.cs(4,6): error CS0246: The type 'Fact' could not be found\nBuild failed with exit code: 1."));
        }

        [Fact]
        public void Colour_codes_are_ignored()
        {
            var report = TestConsoleReport.Parse("\u001b[31mfailed A.B.C (2ms)\u001b[0m\n  boom\n  total: 1\n  failed: 1\n  succeeded: 0\n  skipped: 0\n");
            Assert.Equal("A.B.C", (string)report["failures"][0]["test"]);
            Assert.Equal("boom", (string)report["failures"][0]["message"]);
        }
    }
}
