using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace DilanCodeVS.Tests
{
    internal sealed class FakeHost : IIdeHost
    {
        public string Folder = Path.GetTempPath().TrimEnd('\\');
        public Task<IReadOnlyList<string>> GetWorkspaceFoldersAsync() => Task.FromResult<IReadOnlyList<string>>(new[] { Folder });
        public Task OpenFileAsync(string filePath, string startText, string endText, bool makeFrontmost) => Task.CompletedTask;
        public Task<DiffResult> ShowDiffAsync(DiffRequest request, CancellationToken ct) =>
            Task.FromResult(new DiffResult { Accepted = true, FinalContents = request.NewContents });
        public Task<SelectionInfo> GetSelectionAsync() => Task.FromResult<SelectionInfo>(null);
        public Task<IReadOnlyList<EditorTab>> GetOpenEditorsAsync() => Task.FromResult<IReadOnlyList<EditorTab>>(new EditorTab[0]);
        public Task<IReadOnlyList<FileDiagnostics>> GetDiagnosticsAsync(string filePath) =>
            Task.FromResult<IReadOnlyList<FileDiagnostics>>(new FileDiagnostics[0]);
        public Task<bool?> IsDirtyAsync(string filePath) => Task.FromResult<bool?>(null);
        public Task<bool?> SaveAsync(string filePath) => Task.FromResult<bool?>(null);
        public Task CloseDiffAsync(string tabName) => Task.CompletedTask;
        public Task<int> CloseAllDiffsAsync() => Task.FromResult(0);
    }

    public class IdeServerTests
    {
        private static string TempDir() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ccvs-" + Guid.NewGuid().ToString("N"))).FullName;

        private static async Task<ClientWebSocket> ConnectAsync(IdeServer server, string token)
        {
            var client = new ClientWebSocket();
            client.Options.SetRequestHeader("x-claude-code-ide-authorization", token);
            client.Options.AddSubProtocol("mcp");
            await client.ConnectAsync(new Uri("ws://127.0.0.1:" + server.Port), CancellationToken.None);
            return client;
        }

        private static async Task<JObject> CallAsync(ClientWebSocket client, string method, JObject parameters)
        {
            var request = new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
            await client.SendAsync(Encoding.UTF8.GetBytes(request.ToString()), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[4096];
            var received = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                received.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            return JObject.Parse(Encoding.UTF8.GetString(received.ToArray()));
        }

        [Fact]
        public async Task Handshake_tools_and_large_diff_round_trip_and_lock_file_is_removed()
        {
            var dir = TempDir();
            string lockFile;
            using (var server = new IdeServer(new FakeHost(), lockDirectory: dir))
            {
                await server.StartAsync();
                lockFile = server.LockFilePath;
                var info = JObject.Parse(File.ReadAllText(lockFile));
                Assert.Equal("ws", (string)info["transport"]);
                Assert.Equal(server.AuthToken, (string)info["authToken"]);

                using var client = await ConnectAsync(server, server.AuthToken);
                var init = await CallAsync(client, "initialize", new JObject { ["protocolVersion"] = "2025-03-26" });
                Assert.Equal("2025-03-26", (string)init["result"]["protocolVersion"]);
                var tools = await CallAsync(client, "tools/list", new JObject());
                Assert.Equal(11, ((JArray)tools["result"]["tools"]).Count);

                var big = new string('ñ', 100_000);
                var diff = await CallAsync(client, "tools/call", new JObject
                {
                    ["name"] = "openDiff",
                    ["arguments"] = new JObject { ["old_file_path"] = "a", ["new_file_path"] = "a", ["new_file_contents"] = big, ["tab_name"] = "t" },
                });
                Assert.Equal("FILE_SAVED", (string)diff["result"]["content"][0]["text"]);
                Assert.Equal(big, (string)diff["result"]["content"][1]["text"]);
            }
            Assert.False(File.Exists(lockFile));
        }

        [Fact]
        public async Task Wrong_token_is_rejected()
        {
            using var server = new IdeServer(new FakeHost(), lockDirectory: TempDir());
            await server.StartAsync();
            await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(server, new string('0', 32)));
        }
    }

    public class EditPreviewTests
    {
        [Fact]
        public void Edit_with_lf_fragments_applies_to_a_crlf_file()
        {
            var input = new JObject { ["file_path"] = "x", ["old_string"] = "a\nb", ["new_string"] = "c\nd" };
            var preview = EditPreview.TryCreate("Edit", input, _ => "a\r\nb\r\n");
            Assert.Equal("c\r\nd\r\n", preview.Proposed);
            Assert.Null(preview.InputFor("Edit", input, "c\nd\n"));
            Assert.Equal("z", (string)preview.InputFor("Edit", input, "z")["new_string"]);
        }

        [Fact]
        public void Edit_that_does_not_match_has_no_preview()
        {
            var input = new JObject { ["file_path"] = "x", ["old_string"] = "nope", ["new_string"] = "y" };
            Assert.Null(EditPreview.TryCreate("Edit", input, _ => "abc"));
        }
    }

    public class CliTests
    {
        private readonly ITestOutputHelper _output;
        public CliTests(ITestOutputHelper output) => _output = output;

        [Fact]
        public void Project_directory_matches_cli_naming()
        {
            var dir = SessionHistory.ProjectDirectory(@"C:\Users\a\source\My.Project", "h");
            Assert.Equal("C--Users-a-source-My-Project", Path.GetFileName(dir));
        }

        [Fact]
        public void The_files_of_a_saved_conversation_are_found_only_by_its_id()
        {
            var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "hist-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var work = @"C:\Users\a\source\Shop";
                var dir = Directory.CreateDirectory(SessionHistory.ProjectDirectory(work, home)).FullName;
                var id = Guid.NewGuid().ToString();
                File.WriteAllText(Path.Combine(dir, id + ".jsonl"), "{}");
                Directory.CreateDirectory(Path.Combine(dir, id, "subagents"));

                var files = SessionHistory.Files(work, id, home);
                Assert.Equal(new[] { Path.Combine(dir, id + ".jsonl"), Path.Combine(dir, id) }, files.ToArray());
                // Never a path: only the id of a conversation of this folder.
                Assert.Empty(SessionHistory.Files(work, @"..\..\Windows", home));
                Assert.Empty(SessionHistory.Files(work, Guid.NewGuid().ToString(), home));
            }
            finally { Directory.Delete(home, true); }
        }

        /// <summary>
        /// Against the real CLI, without calling the model: control messages only.
        /// Turned on with CLAUDE_VS_LIVE=1.
        /// </summary>
        [Fact]
        public async Task Real_cli_accepts_control_protocol_and_connects_to_ide_server()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE") != "1") return;
            var exe = ClaudeLocator.Find();
            Assert.NotNull(exe);

            using var server = new IdeServer(new FakeHost()) { Log = _output.WriteLine };
            await server.StartAsync();
            using var session = new ClaudeSession(new ClaudeSessionOptions
            {
                ExecutablePath = exe,
                WorkingDirectory = Path.GetTempPath(),
                IdePort = server.Port,
                IdeAuthToken = server.AuthToken,
            });
            session.Exited += (code, error) => _output.WriteLine($"exit {code}: {error}");
            session.Start();

            var init = await session.InitializeAsync();
            _output.WriteLine("initialize keys: " + string.Join(",", ((IDictionary<string, JToken>)init).Keys));
            _output.WriteLine("mcp_status: " + (await session.McpStatusAsync()).ToString(Newtonsoft.Json.Formatting.None));

            JToken ide = null;
            for (var i = 0; i < 30; i++)
            {
                var status = await session.McpStatusAsync();
                ide = ((JArray)status["mcpServers"])?.FirstOrDefault(s => (string)s["name"] == ClaudeSession.McpServerName);
                if (ide != null && (string)ide["status"] != "pending") break;
                await Task.Delay(500);
            }
            _output.WriteLine("ide: " + ide + " | clients: " + server.ClientCount);
            Assert.Equal("connected", (string)ide?["status"]);
        }
    }
}
