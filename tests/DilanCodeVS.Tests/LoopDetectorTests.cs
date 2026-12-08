using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>A model that reconsiders again and again ("Wait, … But wait, …") is cut and told to decide.</summary>
    public class LoopDetectorTests : IDisposable
    {
        private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "loop-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(_folder, true); }
            catch (IOException) { }
        }

        private static string Dithering(int times) => "The test expects 51. " + string.Concat(Enumerable.Range(0, times).Select(i =>
            i % 3 == 0 ? $"Wait, maybe the code is wrong ({i}). " : i % 3 == 1 ? $"But wait, the test changed too ({i}). " : $"Hmm, let me look again ({i}). "));

        [Fact]
        public void Reconsidering_too_many_times_is_a_loop_but_a_few_times_is_not()
        {
            var calm = new LoopDetector();
            calm.Add(Dithering(5));
            Assert.False(calm.Looping);

            var loop = new LoopDetector();
            foreach (var piece in Chunks(Dithering(LoopDetector.MaxSecondThoughts + 2), 7)) loop.Add(piece);
            Assert.True(loop.Looping);
            Assert.Contains("reconsidered", loop.Reason);
        }

        [Fact]
        public void Words_cut_between_two_pieces_are_counted_once()
        {
            var loop = new LoopDetector();
            var text = Dithering(LoopDetector.MaxSecondThoughts - 1);
            foreach (var piece in Chunks(text, 3)) loop.Add(piece);
            Assert.False(loop.Looping);
        }

        [Fact]
        public void Writing_the_same_paragraph_again_and_again_is_a_loop()
        {
            var loop = new LoopDetector();
            var paragraph = "The discount applies to members whose subtotal is greater than one hundred, so the expected total is fifty. ";
            foreach (var piece in Chunks(string.Concat(Enumerable.Repeat(paragraph, 8)), 20)) loop.Add(piece);
            Assert.True(loop.Looping);
            Assert.Contains("same text", loop.Reason);

            var normal = new LoopDetector();
            normal.Add(string.Join(" ", Enumerable.Range(0, 200).Select(i => "word" + i)));
            Assert.False(normal.Looping);
        }

        [Fact]
        public void Only_the_start_of_a_looping_text_is_kept()
        {
            var shortened = LoopDetector.Shorten(new string('x', 5000), 100);
            Assert.StartsWith(new string('x', 100), shortened);
            Assert.Contains("going round in circles", shortened);
            Assert.Equal("short", LoopDetector.Shorten("short"));
        }

        [Fact]
        public void The_reason_of_a_change_keeps_the_decision_and_drops_the_doubts()
        {
            var reason = DilanCodeVS.Core.Cli.EditReasons.Clean("I will fix the test because it expects 51m for a 50m order, which has no discount. Wait, I should use Edit. Actually, let me double check.");
            Assert.Equal("I will fix the test because it expects 51m for a 50m order, which has no discount.", reason);
            Assert.Equal("Actually the test is wrong.", LoopDetector.BeforeSecondThoughts("Actually the test is wrong."));
        }

        [Fact]
        public void An_edit_after_a_tool_result_without_its_own_explanation_does_not_take_an_older_text_as_reason()
        {
            var reasons = new DilanCodeVS.Core.Cli.EditReasons();
            JObject Assistant(params JObject[] blocks) => new JObject { ["type"] = "assistant", ["message"] = new JObject { ["content"] = new JArray(blocks) } };
            JObject Edit(string path, string reason = null) => new JObject { ["type"] = "tool_use", ["name"] = "Edit", ["input"] = new JObject { ["file_path"] = path, ["new_string"] = "x", ["reason"] = reason } };

            reasons.Track(Assistant(new JObject { ["type"] = "text", ["text"] = "I will start by running the tests." }, new JObject { ["type"] = "tool_use", ["name"] = "runTests", ["input"] = new JObject() }), p => p);
            reasons.Track(new JObject { ["type"] = "user", ["message"] = new JObject { ["content"] = new JArray() } }, p => p);
            reasons.Track(Assistant(Edit(@"C:\a.cs")), p => p);
            Assert.Null(reasons.For(@"C:\a.cs", new[] { "x" }));

            reasons.Track(Assistant(Edit(@"C:\b.cs", "The test expected 6 but 10 - 3 is 7; the code did not change.")), p => p);
            Assert.Equal("The test expected 6 but 10 - 3 is 7; the code did not change.", reasons.For(@"C:\b.cs", new[] { "x" }));
        }

        [Fact]
        public async Task An_ide_state_block_copied_into_the_answer_is_not_part_of_the_result()
        {
            var run = await RunAsync(m => m.Text("The tests pass now.\n\n```csharp\n<ide_state>\n...\n</ide_state>\n```"));
            Assert.Equal("The tests pass now.", (string)run.Result["result"]);
        }

        private const string Checkout = "class Checkout\n{\n    bool Ok(Stock stock) => stock.Available(\"mug\") > 0;\n}\n";

        private static string Diff => "I will use UnitsAvailable, the new name of the method, in `Checkout.cs`.\n\n```csharp\n<<<<\n    bool Ok(Stock stock) => stock.Available(\"mug\") > 0;\n" +
                                      "====\n    bool Ok(Stock stock) => stock.UnitsAvailable(\"mug\") > 0;\n>>>>\n```\n\n";

        [Fact]
        public async Task A_looping_answer_that_writes_the_change_as_a_diff_makes_that_edit_once()
        {
            File.WriteAllText(Path.Combine(_folder, "Checkout.cs"), Checkout);
            var run = await RunAsync(m =>
            {
                m.Text(Diff + "Wait, let me apply it. " + Diff + Dithering(LoopDetector.MaxSecondThoughts + 10));
                m.Text("Fixed.");
            }, "acceptEdits");

            Assert.Equal("Fixed.", (string)run.Result["result"]);
            Assert.Equal(Checkout.Replace("stock.Available(", "stock.UnitsAvailable("), File.ReadAllText(Path.Combine(_folder, "Checkout.cs")));
            var second = run.Model.Requests[1]["messages"].ToString();
            Assert.Contains("\"name\": \"Edit\"", second);
            Assert.Contains("I will use UnitsAvailable", second);                       // the reason, for the 💡
            Assert.DoesNotContain("[Dilan] Your answer was stopped", second);           // it acted: no loop note
        }

        [Fact]
        public async Task A_looping_answer_that_writes_the_Edit_call_as_text_makes_that_edit_once()
        {
            File.WriteAllText(Path.Combine(_folder, "Checkout.cs"), Checkout);
            // As Gemma wrote it, between "Wait" and "Actually", again and again.
            var call = "```csharp\nEdit(file_path=\"Checkout.cs\", old_string=\"    bool Ok(Stock stock) => stock.Available(\\\"mug\\\") > 0;\", " +
                       "new_string=\"    bool Ok(Stock stock) => stock.UnitsAvailable(\\\"mug\\\") > 0;\", reason=\"Available was renamed to UnitsAvailable.\")\n```\n\n";
            var run = await RunAsync(m =>
            {
                m.Text("I will fix it.\n\n" + call + "Wait, let me check. " + call + "Actually, I'll just do it. " + call + Dithering(LoopDetector.MaxSecondThoughts + 10));
                m.Text("Fixed.");
            }, "acceptEdits");

            Assert.Equal("Fixed.", (string)run.Result["result"]);
            Assert.Equal(Checkout.Replace("stock.Available(", "stock.UnitsAvailable("), File.ReadAllText(Path.Combine(_folder, "Checkout.cs")));
            Assert.Single(run.Model.Requests[1]["messages"].SelectTokens("$..[?(@.name == 'Edit')]"));
        }

        [Fact]
        public async Task A_diff_with_line_numbers_is_repaired_and_a_loop_after_progress_does_not_stop_the_turn()
        {
            File.WriteAllText(Path.Combine(_folder, "Checkout.cs"), Checkout);
            File.WriteAllText(Path.Combine(_folder, "Tax.cs"), "class Tax\n{\n    decimal Vat(decimal a) => Math.Round(a * 0.21m, 2);\n}\n");
            string Numbered(string file, int line, string before, string after) =>
                $"I will fix `{file}`.\n\n```csharp\n<<<<\n    {line}:{before}\n====\n    {line}:{after}\n>>>>\n```\n\n";
            var shipping = Numbered("Checkout.cs", 3, "    bool Ok(Stock stock) => stock.Available(\"mug\") > 0;", "    bool Ok(Stock stock) => stock.UnitsAvailable(\"mug\") > 0;");
            var tax = Numbered("Tax.cs", 3, "    decimal Vat(decimal a) => Math.Round(a * 0.21m, 2);", "    decimal Vat(decimal a) => Math.Round(a * 0.21m, 2, MidpointRounding.AwayFromZero);");
            var run = await RunAsync(m =>
            {
                m.Text(shipping + "Wait, I'll use Edit. " + shipping + Dithering(LoopDetector.MaxSecondThoughts + 10));
                m.Text(tax + "Wait, I'll use Edit. " + tax + Dithering(LoopDetector.MaxSecondThoughts + 10));   // a second loop, after progress
                m.Text("Both fixed.");
            }, "acceptEdits");

            Assert.Equal("Both fixed.", (string)run.Result["result"]);
            Assert.Contains("stock.UnitsAvailable(", File.ReadAllText(Path.Combine(_folder, "Checkout.cs")));
            Assert.Contains("MidpointRounding.AwayFromZero", File.ReadAllText(Path.Combine(_folder, "Tax.cs")));
        }

        [Fact]
        public async Task A_diff_in_a_normal_answer_stays_text()
        {
            File.WriteAllText(Path.Combine(_folder, "Checkout.cs"), Checkout);
            var run = await RunAsync(m => m.Text("You could change it like this:\n\n" + Diff), "acceptEdits");

            Assert.Equal(Checkout, File.ReadAllText(Path.Combine(_folder, "Checkout.cs")));
            Assert.Single(run.Model.Requests);
        }

        /// <summary>LM Studio's /api/v0/models, and nothing else.</summary>
        private sealed class LmStudio : System.Net.Http.HttpMessageHandler
        {
            public readonly ConcurrentQueue<string> Asked = new ConcurrentQueue<string>();
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
            {
                Asked.Enqueue(request.RequestUri.ToString());
                var body = "{\"data\":[{\"id\":\"other\",\"loaded_context_length\":4096},{\"id\":\"google/gemma-4-26b-a4b-qat\",\"state\":\"loaded\",\"loaded_context_length\":32768}]}";
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(body) });
            }
        }

        private async Task<(string Result, LmStudio Server)> ContextAsync(string baseUrl, ProviderKind kind)
        {
            var server = new LmStudio();
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = kind, BaseUrl = baseUrl, Model = "google/gemma-4-26b-a4b-qat" },
                WorkingDirectory = _folder,
                Home = Directory.CreateDirectory(Path.Combine(_folder, "home-" + Guid.NewGuid().ToString("N"))).FullName,
                Handler = server,
                Tools = BuiltinTools.All(),
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            await session.SendUserTextAsync("/context");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                    if ((string)message["type"] == "result") { session.Dispose(); return ((string)message["result"], server); }
            throw new TimeoutException();
        }

        [Fact]
        public async Task The_context_a_local_model_was_loaded_with_is_the_one_used_to_summarize()
        {
            var local = await ContextAsync("http://localhost:1234/v1", ProviderKind.OpenAICompatible);
            Assert.Contains("of 32,768 tokens", local.Result.Replace(".", ","));
            Assert.Equal("http://localhost:1234/api/v0/models", Assert.Single(local.Server.Asked));

            // Another server is asked only for its list of models (it costs nothing), not for LM Studio's.
            var remote = await ContextAsync("https://api.example.com/v1", ProviderKind.OpenAICompatible);
            Assert.Contains("of 32,768 tokens", remote.Result.Replace(".", ","));
            Assert.Equal("https://api.example.com/v1/models", Assert.Single(remote.Server.Asked));
        }

        private async Task<(NativeAgentTests.ScriptedModel Model, JObject Result)> RunAsync(Action<NativeAgentTests.ScriptedModel> script, string mode = null)
        {
            var model = new NativeAgentTests.ScriptedModel();
            script(model);
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                Home = Directory.CreateDirectory(Path.Combine(_folder, "home-" + Guid.NewGuid().ToString("N"))).FullName,
                Handler = model,
                Tools = BuiltinTools.All(),
                PermissionMode = mode,
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            await session.SendUserTextAsync("Fix the failing test");
            JObject result = null;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                    if ((string)message["type"] == "result") { result = message; break; }
            session.Dispose();
            return (model, result);
        }

        [Fact]
        public async Task A_dithering_answer_is_cut_and_the_model_is_told_to_decide()
        {
            var run = await RunAsync(m =>
            {
                m.Text(Dithering(LoopDetector.MaxSecondThoughts + 40));
                m.Text("The test is wrong: the doc comment says 10% off from 100, so 50 stays 50.");
            });

            Assert.Equal("The test is wrong: the doc comment says 10% off from 100, so 50 stays 50.", (string)run.Result["result"]);
            Assert.Null(run.Model.Requests[0]["tool_choice"]);
            Assert.Equal("any", (string)run.Model.Requests[1]["tool_choice"]?["type"]);   // after the loop it must act
            var second = run.Model.Requests[1]["messages"].ToString();
            Assert.Contains("[Dilan] Your answer was stopped because it reconsidered", second);
            Assert.Contains("going round in circles", second);              // the looping text was shortened
            Assert.DoesNotContain($"({LoopDetector.MaxSecondThoughts + 39})", second);
        }

        [Fact]
        public async Task A_model_that_loops_again_after_the_note_is_stopped()
        {
            var run = await RunAsync(m =>
            {
                for (var i = 0; i < 40; i++) m.Text(Dithering(LoopDetector.MaxSecondThoughts + 10));
            });

            Assert.StartsWith("Stopped: the model kept going round in circles", (string)run.Result["dilan_note"]);   // shown in the chat
            // Before that, summarized and sent another way a few times.
            Assert.Equal(NativeAgentSession.MaxRecoveries, run.Model.Requests.Count(r => r["tools"] != null && r["messages"].Last.ToString().Contains("You were going round in circles")));
            Assert.Null(run.Model.Requests.Last()["tools"]);                                                            // and one more, for its summary
        }

        private static System.Collections.Generic.IEnumerable<string> Chunks(string text, int size)
        {
            for (var i = 0; i < text.Length; i += size) yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }
}
