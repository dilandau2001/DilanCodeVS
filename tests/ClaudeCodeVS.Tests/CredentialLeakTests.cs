using System;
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
    /// Con otro proveedor, el CLI no debe enviar la sesión de la cuenta de Claude. Un servidor falso apunta las
    /// cabeceras que recibe y contesta 401, así que no llega a haber ninguna llamada a un modelo.
    /// </summary>
    [Collection("provider")]
    public class CredentialLeakTests
    {
        private static string IdeServerHome() => ClaudeCodeVS.Core.Ide.IdeServer.ClaudeHome;

        private readonly ITestOutputHelper _output;
        public CredentialLeakTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public async Task Other_providers_never_receive_the_Claude_account_token()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE") != "1") return;
            var executable = ClaudeLocator.Find() ?? throw new InvalidOperationException("claude.exe not found");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var seen = new List<string>();
            var serving = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch (Exception) { return; }
                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var buffer = new byte[65536];
                        var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                        var head = Encoding.ASCII.GetString(buffer, 0, read).Split(new[] { "\r\n\r\n" }, StringSplitOptions.None)[0];
                        lock (seen) seen.AddRange(head.Split(new[] { "\r\n" }, StringSplitOptions.None)
                            .Where(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("x-api-key:", StringComparison.OrdinalIgnoreCase)));
                        var body = Encoding.UTF8.GetBytes("{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"test\"}}");
                        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(response, 0, response.Length);
                        await stream.WriteAsync(body, 0, body.Length);
                    }
                }
            });

            var previous = ModelProvider.Current;
            ModelProvider.Current = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://127.0.0.1:" + port, Model = "test-model", ApiKey = "provider-key-123" };
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "leak-" + Guid.NewGuid().ToString("N"))).FullName;
            var config = ModelProvider.ConfigDirectory;
            ModelProvider.ConfigDirectory = Path.Combine(folder, "config");
            ModelProvider.PrepareConfigDirectory(IdeServerHome());
            try
            {
                using (var session = new ClaudeSession(new ClaudeSessionOptions { ExecutablePath = executable, WorkingDirectory = folder }))
                {
                    var done = new TaskCompletionSource<bool>();
                    session.MessageReceived += m => { if ((string)m["type"] == "result") done.TrySetResult(true); };
                    session.Exited += (c, e) => done.TrySetResult(false);
                    session.Start();
                    await session.InitializeAsync();
                    await session.SendUserTextAsync("hello");
                    await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(90)));
                }
            }
            finally
            {
                ModelProvider.Current = previous;
                ModelProvider.ConfigDirectory = config;
                listener.Stop();
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }

            lock (seen)
            {
                var kinds = seen.Select(h => h.Split(':')[0] + ": " + (h.Contains("sk-ant-") ? "CLAUDE ACCOUNT TOKEN" : h.Contains("provider-key-123") ? "provider key" : "other")).Distinct().ToList();
                foreach (var kind in kinds) _output.WriteLine(kind);
                Assert.NotEmpty(seen);
                Assert.False(seen.Any(h => h.Contains("sk-ant-")), "The Claude account token was sent: " + string.Join("; ", kinds));
                Assert.True(seen.Any(h => h.Contains("provider-key-123")), string.Join("; ", kinds));
            }
        }
    }
}
