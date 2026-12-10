using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The built-in agent against a scripted model server (no network, no CLI).</summary>
    public class NativeAgentTests : IDisposable
    {
        private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-" + Guid.NewGuid().ToString("N"))).FullName;
        private readonly string _home;

        public NativeAgentTests() => _home = Directory.CreateDirectory(Path.Combine(_folder, "home")).FullName;

        public void Dispose()
        {
            try { Directory.Delete(_folder, true); }
            catch (IOException) { }
        }

        private (NativeAgentSession session, BlockingCollection<JObject> messages) Start(ScriptedModel model, string mode = "default",
            ProviderKind kind = ProviderKind.AnthropicCompatible, int context = 0, string resume = null, bool checkDone = false,
            HttpMessageHandler handler = null, IEnumerable<AgentTool> extra = null, int providerContext = 0)
        {
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = kind, BaseUrl = "http://model.test", Model = "test-model", ContextWindow = providerContext },
                WorkingDirectory = _folder,
                PermissionMode = mode,
                Home = _home,
                Handler = handler ?? model,
                ContextWindow = context,
                ResumeSessionId = resume,
                CheckDone = checkDone,
                Tools = BuiltinTools.All().Concat(extra ?? new AgentTool[0]).ToList(),
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            return (session, messages);
        }

        private static JObject Until(BlockingCollection<JObject> messages, string type)
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                    if ((string)message["type"] == type) return message;
            throw new TimeoutException();
        }

        private static List<JObject> Turn(BlockingCollection<JObject> messages)
        {
            var seen = new List<JObject>();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                {
                    seen.Add(message);
                    if ((string)message["type"] == "result") return seen;
                }
            throw new TimeoutException();
        }

        [Fact]
        public async Task Reads_a_file_with_a_tool_and_answers_like_the_CLI()
        {
            File.WriteAllText(Path.Combine(_folder, "note.txt"), "The code word is HERON.");
            var model = new ScriptedModel();
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" });
            model.Text("HERON");
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("What is the code word?");
            var turn = Turn(messages);

            Assert.Equal("init", (string)turn.First()["subtype"]);
            Assert.Contains(turn, m => (string)m["type"] == "stream_event");
            var toolResult = turn.First(m => (string)m["type"] == "user")["message"]["content"][0];
            Assert.Contains("HERON", (string)toolResult["content"]);
            Assert.False((bool)toolResult["is_error"]);
            var result = turn.Last();
            Assert.False((bool)result["is_error"]);
            Assert.Equal("HERON", (string)result["result"]);

            // The model got the tools and, on the second call, the tool result.
            Assert.Contains(model.Requests[0]["tools"], t => (string)t["name"] == "Read");
            Assert.Equal("tool_result", (string)model.Requests[1]["messages"][2]["content"][0]["type"]);

            // The conversation is saved like the CLI's and can be resumed.
            Assert.Equal("What is the code word?", SessionHistory.List(_folder, 10, _home).Single().Title);
            session.Dispose();
            var (resumed, _) = Start(new ScriptedModel(), resume: session.SessionId);
            Assert.Equal(4, resumed.Messages.Count);
        }

        [Fact]
        public async Task Edits_ask_permission_and_can_be_rewound()
        {
            var file = Path.Combine(_folder, "a.cs");
            File.WriteAllText(file, "class A { int x = 1; }\n");
            var model = new ScriptedModel();
            model.ToolCall("Read", new JObject { ["file_path"] = file });
            model.ToolCall("Edit", new JObject { ["file_path"] = file, ["old_string"] = "x = 1", ["new_string"] = "x = 2", ["reason"] = "x must be 2." });
            model.Text("Done.");
            model.ToolCall("Edit", new JObject { ["file_path"] = file, ["old_string"] = "x = 2", ["new_string"] = "x = 3", ["reason"] = "x must be 3." });
            model.Text("Not done.");
            var (session, messages) = Start(model);
            var asked = new List<string>();
            var edited = new List<string>();
            var allow = true;
            session.PermissionHandler = (request, ct) =>
            {
                asked.Add((string)request["tool_name"]);
                return Task.FromResult(allow ? new PermissionDecision { Allow = true } : new PermissionDecision { DenyMessage = "No." });
            };
            session.BeforeEdit = path => { edited.Add(path); return Task.CompletedTask; };

            await session.SendUserMessageAsync(new JArray(new JObject { ["type"] = "text", ["text"] = "Set x to 2" }), "m1");
            Turn(messages);
            Assert.Equal(new[] { "Edit" }, asked);
            Assert.Equal(new[] { file }, edited);
            Assert.Contains("x = 2", File.ReadAllText(file));

            allow = false;
            await session.SendUserTextAsync("Now 3");
            var denied = Turn(messages).First(m => (string)m["type"] == "user")["message"]["content"][0];
            Assert.True((bool)denied["is_error"]);
            Assert.Contains("x = 2", File.ReadAllText(file));

            var preview = await session.RewindFilesAsync("m1", true);
            Assert.True((bool)preview["canRewind"]);
            Assert.Equal(file, (string)preview["filesChanged"][0]);
            Assert.Contains("x = 2", File.ReadAllText(file));
            await session.RewindFilesAsync("m1", false);
            Assert.Equal("class A { int x = 1; }\n", File.ReadAllText(file));
        }

        [Fact]
        public async Task Accept_edits_mode_still_asks_before_commands()
        {
            var model = new ScriptedModel();
            model.ToolCall("Write", new JObject { ["file_path"] = "new.txt", ["content"] = "hello", ["reason"] = "The greeting file." });
            model.ToolCall("PowerShell", new JObject { ["command"] = "Get-ChildItem" });
            model.Text("ok");
            var (session, messages) = Start(model, "acceptEdits");
            var asked = new List<string>();
            session.PermissionHandler = (request, ct) =>
            {
                asked.Add((string)request["tool_name"]);
                return Task.FromResult(new PermissionDecision { DenyMessage = "Not now." });
            };
            await session.SendUserTextAsync("go");
            Turn(messages);
            Assert.Equal("hello", File.ReadAllText(Path.Combine(_folder, "new.txt")));
            Assert.Equal(new[] { "PowerShell" }, asked);
        }

        [Fact]
        public async Task An_edit_that_does_not_say_why_is_sent_back_once()
        {
            var model = new ScriptedModel();
            model.ToolCall("Write", new JObject { ["file_path"] = "a.txt", ["content"] = "one" });
            model.ToolCall("Write", new JObject { ["file_path"] = "a.txt", ["content"] = "one", ["reason"] = "The file the test reads." });
            model.Text("ok");
            var (session, messages) = Start(model, "acceptEdits");
            await session.SendUserTextAsync("go");
            Turn(messages);
            Assert.Contains(model.Requests, r => r.ToString().Contains("say why in reason"));
            Assert.Equal("one", File.ReadAllText(Path.Combine(_folder, "a.txt")));
        }

        [Fact]
        public async Task A_turn_that_must_leave_its_findings_with_a_tool_is_reminded_once()
        {
            File.WriteAllText(Path.Combine(_folder, "c.txt"), "x");
            var model = new ScriptedModel();
            model.Text("Findings: line 9 is wrong.");
            model.ToolCall("Read", new JObject { ["file_path"] = "c.txt" });
            model.Text("Reported.");
            model.Text("never asked");
            var (session, messages) = Start(model, "default");
            session.RequiredTool = "Read";
            await session.SendUserTextAsync("review");
            Turn(messages);
            Assert.DoesNotContain("You have not called", model.Requests[0].ToString());
            Assert.Contains("You have not called Read", model.Requests[1].ToString());
            Assert.Equal(3, model.Requests.Count);
        }

        [Fact]
        public async Task Looking_around_long_after_the_tests_pass_is_reminded_once_that_they_pass()
        {
            var runTests = new AgentTool("mcp__visualstudio__runTests", "runTests", ToolKind.Execute, AgentTool.SchemaOf(),
                (i, c, ct) => Task.FromResult(new ToolResult("{\"total\":1,\"passed\":1,\"failed\":0,\"failures\":[]}")));
            var model = new ScriptedModel();
            model.ToolCall("mcp__visualstudio__runTests", new JObject());
            for (var n = 0; n < NativeAgentSession.PassedLooking; n++)
            {
                File.WriteAllText(Path.Combine(_folder, "f" + n + ".txt"), "x");
                model.ToolCall("Read", new JObject { ["file_path"] = "f" + n + ".txt" });
            }
            model.Text("Done: it passes.");
            var (session, messages) = Start(model, "bypassPermissions", extra: new[] { runTests });
            await session.SendUserTextAsync("fix the test");
            Turn(messages);
            var count = NativeAgentSession.PassedLooking;
            Assert.DoesNotContain("Your last build or test run passed", model.Requests[count].ToString());
            Assert.Contains("Your last build or test run passed", model.Requests[count + 1]["messages"].Last().ToString());
            Assert.Equal(count + 2, model.Requests.Count);
        }

        [Fact]
        public async Task Unattended_mode_asks_for_nothing_but_what_cannot_be_undone()
        {
            var model = new ScriptedModel();
            model.ToolCall("Write", new JObject { ["file_path"] = "b.txt", ["content"] = "two", ["reason"] = "Needed." });
            model.ToolCall("PowerShell", new JObject { ["command"] = "Get-ChildItem" });
            model.ToolCall("PowerShell", new JObject { ["command"] = "git reset --hard HEAD" });
            model.Text("ok");
            var (session, messages) = Start(model, "unattended");
            var asked = new List<string>();
            session.PermissionHandler = (request, ct) =>
            {
                asked.Add((string)request["input"]?["command"]);
                return Task.FromResult(Unattended.Decide((string)request["tool_name"], (JObject)request["input"]));
            };
            await session.SendUserTextAsync("go");
            Turn(messages);
            Assert.Equal("two", File.ReadAllText(Path.Combine(_folder, "b.txt")));
            Assert.Equal(new[] { "git reset --hard HEAD" }, asked);
        }

        [Fact]
        public async Task Plan_mode_offers_only_reading_until_the_plan_is_approved()
        {
            var model = new ScriptedModel();
            model.ToolCall("ExitPlanMode", new JObject { ["plan"] = "1. Do it" });
            model.Text("Carrying it out.");
            var (session, messages) = Start(model, "plan");
            session.PermissionHandler = (request, ct) => Task.FromResult(new PermissionDecision { Allow = true });
            await session.SendUserTextAsync("Plan the change");
            var turn = Turn(messages);

            var tools = model.Requests[0]["tools"].Select(t => (string)t["name"]).ToList();
            Assert.DoesNotContain("Edit", tools);
            Assert.Contains("ExitPlanMode", tools);
            Assert.Contains(turn, m => (string)m["subtype"] == "status" && (string)m["permissionMode"] == "default");
            Assert.Contains("Edit", model.Requests[1]["tools"].Select(t => (string)t["name"]));
        }

        [Fact]
        public async Task Commands_and_instructions_are_used()
        {
            Directory.CreateDirectory(Path.Combine(_folder, ".claude", "commands"));
            File.WriteAllText(Path.Combine(_folder, ".claude", "commands", "review.md"), "---\ndescription: Review a file\n---\nReview $ARGUMENTS carefully.");
            File.WriteAllText(Path.Combine(_folder, "CLAUDE.md"), "Always answer in haiku.");
            var model = new ScriptedModel();
            model.Text("ok");
            var (session, messages) = Start(model);

            var info = await session.InitializeAsync();
            Assert.Contains(info["commands"], c => (string)c["name"] == "review" && (string)c["description"] == "Review a file");

            await session.SendUserTextAsync("/context");
            var context = (string)Turn(messages).Last()["result"];
            Assert.Contains("tokens of context", context);
            Assert.Contains("Tool definitions (", context);
            Assert.Contains("Largest tool definitions:", context);
            Assert.Contains("Window: ", context);
            Assert.Empty(model.Requests);

            await session.SendUserTextAsync("/review Program.cs");
            Turn(messages);
            Assert.Equal("Review Program.cs carefully.", (string)model.Requests[0]["messages"][0]["content"][0]["text"]);
            Assert.Contains("Always answer in haiku.", (string)model.Requests[0]["system"]);
        }

        [Fact]
        public async Task Long_conversations_are_summarized()
        {
            var model = new ScriptedModel();
            model.Text(new string('a', 3000));
            model.Text("Summary: the user asked twice.");
            model.Text("second answer");
            var (session, messages) = Start(model, context: 2000);
            await session.SendUserTextAsync("first question");
            Turn(messages);
            await session.SendUserTextAsync("second question");
            var turn = Turn(messages);

            Assert.Contains(turn, m => (string)m["subtype"] == "compact_boundary");
            var last = model.Requests.Last();
            Assert.Single((JArray)last["messages"]);
            Assert.Contains("Summary: the user asked twice.", last["messages"][0].ToString());
            Assert.Contains("second question", last["messages"][0].ToString());
        }

        [Fact]
        public async Task A_long_turn_is_summarized_on_the_way_and_goes_on_with_the_request()
        {
            // One turn (nothing earlier to summarize) that reads more than fits the context: it used to fill it until it failed.
            for (var i = 0; i < 8; i++) File.WriteAllText(Path.Combine(_folder, $"part{i}.txt"), $"part {i}\n" + new string('x', 3000));
            var model = new ScriptedModel { Summary = "Summary: parts 0 to 4 read, nothing wrong in them." };
            for (var i = 0; i < 8; i++) model.ToolCall("Read", new JObject { ["file_path"] = $"part{i}.txt" });
            model.Text("All parts read");
            var (session, messages) = Start(model, context: 4000);
            await session.SendUserTextAsync("Read every part and tell me which one is wrong");
            var turn = Turn(messages);

            Assert.Equal("All parts read", (string)turn.Last()["result"]);
            Assert.Contains(turn, m => (string)m["subtype"] == "compact_boundary");
            var after = model.Requests.Where(r => r["tools"] != null).Last();
            var first = (JObject)after["messages"][0];
            Assert.Equal("user", (string)first["role"]);
            Assert.Contains("Summary: parts 0 to 4 read", first.ToString());
            Assert.Contains("Read every part and tell me which one is wrong", first.ToString());   // the request is not lost
            Assert.Equal("assistant", (string)after["messages"][1]["role"]);                       // a call stays with its result
            Assert.True(after.ToString(Formatting.None).Length / 4 < 4000);
        }

        [Fact]
        public async Task When_the_server_says_the_conversation_does_not_fit_it_is_summarized_and_sent_again()
        {
            File.WriteAllText(Path.Combine(_folder, "note.txt"), "OWL");
            var model = new ScriptedModel { Summary = "Summary: the agent read note.txt." };
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" });
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt", ["offset"] = 1 });
            model.Text("OWL");
            var overflow = new OverflowOnce(model, after: 2);
            var (session, messages) = Start(model, handler: overflow);
            await session.SendUserTextAsync("word?");
            var turn = Turn(messages);

            Assert.Equal("OWL", (string)turn.Last()["result"]);
            Assert.False((bool)turn.Last()["is_error"]);
            Assert.Contains(turn, m => (string)m["subtype"] == "compact_boundary");
        }

        [Fact]
        public async Task A_turn_that_ends_with_the_work_half_done_is_sent_back_to_work()
        {
            File.WriteAllText(Path.Combine(_folder, "note.txt"), "OWL");
            var model = new ScriptedModel();
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" });
            model.Text("I read the file. Next I will fix the test.");
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt", ["offset"] = 1 });
            model.Text("Fixed: the test passes.");
            model.Checks.Enqueue("NOT DONE: the test is not fixed yet; edit the code and run the test.");
            model.Checks.Enqueue("DONE");
            var (session, messages) = Start(model, checkDone: true);
            await session.SendUserTextAsync("Fix the test");
            var turn = Turn(messages);

            Assert.Equal("Fixed: the test passes.", (string)turn.Last()["result"]);
            var nudge = model.Requests.Where(r => r["tools"] != null).ElementAt(2)["messages"].Last().ToString();
            Assert.Contains("not finished yet: the test is not fixed yet", nudge);
        }

        [Fact]
        public async Task The_answers_say_the_context_window_of_the_model_for_the_meter()
        {
            var model = new ScriptedModel();
            model.Text("hi");
            var (session, messages) = Start(model, context: 8000);
            await session.SendUserTextAsync("hello");
            var turn = Turn(messages);

            // Before the turn ends: the panel measured against Claude's 200k until the result came.
            Assert.Equal(8000, (int)turn.First(m => (string)m["type"] == "assistant")["context_window"]);
        }

        [Fact]
        public async Task The_meter_counts_the_whole_conversation()
        {
            var model = new ScriptedModel();
            model.Text("hi");
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("hello");
            var answer = Turn(messages).First(m => (string)m["type"] == "assistant");

            // The instructions and the tools alone take more than a thousand tokens.
            Assert.True((int)answer["context_tokens"] > 1000, answer["context_tokens"].ToString());
            // A remote server that does not say its window: a company or cloud model, not a local one's 64k.
            Assert.Equal(128000, (int)answer["context_window"]);
        }

        [Fact]
        public async Task The_meter_follows_what_the_server_counts()
        {
            async Task<int> UsedAsync(int charsPerToken)
            {
                var model = new ScriptedModel { CharsPerToken = charsPerToken };
                model.Text("one");
                model.Text("two");
                var (session, messages) = Start(model);
                await session.SendUserTextAsync("hello");
                Turn(messages);
                // The second answer is measured with what the server counted for the first request.
                await session.SendUserTextAsync("again");
                return (int)Turn(messages).First(m => (string)m["type"] == "assistant")["context_tokens"];
            }
            var dense = await UsedAsync(4);
            var light = await UsedAsync(8);
            Assert.InRange(light * 2, dense * 9 / 10, dense * 11 / 10);
        }

        [Theory]
        [InlineData("mcp__visualstudio__searchCode", "mcp__visualstudio__searchCode")]
        [InlineData("searchCode", "mcp__visualstudio__searchCode")]
        [InlineData("SearchCode", "mcp__visualstudio__searchCode")]
        [InlineData("functions.searchCode", "mcp__visualstudio__searchCode")]
        [InlineData("visualstudio.searchCode", "mcp__visualstudio__searchCode")]
        [InlineData("functions.Read", "Read")]
        [InlineData("read", "Read")]
        [InlineData("mcp__other__Read", "Read")]
        [InlineData("runTest", null)]
        [InlineData("open", null)]
        [InlineData("", null)]
        public void A_tool_called_by_its_short_name_is_found(string called, string tool) =>
            Assert.Equal(tool, NativeAgentSession.ResolveToolName(called,
                new[] { "Read", "Grep", "mcp__visualstudio__searchCode", "mcp__visualstudio__runTests", "mcp__visualstudio__openFile", "mcp__git__open", "mcp__web__open" }));

        [Fact]
        public async Task A_tool_called_without_its_prefix_runs()
        {
            var searched = new List<string>();
            var searchCode = new AgentTool("mcp__visualstudio__searchCode", "searchCode", ToolKind.Read, AgentTool.SchemaOf("query:string!"),
                (i, c, ct) => { searched.Add((string)i["query"]); return Task.FromResult(new ToolResult("Engine.cpp:12 execInternal")); });
            var model = new ScriptedModel();
            model.ToolCall("searchCode", new JObject { ["query"] = "execInternal" });
            model.Text("found");
            var (session, messages) = Start(model, extra: new[] { searchCode });
            await session.SendUserTextAsync("where is execInternal?");
            Turn(messages);
            Assert.Equal(new[] { "execInternal" }, searched);
        }

        [Fact]
        public async Task The_window_set_for_the_provider_is_used()
        {
            var model = new ScriptedModel();
            model.Text("hi");
            var (session, messages) = Start(model, providerContext: 200000);
            await session.SendUserTextAsync("hello");
            Assert.Equal(200000, (int)Turn(messages).First(m => (string)m["type"] == "assistant")["context_window"]);
        }

        [Fact]
        public async Task An_openai_server_that_lists_its_window_is_believed()
        {
            var model = new ScriptedModel { OpenAI = true, Models = JObject.Parse("{'data':[{'id':'other','max_model_len':4096},{'id':'test-model','max_model_len':32768}]}") };
            model.Text("hi");
            var (session, messages) = Start(model, kind: ProviderKind.OpenAICompatible);
            await session.SendUserTextAsync("hello");
            Assert.Equal(32768, (int)Turn(messages).First(m => (string)m["type"] == "assistant")["context_window"]);
        }

        [Theory]
        [InlineData("{'data':[{'id':'m','loaded_context_length':30208,'max_context_length':262144}]}", 30208)]
        [InlineData("{'data':[{'id':'m','context_length':200000}]}", 200000)]
        [InlineData("{'data':[{'id':'m','top_provider':{'context_length':131072}}]}", 131072)]
        [InlineData("{'data':[{'id':'M','context_window':8192}]}", 8192)]
        [InlineData("{'data':[{'id':'m','owned_by':'me'}]}", 0)]
        [InlineData("{'data':[{'id':'x','context_length':1000}]}", 0)]
        public void The_window_comes_from_the_field_each_server_uses(string models, int window) =>
            Assert.Equal(window, ModelClient.ContextOf(JObject.Parse(models), "m"));

        [Fact]
        public async Task A_question_answered_without_tools_is_not_checked()
        {
            var model = new ScriptedModel();
            model.Text("42");
            model.Checks.Enqueue("NOT DONE: never asked");
            var (session, messages) = Start(model, checkDone: true);
            await session.SendUserTextAsync("What is 6 x 7?");
            Assert.Equal("42", (string)Turn(messages).Last()["result"]);
            Assert.Single(model.Requests);
        }

        [Fact]
        public async Task A_tool_that_fails_says_how_to_get_the_same_in_another_way()
        {
            var runTests = new AgentTool("mcp__visualstudio__runTests", "runTests", ToolKind.Execute, AgentTool.SchemaOf(),
                (i, c, ct) => throw new InvalidOperationException("Test Explorer is not available"));
            var model = new ScriptedModel();
            model.ToolCall("mcp__visualstudio__runTests", new JObject());
            model.Text("ok");
            var (session, messages) = Start(model, "bypassPermissions", extra: new[] { runTests });
            await session.SendUserTextAsync("Run the tests");
            Turn(messages);

            var result = model.Requests[1]["messages"].Last().ToString();
            Assert.Contains("Test Explorer is not available", result);
            Assert.Contains("If it keeps failing, get the same in another way", result);
            Assert.Contains("dotnet test", result);
        }

        [Fact]
        public async Task A_huge_tool_output_keeps_its_start_and_end()
        {
            var dump = new AgentTool("mcp__visualstudio__readOutput", "readOutput", ToolKind.Read, AgentTool.SchemaOf(),
                (i, c, ct) => Task.FromResult(new ToolResult("FIRST " + new string('y', 50000) + " LAST")));
            var model = new ScriptedModel();
            model.ToolCall("mcp__visualstudio__readOutput", new JObject());
            model.Text("ok");
            var (session, messages) = Start(model, context: 8000, extra: new[] { dump });
            await session.SendUserTextAsync("What does the output say?");
            Turn(messages);

            var result = (string)model.Requests[1]["messages"].Last()["content"][0]["content"];
            Assert.StartsWith("FIRST", result);
            Assert.EndsWith("LAST", result);
            Assert.Contains("characters left out", result);
            Assert.True(result.Length < 9000);
        }

        /// <summary>Answers "context length exceeded" to one request, then lets the script answer.</summary>
        private sealed class OverflowOnce : DelegatingHandler
        {
            private int _left;
            public OverflowOnce(HttpMessageHandler inner, int after) : base(inner) => _left = after;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Interlocked.Decrement(ref _left) == 0)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"error\":{\"message\":\"The number of tokens to keep from the initial prompt is greater than the context length\"}}", Encoding.UTF8, "application/json"),
                    });
                return base.SendAsync(request, cancellationToken);
            }
        }

        [Fact]
        public async Task OpenAI_servers_work_through_the_translator()
        {
            File.WriteAllText(Path.Combine(_folder, "note.txt"), "OWL");
            var model = new ScriptedModel { OpenAI = true };
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" });
            model.Text("OWL");
            var (session, messages) = Start(model, kind: ProviderKind.OpenAICompatible);
            await session.SendUserTextAsync("word?");
            var turn = Turn(messages);
            Assert.Equal("OWL", (string)turn.Last()["result"]);
            Assert.Equal("http://model.test/v1/chat/completions", model.Urls[0]);
            Assert.Equal("tool", (string)model.Requests[1]["messages"].Last(m => (string)m["role"] == "tool")["role"]);
        }

        [Fact]
        public async Task Editor_requests_call_the_model_directly()
        {
            var model = new ScriptedModel();
            model.Text("```cs\nreturn 42;\n```");
            using (var completer = new NativeCompleter(new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "m" }, "Complete code.", model))
            {
                var partials = new List<string>();
                var answer = await completer.CompleteAsync("int F() { <CURSOR/> }", CancellationToken.None, partial: partials.Add);
                Assert.Equal("return 42;", answer);
                Assert.NotEmpty(partials);
                Assert.Equal("Complete code.", (string)model.Requests[0]["system"]);
                Assert.False(model.Requests[0].ContainsKey("tools"));
            }
        }

        [Fact]
        public void Glob_patterns_match_like_Claude_Code()
        {
            Assert.Matches(BuiltinTools.GlobRegex("**/*.cs"), "src/App/Program.cs");
            Assert.Matches(BuiltinTools.GlobRegex("*.cs"), "Program.cs");
            Assert.Matches(BuiltinTools.GlobRegex("*.cs"), "deep/Program.cs");
            Assert.DoesNotMatch(BuiltinTools.GlobRegex("src/*.cs"), "src/a/b.cs");
            Assert.Matches(BuiltinTools.GlobRegex("**/*.{cs,vb}"), "x/y.vb");
        }

        [Fact]
        public async Task An_unexpected_error_ends_the_turn_with_a_message_not_in_silence()
        {
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                Home = _home,
                Handler = new FailingModel(),
                Tools = BuiltinTools.All(),
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();

            await session.SendUserTextAsync("Fix all the tests");
            var result = Turn(messages).Last();

            Assert.True((bool)result["is_error"]);
            Assert.Contains("unexpected failure", (string)result["result"]);
            Assert.Contains("continue", (string)result["result"]);
        }

        private sealed class FailingModel : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new ArgumentException("unexpected failure");
        }

        /// <summary>Answers each request with the next scripted reply, as Anthropic or OpenAI SSE.</summary>
        internal sealed class ScriptedModel : HttpMessageHandler
        {
            private readonly Queue<JObject> _replies = new Queue<JObject>();
            public List<JObject> Requests { get; } = new List<JObject>();
            public List<string> Urls { get; } = new List<string>();
            public bool OpenAI { get; set; }
            /// <summary>When set, the requests to summarize the conversation get this answer (out of the script).</summary>
            public string Summary { get; set; }
            /// <summary>Answers to the requests that check whether the work is done (out of the script); DONE when empty.</summary>
            public Queue<string> Checks { get; } = new Queue<string>();

            public void Text(string text) => _replies.Enqueue(new JObject { ["text"] = text });
            public void ToolCall(string name, JObject input) => _replies.Enqueue(new JObject { ["tool"] = name, ["input"] = input });

            /// <summary>How many characters of a request the server counts as a token.</summary>
            public int CharsPerToken { get; set; } = 4;
            /// <summary>The list of models the server gives (GET …/models), or none.</summary>
            public JObject Models { get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get)
                    return Models != null && request.RequestUri.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Models.ToString(), Encoding.UTF8, "application/json") }
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                lock (Requests)
                {
                    Urls.Add(request.RequestUri.ToString());
                }
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                JObject reply;
                lock (Requests)
                {
                    Requests.Add(body);
                    var system = body["system"]?.ToString() ?? "";
                    if (Summary != null && system.StartsWith("You summarize a conversation", StringComparison.Ordinal)) reply = new JObject { ["text"] = Summary };
                    else if (system.StartsWith("You check whether", StringComparison.Ordinal)) reply = new JObject { ["text"] = Checks.Count > 0 ? Checks.Dequeue() : "DONE" };
                    else reply = _replies.Count > 0 ? _replies.Dequeue() : new JObject { ["text"] = "(script ended)" };
                }
                // A server counts about a token for every four characters of the request.
                var sse = OpenAI ? OpenAISse(reply) : AnthropicSse(reply, body.ToString(Formatting.None).Length / CharsPerToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }

            private static string Event(JObject data) => "event: " + data["type"] + "\ndata: " + data.ToString(Formatting.None) + "\n\n";

            private static string AnthropicSse(JObject reply, int input = 10)
            {
                var sse = new StringBuilder();
                sse.Append(Event(new JObject { ["type"] = "message_start", ["message"] = new JObject { ["id"] = "msg_" + Guid.NewGuid().ToString("N"), ["usage"] = new JObject { ["input_tokens"] = input } } }));
                if (reply["tool"] != null)
                {
                    sse.Append(Event(new JObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JObject { ["type"] = "tool_use", ["id"] = "toolu_" + Guid.NewGuid().ToString("N"), ["name"] = reply["tool"], ["input"] = new JObject() } }));
                    sse.Append(Event(new JObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JObject { ["type"] = "input_json_delta", ["partial_json"] = reply["input"].ToString(Formatting.None) } }));
                }
                else
                {
                    sse.Append(Event(new JObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JObject { ["type"] = "text", ["text"] = "" } }));
                    sse.Append(Event(new JObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JObject { ["type"] = "text_delta", ["text"] = reply["text"] } }));
                }
                sse.Append(Event(new JObject { ["type"] = "content_block_stop", ["index"] = 0 }));
                sse.Append(Event(new JObject { ["type"] = "message_delta", ["delta"] = new JObject { ["stop_reason"] = reply["tool"] != null ? "tool_use" : "end_turn" }, ["usage"] = new JObject { ["output_tokens"] = 5 } }));
                sse.Append(Event(new JObject { ["type"] = "message_stop" }));
                return sse.ToString();
            }

            private static string OpenAISse(JObject reply)
            {
                var delta = reply["tool"] != null
                    ? new JObject { ["tool_calls"] = new JArray(new JObject { ["index"] = 0, ["id"] = "call_1", ["function"] = new JObject { ["name"] = reply["tool"], ["arguments"] = reply["input"].ToString(Formatting.None) } }) }
                    : new JObject { ["content"] = reply["text"] };
                return "data: " + new JObject { ["choices"] = new JArray(new JObject { ["delta"] = delta }) }.ToString(Formatting.None) + "\n\n" +
                       "data: " + new JObject { ["choices"] = new JArray(new JObject { ["delta"] = new JObject(), ["finish_reason"] = reply["tool"] != null ? "tool_calls" : "stop" }) }.ToString(Formatting.None) + "\n\n" +
                       "data: [DONE]\n\n";
            }
        }
    }
}
