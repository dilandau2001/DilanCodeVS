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
using ClaudeCodeVS.Core.Cli;
using ClaudeCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace ClaudeCodeVS.Tests
{
    /// <summary>
    /// Con un modelo local todo debe funcionar sin internet. Un proxy falso apunta cada conexión que el CLI
    /// intenta hacia fuera y la rechaza, como si no hubiera red; solo localhost queda accesible.
    /// </summary>
    [Collection("provider")]
    public class OfflineTests
    {
        private static readonly string Model = Environment.GetEnvironmentVariable("CLAUDE_VS_LMSTUDIO");
        private readonly ITestOutputHelper _output;
        public OfflineTests(ITestOutputHelper output) => _output = output;

        /// <summary>Necesita LM Studio (CLAUDE_VS_LMSTUDIO=modelo).</summary>
        [Fact]
        public async Task Local_model_works_with_no_internet_and_contacts_nobody_else()
        {
            if (string.IsNullOrEmpty(Model)) return;
            // Un modelo pequeño a veces contesta sin usar la herramienta: hasta tres intentos.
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
        /// Control: con Claude el CLI sí sale por el proxy (y se le rechaza, así que no llega a llamar al modelo).
        /// Demuestra que el proxy ve las conexiones y que la prueba anterior no pasa por casualidad.
        /// </summary>
        [Fact]
        public async Task The_fake_proxy_sees_the_traffic_of_the_Claude_provider()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE") != "1") return;
            var (_, attempts) = await RunAsync(new ProviderSettings(), "hello", TimeSpan.FromSeconds(60));
            Assert.Contains(attempts, a => a.Contains("anthropic.com"));
        }

        /// <summary>
        /// Equipo de empresa: hay un proxy en HTTPS_PROXY que no conoce el servidor del modelo (ni siquiera
        /// localhost). El plugin debe ir directo al servidor; también por el puente de OpenAI.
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
                    // Aquí importa que llegue al servidor sin pasar por el proxy, no lo que conteste el modelo.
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
            ModelProvider.PrepareConfigDirectory(ClaudeCodeVS.Core.Ide.IdeServer.ClaudeHome);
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
                    // Lo que el CLI hace en segundo plano después del turno también cuenta.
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

