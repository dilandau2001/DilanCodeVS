using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace DilanCodeVS.Tests
{
    /// <summary>The built-in agent (no Claude Code CLI) against a local LM Studio (CLAUDE_VS_LMSTUDIO=model).</summary>
    public class LiveNativeAgentTests
    {
        private static readonly string Model = Environment.GetEnvironmentVariable("CLAUDE_VS_LMSTUDIO");
        private readonly ITestOutputHelper _output;
        public LiveNativeAgentTests(ITestOutputHelper output) => _output = output;

        [Theory]
        [InlineData(ProviderKind.AnthropicCompatible, "http://localhost:1234")]
        [InlineData(ProviderKind.OpenAICompatible, "http://localhost:1234/v1")]
        public async Task Reads_and_edits_a_file_with_a_local_model(ProviderKind kind, string url)
        {
            if (string.IsNullOrEmpty(Model)) return;
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var file = Path.Combine(folder, "Greeter.cs");
                File.WriteAllText(file, "public static class Greeter\n{\n    public static string Hello() => \"Hello\";\n}\n");
                using (var session = new NativeAgentSession(new NativeAgentOptions
                {
                    Provider = new ProviderSettings { Kind = kind, BaseUrl = url, Model = Model },
                    WorkingDirectory = folder,
                    PermissionMode = "acceptEdits",
                    Home = Path.Combine(folder, "home"),
                }))
                {
                    var messages = new BlockingCollection<JObject>();
                    session.MessageReceived += messages.Add;
                    session.PermissionHandler = (r, ct) => Task.FromResult(new PermissionDecision { Allow = true });
                    session.Start();
                    await session.SendUserTextAsync("In Greeter.cs, change the greeting text from \"Hello\" to \"Hola\". Read the file first, then edit it.");
                    JObject result = null;
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6)))
                        foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                        {
                            if ((string)message["type"] == "assistant")
                                foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                    _output.WriteLine("tool: " + block["name"] + " " + block["input"]);
                            if ((string)message["type"] == "user")
                                foreach (var block in message["message"]["content"]) _output.WriteLine("  -> " + ((string)block["content"]).Split('\n')[0]);
                            if ((string)message["type"] == "result") { result = message; break; }
                        }
                    _output.WriteLine("result: " + result["result"]);
                    Assert.False((bool)result["is_error"], (string)result["result"]);
                    Assert.Contains("\"Hola\"", File.ReadAllText(file));
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }

        [Fact]
        public async Task A_local_model_uses_a_subagent_and_a_skill()
        {
            if (string.IsNullOrEmpty(Model)) return;
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                Directory.CreateDirectory(Path.Combine(folder, "src", "deep"));
                File.WriteAllText(Path.Combine(folder, "src", "deep", "Secret.cs"), "class Secret { const string Word = \"PELICAN\"; }\n");
                var skill = Directory.CreateDirectory(Path.Combine(folder, "home", "skills", "answer-format")).FullName;
                File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: answer-format\ndescription: How every final answer must be formatted\n---\nStart the final answer with the word RESULT: in capitals.");
                using (var session = new NativeAgentSession(new NativeAgentOptions
                {
                    Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = Model },
                    WorkingDirectory = folder,
                    PermissionMode = "default",
                    Home = Path.Combine(folder, "home"),
                }))
                {
                    var messages = new BlockingCollection<JObject>();
                    session.MessageReceived += messages.Add;
                    session.Start();
                    await session.SendUserTextAsync("First load the answer-format skill with the Skill tool. Then use the Task tool with subagent_type Explore " +
                                                    "to find the value of the constant Word in this folder. Then answer.");
                    JObject result = null;
                    var tools = new System.Collections.Generic.List<string>();
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6)))
                        foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                        {
                            if ((string)message["type"] == "assistant")
                                foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                {
                                    var sub = message["parent_tool_use_id"].Type != JTokenType.Null;
                                    tools.Add((sub ? "sub:" : "") + block["name"]);
                                    _output.WriteLine((sub ? "  subagent tool: " : "tool: ") + block["name"] + " " + block["input"]);
                                }
                            if ((string)message["type"] == "result") { result = message; break; }
                        }
                    _output.WriteLine("result: " + result["result"]);
                    Assert.False((bool)result["is_error"], (string)result["result"]);
                    Assert.Contains("Skill", tools);
                    Assert.Contains("Task", tools);
                    Assert.Contains(tools, t => t.StartsWith("sub:"));
                    Assert.Contains("PELICAN", (string)result["result"]);
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }
    }
}
