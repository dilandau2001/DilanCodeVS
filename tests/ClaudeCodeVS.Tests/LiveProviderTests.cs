using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Cli;
using ClaudeCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace ClaudeCodeVS.Tests
{
    /// <summary>
    /// Contra un LM Studio local (CLAUDE_VS_LMSTUDIO=modelo). No usa la cuenta de Claude: el CLI recibe la
    /// dirección y el token del servidor local.
    /// </summary>
    [Collection("provider")]
    public class LiveProviderTests
    {
        private static readonly string Model = Environment.GetEnvironmentVariable("CLAUDE_VS_LMSTUDIO");
        private readonly ITestOutputHelper _output;

        public LiveProviderTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public Task Claude_Code_works_against_LM_Studio_with_the_Anthropic_API() =>
            RunAsync(new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = Model }, null);

        [Fact]
        public async Task Claude_Code_works_through_the_OpenAI_bridge()
        {
            var settings = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://localhost:1234/v1", Model = Model };
            using (var bridge = new OpenAIBridge(() => settings) { Log = m => _output.WriteLine("bridge: " + m) })
            {
                bridge.Start();
                await RunAsync(settings, bridge);
            }
        }

        private async Task RunAsync(ProviderSettings settings, OpenAIBridge bridge)
        {
            if (string.IsNullOrEmpty(Model)) return;
            var executable = ClaudeLocator.Find() ?? throw new InvalidOperationException("claude.exe not found");
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "provider-live-" + Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(folder, "secret.txt"), "The code word is PELICAN.");
            var previous = ModelProvider.Current;
            ModelProvider.Current = settings;
            ModelProvider.PrepareConfigDirectory(ClaudeCodeVS.Core.Ide.IdeServer.ClaudeHome);
            ModelProvider.Bridge = bridge == null ? null : (Func<(string, string)>)(() => (bridge.Url, bridge.Token));
            var messages = new BlockingCollection<JObject>();
            try
            {
                using (var session = new ClaudeSession(new ClaudeSessionOptions { ExecutablePath = executable, WorkingDirectory = folder, PermissionMode = "acceptEdits" }))
                {
                    session.PermissionHandler = (request, ct) => Task.FromResult(new PermissionDecision { Allow = true });
                    session.MessageReceived += messages.Add;
                    session.Start();
                    var info = await session.InitializeAsync();
                    _output.WriteLine("account: " + info["account"]);
                    await session.SendUserTextAsync("Use the Read tool to read secret.txt, then reply with only the code word.");

                    JObject result = null;
                    var tools = 0;
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6)))
                        foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                        {
                            if ((string)message["type"] == "assistant")
                                foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                {
                                    tools++;
                                    _output.WriteLine("tool: " + block["name"] + " " + block["input"]);
                                }
                            if ((string)message["type"] == "system" && (string)message["subtype"] == "init") _output.WriteLine("model: " + message["model"]);
                            if ((string)message["type"] != "result") continue;
                            result = message;
                            break;
                        }
                    _output.WriteLine("result: " + result);
                    Assert.False((bool)result["is_error"], (string)result["result"]);
                    Assert.True(tools > 0);
                    Assert.Contains("PELICAN", ((string)result["result"]).ToUpperInvariant());
                }
            }
            finally
            {
                ModelProvider.Current = previous;
                ModelProvider.Bridge = null;
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }
    }
}
