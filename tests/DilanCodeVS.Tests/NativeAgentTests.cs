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
            ProviderKind kind = ProviderKind.AnthropicCompatible, int context = 0, string resume = null)
        {
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = kind, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                PermissionMode = mode,
                Home = _home,
                Handler = model,
                ContextWindow = context,
                ResumeSessionId = resume,
                Tools = BuiltinTools.All(),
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
            model.ToolCall("Edit", new JObject { ["file_path"] = file, ["old_string"] = "x = 1", ["new_string"] = "x = 2" });
            model.Text("Done.");
            model.ToolCall("Edit", new JObject { ["file_path"] = file, ["old_string"] = "x = 2", ["new_string"] = "x = 3" });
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
            model.ToolCall("Write", new JObject { ["file_path"] = "new.txt", ["content"] = "hello" });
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
            Assert.Contains("tokens of context", (string)Turn(messages).Last()["result"]);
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

        /// <summary>Answers each request with the next scripted reply, as Anthropic or OpenAI SSE.</summary>
        internal sealed class ScriptedModel : HttpMessageHandler
        {
            private readonly Queue<JObject> _replies = new Queue<JObject>();
            public List<JObject> Requests { get; } = new List<JObject>();
            public List<string> Urls { get; } = new List<string>();
            public bool OpenAI { get; set; }

            public void Text(string text) => _replies.Enqueue(new JObject { ["text"] = text });
            public void ToolCall(string name, JObject input) => _replies.Enqueue(new JObject { ["tool"] = name, ["input"] = input });

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (Requests)
                {
                    Urls.Add(request.RequestUri.ToString());
                }
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                JObject reply;
                lock (Requests)
                {
                    Requests.Add(body);
                    reply = _replies.Count > 0 ? _replies.Dequeue() : new JObject { ["text"] = "(script ended)" };
                }
                var sse = OpenAI ? OpenAISse(reply) : AnthropicSse(reply);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }

            private static string Event(JObject data) => "event: " + data["type"] + "\ndata: " + data.ToString(Formatting.None) + "\n\n";

            private static string AnthropicSse(JObject reply)
            {
                var sse = new StringBuilder();
                sse.Append(Event(new JObject { ["type"] = "message_start", ["message"] = new JObject { ["id"] = "msg_" + Guid.NewGuid().ToString("N"), ["usage"] = new JObject { ["input_tokens"] = 10 } } }));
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
