using System.IO;
using DilanCodeVS.Core.Cli;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>Why each change was made, shown next to Keep and Undo.</summary>
    public class EditReasonsTests
    {
        private static readonly string Root = Path.Combine(Path.GetTempPath(), "reasons");

        private static JObject Assistant(params JObject[] blocks) =>
            new JObject { ["type"] = "assistant", ["message"] = new JObject { ["role"] = "assistant", ["content"] = new JArray(blocks) } };

        private static JObject Text(string text) => new JObject { ["type"] = "text", ["text"] = text };

        private static JObject Edit(string path, string newString, string reason = null)
        {
            var input = new JObject { ["file_path"] = path, ["old_string"] = "x", ["new_string"] = newString };
            if (reason != null) input["reason"] = reason;
            return new JObject { ["type"] = "tool_use", ["id"] = "t", ["name"] = "Edit", ["input"] = input };
        }

        private static string Resolve(string path) => Path.GetFullPath(Path.Combine(Root, path));

        [Fact]
        public void The_text_before_an_edit_is_its_reason()
        {
            var reasons = new EditReasons();
            reasons.Track(Assistant(Text("The **discount** uses `>` but members with exactly 100 must get it, so it must be `>=`."),
                Edit(@"Shop\Orders.cs", "if (o.Subtotal >= 100m)")), Resolve);

            var reason = reasons.For(Resolve(@"Shop\Orders.cs"), new[] { "        if (o.Subtotal >= 100m)" });

            Assert.Equal("The discount uses > but members with exactly 100 must get it, so it must be >=.", reason);
        }

        [Fact]
        public void The_text_of_an_earlier_message_counts_when_the_edit_comes_alone()
        {
            var reasons = new EditReasons();
            reasons.Track(Assistant(Text("The test expects 51 but 50 is right: the test is wrong.")), Resolve);
            reasons.Track(Assistant(Edit("OrderTests.cs", "Assert.Equal(50m, total);")), Resolve);

            Assert.Equal("The test expects 51 but 50 is right: the test is wrong.", reasons.For(Resolve("OrderTests.cs"), new string[0]));
        }

        [Fact]
        public void Each_block_gets_the_reason_of_the_edit_that_wrote_it()
        {
            var reasons = new EditReasons();
            reasons.Track(Assistant(Text("Add the missing using."), Edit("A.cs", "using System.Linq;")), Resolve);
            reasons.Track(Assistant(Text("Null check before using the order."), Edit("A.cs", "if (order == null) return 0;")), Resolve);

            Assert.Equal("Add the missing using.", reasons.For(Resolve("A.cs"), new[] { "using System.Linq;" }));
            Assert.Equal("Null check before using the order.", reasons.For(Resolve("A.cs"), new[] { "    if (order == null) return 0;" }));
            Assert.Equal("Null check before using the order.", reasons.For(Resolve("A.cs"), new[] { "something else" }));
        }

        [Fact]
        public void A_reason_in_the_input_wins_and_a_finished_turn_forgets_the_text()
        {
            var reasons = new EditReasons();
            reasons.Track(Assistant(Text("Looking at it."), Edit("B.cs", "x = 1;", "Off by one in the loop bound.")), Resolve);
            Assert.Equal("Off by one in the loop bound.", reasons.For(Resolve("B.cs"), null));

            reasons.Track(new JObject { ["type"] = "result" }, Resolve);
            reasons.Track(Assistant(Edit("C.cs", "y = 2;")), Resolve);
            Assert.Null(reasons.For(Resolve("C.cs"), null));
        }

        [Fact]
        public void Files_no_longer_pending_are_forgotten()
        {
            var reasons = new EditReasons();
            reasons.Add(Resolve("A.cs"), null, "why A");
            reasons.Add(Resolve("B.cs"), null, "why B");
            reasons.Retain(p => p.EndsWith("A.cs"));

            Assert.Equal("why A", reasons.For(Resolve("A.cs"), null));
            Assert.Null(reasons.For(Resolve("B.cs"), null));
        }

        [Fact]
        public void A_long_explanation_is_cut_at_a_sentence()
        {
            var text = string.Join(" ", System.Linq.Enumerable.Repeat("This sentence explains a part of the fix.", 40));
            var clean = EditReasons.Clean(text);

            Assert.True(clean.Length <= EditReasons.MaxLength);
            Assert.EndsWith(".", clean);
        }

        [Fact]
        public void A_quick_fix_says_why_before_its_blocks()
        {
            var answer = "Why: `total` can be null when the cart is empty, so it is checked first.\n" +
                         "<<<<<<< SEARCH\nreturn total.Value;\n=======\nreturn total ?? 0;\n>>>>>>> REPLACE\n";

            Assert.Equal("total can be null when the cart is empty, so it is checked first.", EditBlocks.Reason(answer));
            Assert.Equal("return total ?? 0;\n", EditBlocks.Apply("return total.Value;\n", answer));
            Assert.Null(EditBlocks.Reason("<<<<<<< SEARCH\na\n=======\nb\n>>>>>>> REPLACE\n"));
            Assert.Contains("Why:", EditBlocks.BuildPrompt("A.cs", "a", 1, "a", "CS0001"));
        }
    }
}
