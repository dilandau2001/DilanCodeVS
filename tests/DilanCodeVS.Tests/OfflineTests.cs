using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace DilanCodeVS.Tests
{
    /// <summary>
    /// With a local model everything must work without internet. A fake proxy records every outbound connection the CLI
    /// attempts and refuses it, as if there were no network; only localhost stays reachable.
    /// </summary>
    [Collection("provider")]
    public class OfflineTests
    {
        private static readonly string Model = Environment.GetEnvironmentVariable("CLAUDE_VS_LMSTUDIO");
        private readonly ITestOutputHelper _output;
        public OfflineTests(ITestOutputHelper output) => _output = output;

        /// <summary>Needs LM Studio (CLAUDE_VS_LMSTUDIO=model).</summary>
        [Fact]
        public async Task Local_model_works_with_no_internet_and_contacts_nobody_else()
        {
            if (string.IsNullOrEmpty(Model)) return;
            // A small model sometimes answers without using the tool: up to three attempts.
            for (var attempt = 1; ; attempt++)
            {
                var (result, attempts) = await RunAsync(
                    new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = Model },
                    "Read note.txt with the Read tool and reply with only the code word.", TimeSpan.FromMinutes(5));
                Assert.False((bool)result["is_error"], (string)result["result"]);
                Assert.Empty(attempts);
                if (((string)result["result"]).ToUpperInvariant().Contains("LIGHTHOUSE")) return;
                Assert.True(attempt < 3, "The model never read the file: " + result["result"]);
            }
        }

        /// <summary>
        /// Control: with Claude the CLI does go out through the proxy (and is refused, so it never calls the model).
        /// It shows that the proxy sees the connections and that the previous test does not pass by chance.
        /// </summary>
        [Fact]
        public async Task The_fake_proxy_sees_the_traffic_of_the_Claude_provider()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE") != "1") return;
            var (_, attempts) = await RunAsync(new ProviderSettings(), "hello", TimeSpan.FromSeconds(60));
            Assert.Contains(attempts, a => a.Contains("anthropic.com"));
        }

        /// <summary>
        /// Company computer: there is a proxy in HTTPS_PROXY that does not know the model server (not even
        /// localhost). The plugin must go straight to the server; also through the OpenAI bridge.
        /// </summary>
        [Fact]
        public async Task Company_proxy_is_bypassed_for_the_model_server()
        {
            if (string.IsNullOrEmpty(Model)) return;
            var anthropic = await RunAsync(
                new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = Model },
                "Read note.txt with the Read tool and reply with only the code word.", TimeSpan.FromMinutes(5), "intranet.example");
            Assert.False((bool)anthropic.result["is_error"], (string)anthropic.result["result"]);
            Assert.Empty(anthropic.attempts);

            var settings = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://localhost:1234/v1", Model = Model };
            using (var bridge = new OpenAIBridge(() => settings))
            {
                bridge.Start();
                ModelProvider.Bridge = () => (bridge.Url, bridge.Token);
                try
                {
                    var openai = await RunAsync(settings, "Read note.txt with the Read tool and reply with only the code word.", TimeSpan.FromMinutes(5), "intranet.example");
                    // What matters here is reaching the server without going through the proxy, not what the model answers.
                    Assert.False((bool)openai.result["is_error"], (string)openai.result["result"]);
                    Assert.Empty(openai.attempts);
                }
                finally { ModelProvider.Bridge = null; }
            }
        }

        private async Task<(JObject result, List<string> attempts)> RunAsync(ProviderSettings provider, string prompt, TimeSpan wait, string noProxy = "localhost,127.0.0.1")
        {
            var executable = ClaudeLocator.Find() ?? throw new InvalidOperationException("claude.exe not found");
            var attempts = new ConcurrentBag<string>();
            var proxy = new TcpListener(IPAddress.Loopback, 0);
            proxy.Start();
            var port = ((IPEndPoint)proxy.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await proxy.AcceptTcpClientAsync(); }
                    catch (Exception) { return; }
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var buffer = new byte[8192];
                        var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                        attempts.Add(Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0]);
                        var refuse = Encoding.ASCII.GetBytes("HTTP/1.1 502 No internet\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(refuse, 0, refuse.Length);
                    }
                }
            });

            var saved = new Dictionary<string, string>();
            void Set(string name, string value)
            {
                saved[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }
            foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" }) Set(name, "http://127.0.0.1:" + port);
            Set("NO_PROXY", noProxy);
            Set("no_proxy", noProxy);

            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "offline-" + Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(folder, "note.txt"), "The code word is LIGHTHOUSE.");
            var previous = ModelProvider.Current;
            ModelProvider.Current = provider;
            ModelProvider.PrepareConfigDirectory(DilanCodeVS.Core.Ide.IdeServer.ClaudeHome);
            var messages = new BlockingCollection<JObject>();
            JObject result = null;
            try
            {
                using (var session = new ClaudeSession(new ClaudeSessionOptions { ExecutablePath = executable, WorkingDirectory = folder, PermissionMode = "acceptEdits" }))
                {
                    session.PermissionHandler = (r, ct) => Task.FromResult(new PermissionDecision { Allow = true });
                    session.MessageReceived += messages.Add;
                    session.Start();
                    await session.InitializeAsync();
                    await session.SendUserTextAsync(prompt);
                    try
                    {
                        using (var timeout = new CancellationTokenSource(wait))
                            foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                                {
                                if ((string)message["type"] == "assistant") foreach (var block in message["message"]["content"]) _output.WriteLine("block: " + block["type"] + " " + (block["name"] ?? block["text"]));
                                if ((string)message["type"] == "result") { result = message; break; }
                            }
                    }
                    catch (OperationCanceledException) { }
                    // What the CLI does in the background after the turn also counts.
                    await Task.Delay(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                ModelProvider.Current = previous;
                foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
                proxy.Stop();
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }

            var list = attempts.Distinct().ToList();
            foreach (var attempt in list) _output.WriteLine("outbound: " + attempt);
            _output.WriteLine("result: " + result?["result"]);
            return (result, list);
        }
    }
}

