using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Cli;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace ClaudeCodeVS.Tests
{
    public class LiveTurnTests
    {
        private readonly ITestOutputHelper _output;
        public LiveTurnTests(ITestOutputHelper output) => _output = output;

        /// <summary>
        /// Un turno real (consume cuota): pide escribir un fichero, se permite cambiando el contenido
        /// como haría el usuario en el diff. Se activa con CLAUDE_VS_LIVE_MODEL=1.
        /// </summary>
        [Fact]
        public async Task Edit_permission_round_trip_with_user_modified_contents()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE_MODEL") != "1") return;

            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ccvs-live-" + Guid.NewGuid().ToString("N"))).FullName;
            var record = Environment.GetEnvironmentVariable("CLAUDE_VS_RECORD");
            var messages = new JArray();
            var asked = new List<string>();
            var done = new TaskCompletionSource<JObject>();

            using var session = new ClaudeSession(new ClaudeSessionOptions
            {
                ExecutablePath = ClaudeLocator.Find(),
                WorkingDirectory = folder,
                Model = "haiku",
            });
            session.PermissionHandler = (request, _) =>
            {
                var tool = (string)request["tool_name"];
                var input = (JObject)request["input"];
                asked.Add(tool);
                lock (messages) messages.Add(new JObject { ["permission"] = request });
                var preview = EditPreview.TryCreate(tool, input);
                return Task.FromResult(new PermissionDecision
                {
                    Allow = preview != null,
                    UpdatedInput = preview?.InputFor(tool, input, "modificado por el usuario\n"),
                });
            };
            session.MessageReceived += message =>
            {
                lock (messages) messages.Add(message);
                if ((string)message["type"] == "result") done.TrySetResult(message);
            };
            session.Exited += (code, error) => done.TrySetException(new Exception($"exit {code}: {error}"));
            session.Start();
            await session.SendUserTextAsync("Usa la herramienta Write para crear hola.txt con el texto: hola. Después responde solo 'hecho'.");

            Assert.Same(done.Task, await Task.WhenAny(done.Task, Task.Delay(120_000)));
            var result = await done.Task;
            _output.WriteLine($"pedidos: {string.Join(",", asked)} | coste: {result["total_cost_usd"]} | {result["result"]}");
            if (record != null) lock (messages) File.WriteAllText(record, messages.ToString(Formatting.None));

            Assert.Contains("Write", asked);
            Assert.Equal("modificado por el usuario\n", File.ReadAllText(Path.Combine(folder, "hola.txt")).Replace("\r\n", "\n"));
            Assert.NotEmpty(SessionHistory.List(folder));
        }
    }
}
