using System.Linq;
using DilanCodeVS.Core.Agent;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The debugger's output and call stack, trimmed for the model.</summary>
    public class DebuggerTextTests
    {
        [Fact]
        public void Module_loads_and_thread_exits_are_left_out_of_the_debug_output()
        {
            var lines = new[]
            {
                "'calc_tests.exe' (Win32): Loaded 'C:\\Windows\\System32\\ntdll.dll'. Symbol loading disabled by Include/Exclude setting.",
                "'testhost.exe' (CoreCLR: clrhost): Loaded 'C:\\x\\Shop.dll'. Symbols loaded.",
                "The thread 36716 has exited with code 0 (0x0).",
                "C:\\src\\tests\\pricing_test.cpp(11): error: Expected equality of these values:",
                "The program '[36980] calc_tests.exe' has exited with code 1 (0x1).",
            };

            var kept = DebuggerText.WithoutNoise(lines).ToList();

            Assert.Equal(new[] { lines[3], lines[4] }, kept);
        }

        [Fact]
        public void Long_runs_of_frames_of_one_file_are_collapsed_and_keep_their_index()
        {
            var stack = new JArray(
                Frame(0, "calc::BulkDiscountPercent", @"C:\src\calc\pricing.cpp"),
                Frame(1, "BulkDiscount_TenUnits_Test::TestBody", @"C:\src\tests\pricing_test.cpp"));
            for (var i = 2; i < 12; i++) stack.Add(Frame(i, "testing::internal::Run" + i, @"C:\b\_deps\googletest-src\googletest\src\gtest.cc"));
            stack.Add(Frame(12, "main", @"C:\b\_deps\googletest-src\googletest\src\gtest_main.cc"));

            var collapsed = DebuggerText.CollapseRuns(stack);

            Assert.Equal(6, collapsed.Count);
            Assert.Equal(3, (int)collapsed[3]["index"]);
            Assert.Equal("… 8 more frames in gtest.cc", (string)collapsed[4]["function"]);
            Assert.Equal(12, (int)collapsed[5]["index"]);
        }

        [Fact]
        public void Short_runs_and_frames_without_a_file_stay()
        {
            var stack = new JArray(Frame(0, "a", @"C:\x.cpp"), Frame(1, "b", @"C:\x.cpp"), Frame(2, "c", @"C:\x.cpp"),
                new JObject { ["index"] = 3, ["function"] = "[External Code]" }, new JObject { ["index"] = 4, ["function"] = "[External Code]" });

            Assert.Equal(5, DebuggerText.CollapseRuns(stack).Count);
        }

        [Fact]
        public void Long_runs_of_frames_without_source_are_collapsed()
        {
            var stack = new JArray(Frame(0, "main", @"C:\x.cpp"));
            for (var i = 1; i < 6; i++) stack.Add(new JObject { ["index"] = i, ["function"] = "00007ffa4fdddda" + i });

            var collapsed = DebuggerText.CollapseRuns(stack);

            Assert.Equal(4, collapsed.Count);
            Assert.Equal("… 3 more frames without source", (string)collapsed[3]["function"]);
        }

        private static JObject Frame(int index, string function, string file) =>
            new JObject { ["index"] = index, ["function"] = function, ["file"] = file, ["line"] = 1 };
    }
}
