using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Cli;
using ClaudeCodeVS.Core.Ide;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace ClaudeCodeVS.Tests
{
    public class AgentTests
    {
        private readonly ITestOutputHelper _output;
        public AgentTests(ITestOutputHelper output) => _output = output;

        /// <summary>
        /// Turno real (consume cuota): el modelo llama a una herramienta propia del IDE en modo
        /// acceptEdits, edita un fichero y después se deshacen los cambios. CLAUDE_VS_LIVE_MODEL=1.
        /// </summary>
        [Fact]
        public async Task Model_calls_custom_tool_edits_without_prompt_and_rewind_restores()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE_MODEL") != "1") return;

            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ccvs-agent-" + Guid.NewGuid().ToString("N"))).FullName;
            var file = Path.Combine(folder, "codigo.txt");
            File.WriteAllText(file, "original\n");

            var builds = 0;
            using var server = new IdeServer(new FakeHost { Folder = folder });
            server.Tools.Add(new IdeTool("buildSolution", "Build the solution open in Visual Studio and return the errors", false,
                (args, ct) =>
                {
                    builds++;
                    return Task.FromResult<JToken>(new JObject { ["succeeded"] = true, ["errors"] = new JArray() });
                }));
            await server.StartAsync();

            using var session = new ClaudeSession(new ClaudeSessionOptions
            {
                ExecutablePath = ClaudeLocator.Find(),
                WorkingDirectory = folder,
                Model = "haiku",
                PermissionMode = "acceptEdits",
                IdePort = server.Port,
                IdeAuthToken = server.AuthToken,
                AppendSystemPrompt = "You run inside Visual Studio. To build, call the buildSolution tool of the visualstudio server.",
            });
            session.PermissionHandler = (request, _) =>
            {
                _output.WriteLine("permiso: " + request["tool_name"]);
                return Task.FromResult(new PermissionDecision { Allow = true });
            };
            TaskCompletionSource<JObject> done = null;
            session.MessageReceived += m => { if ((string)m["type"] == "result") done.TrySetResult(m); };
            session.Exited += (code, error) => done?.TrySetException(new Exception($"exit {code}: {error}"));
            session.Start();

            var messageId = Guid.NewGuid().ToString();
            done = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            await session.SendUserMessageAsync(new JArray(new JObject
            {
                ["type"] = "text",
                ["text"] = "Lee codigo.txt, sustituye 'original' por 'cambiado' con la herramienta Edit y compila la solución. Responde solo 'hecho'.",
            }), messageId);
            Assert.Same(done.Task, await Task.WhenAny(done.Task, Task.Delay(120_000)));
            var result = await done.Task;
            _output.WriteLine($"compilaciones: {builds} | coste: {result["total_cost_usd"]} | {result["result"]}");

            Assert.Equal(1, builds);
            Assert.Equal("cambiado", File.ReadAllText(file).Trim());

            var preview = await session.RewindFilesAsync(messageId, true);
            _output.WriteLine("dry run: " + preview.ToString(Newtonsoft.Json.Formatting.None));
            await session.RewindFilesAsync(messageId, false);
            Assert.Equal("original", File.ReadAllText(file).Trim());
        }
    }
}
