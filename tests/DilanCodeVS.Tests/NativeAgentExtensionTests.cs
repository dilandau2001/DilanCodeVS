using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
using ScriptedModel = DilanCodeVS.Tests.NativeAgentTests.ScriptedModel;

namespace DilanCodeVS.Tests
{
    /// <summary>What the built-in agent reads from .claude folders and settings: skills, subagents, hooks, rules, MCP servers, plugins.</summary>
    public class NativeAgentExtensionTests : IDisposable
    {
        private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-ext-" + Guid.NewGuid().ToString("N"))).FullName;
        private readonly string _home;

        public NativeAgentExtensionTests()
        {
            _home = Directory.CreateDirectory(Path.Combine(_folder, "home")).FullName;
            Directory.CreateDirectory(Path.Combine(_folder, ".claude"));
        }

        public void Dispose()
        {
            try { Directory.Delete(_folder, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private (NativeAgentSession session, BlockingCollection<JObject> messages) Start(ScriptedModel model, string mode = "default", string pluginHome = null)
        {
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                PermissionMode = mode,
                Home = _home,
                PluginHome = pluginHome,
                Handler = model,
                Tools = BuiltinTools.All(),
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            return (session, messages);
        }

        private static List<JObject> Turn(BlockingCollection<JObject> messages)
        {
            var seen = new List<JObject>();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                {
                    seen.Add(message);
                    if ((string)message["type"] == "result") return seen;
                }
            throw new TimeoutException();
        }

        private static IEnumerable<JObject> ToolResults(IEnumerable<JObject> turn, bool topLevel = true) =>
            turn.Where(m => (string)m["type"] == "user" && (!topLevel || m["parent_tool_use_id"].Type == JTokenType.Null))
                .SelectMany(m => m["message"]["content"].OfType<JObject>());

        private void Settings(JObject json) => File.WriteAllText(Path.Combine(_folder, ".claude", "settings.json"), json.ToString());

        /// <summary>A PowerShell script used as a hook command; forward slashes work in Git Bash and cmd.exe.</summary>
        private string HookScript(string name, string body)
        {
            var path = Path.Combine(_folder, name + ".ps1");
            File.WriteAllText(path, body);
            return "powershell -NoProfile -ExecutionPolicy Bypass -File \"" + path.Replace('\\', '/') + "\"";
        }

        private static JObject Hook(string hookEvent, string matcher, string command) => new JObject
        {
            ["hooks"] = new JObject
            {
                [hookEvent] = new JArray(new JObject { ["matcher"] = matcher, ["hooks"] = new JArray(new JObject { ["type"] = "command", ["command"] = command }) }),
            },
        };

        // ---------- skills, styles, commands ----------

        [Fact]
        public async Task Skills_are_listed_and_loaded_with_the_Skill_tool_or_as_commands()
        {
            var skill = Directory.CreateDirectory(Path.Combine(_home, "skills", "greet")).FullName;
            File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: greet\ndescription: Says hello the house way\n---\nAlways greet with AHOY. $ARGUMENTS");
            var model = new ScriptedModel();
            model.ToolCall("Skill", new JObject { ["skill"] = "greet" });
            model.Text("AHOY");
            model.Text("done");
            var (session, messages) = Start(model);

            var info = await session.InitializeAsync();
            Assert.Contains(info["commands"], c => (string)c["name"] == "greet");
            await session.SendUserTextAsync("Say hello");
            var turn = Turn(messages);
            Assert.Contains("Always greet with AHOY", (string)ToolResults(turn).First()["content"]);
            Assert.Contains("greet: Says hello the house way", (string)model.Requests[0]["system"]);
            Assert.Contains(model.Requests[0]["tools"], t => (string)t["name"] == "Skill");

            await session.SendUserTextAsync("/greet loudly");
            Turn(messages);
            var last = model.Requests.Last()["messages"].Last;
            Assert.Contains("Always greet with AHOY. loudly", last["content"].ToString());
            session.Dispose();
        }

        [Fact]
        public async Task Output_styles_change_the_system_prompt()
        {
            Directory.CreateDirectory(Path.Combine(_home, "output-styles"));
            File.WriteAllText(Path.Combine(_home, "output-styles", "pirate.md"), "---\nname: Pirate\ndescription: Talks like a pirate\n---\nAnswer like a pirate.");
            var model = new ScriptedModel();
            model.Text("Arr");
            var (session, messages) = Start(model);
            var info = await session.InitializeAsync();
            Assert.Contains(info["available_output_styles"], s => (string)s == "Pirate");
            Assert.Contains(info["available_output_styles"], s => (string)s == "Explanatory");
            await session.RequestAsync("apply_flag_settings", new JObject { ["settings"] = new JObject { ["outputStyle"] = "Pirate" } });
            await session.SendUserTextAsync("hi");
            Turn(messages);
            Assert.Contains("Output style Pirate:\nAnswer like a pirate.", (string)model.Requests[0]["system"]);
            session.Dispose();
        }

        [Fact]
        public async Task Rules_and_imports_go_into_the_instructions()
        {
            Directory.CreateDirectory(Path.Combine(_folder, ".claude", "rules"));
            File.WriteAllText(Path.Combine(_folder, ".claude", "rules", "tests.md"), "Tests use xUnit.");
            Directory.CreateDirectory(Path.Combine(_folder, "docs"));
            File.WriteAllText(Path.Combine(_folder, "docs", "style.md"), "Use tabs, never spaces.");
            File.WriteAllText(Path.Combine(_folder, "CLAUDE.md"), "Project notes. See @docs/style.md for the style.\n```\n@not/a/file.md\n```");
            var text = string.Join("\n", Instructions.Files(_folder, _home).Select(f => f.content));
            Assert.Contains("Tests use xUnit.", text);
            Assert.Contains("Use tabs, never spaces.", text);
            var model = new ScriptedModel();
            model.Text("ok");
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("hi");
            Turn(messages);
            Assert.Contains("Use tabs, never spaces.", (string)model.Requests[0]["system"]);
            session.Dispose();
        }

        [Fact]
        public async Task Plugins_add_commands_skills_and_agents()
        {
            var pluginRoot = Directory.CreateDirectory(Path.Combine(_folder, "plugin-cache", "tools")).FullName;
            Directory.CreateDirectory(Path.Combine(pluginRoot, "commands"));
            File.WriteAllText(Path.Combine(pluginRoot, "commands", "hello.md"), "---\ndescription: Hello from a plugin\n---\nSay hello.");
            Directory.CreateDirectory(Path.Combine(pluginRoot, "agents"));
            File.WriteAllText(Path.Combine(pluginRoot, "agents", "checker.md"), "---\nname: checker\ndescription: Checks things\ntools: Read, Grep\n---\nCheck.");
            var pluginHome = Directory.CreateDirectory(Path.Combine(_folder, "claude-home", "plugins")).Parent.FullName;
            File.WriteAllText(Path.Combine(pluginHome, "plugins", "installed_plugins.json"), new JObject
            {
                ["version"] = 2,
                ["plugins"] = new JObject { ["tools@market"] = new JArray(new JObject { ["installPath"] = pluginRoot }) },
            }.ToString());
            var (session, _) = Start(new ScriptedModel(), pluginHome: pluginHome);
            var info = await session.InitializeAsync();
            Assert.Contains(info["commands"], c => (string)c["name"] == "tools:hello" && (string)c["description"] == "Hello from a plugin");
            Assert.Contains(session.Extensions.Agents, a => a.Name == "checker" && a.Tools.SequenceEqual(new[] { "Read", "Grep" }));

            // A plugin disabled in settings is not loaded.
            File.WriteAllText(Path.Combine(_home, "settings.json"), "{\"enabledPlugins\": {\"tools@market\": false}}");
            Assert.Empty(AgentExtensions.Load(_folder, _home, pluginHome).Plugins);
            session.Dispose();
        }

        // ---------- subagents and background tasks ----------

        [Fact]
        public async Task Subagents_work_on_their_own_and_report_back()
        {
            File.WriteAllText(Path.Combine(_folder, "note.txt"), "The code word is HERON.");
            var model = new ScriptedModel();
            model.ToolCall("Task", new JObject { ["description"] = "Find the word", ["prompt"] = "Find the code word in note.txt", ["subagent_type"] = "Explore" });
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" }); // the subagent
            model.Text("Report: the word is HERON.");                             // the subagent's report
            model.Text("It is HERON.");                                           // the main agent
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("What is the code word?");
            var turn = Turn(messages);

            Assert.Equal("It is HERON.", (string)turn.Last()["result"]);
            Assert.Equal("Report: the word is HERON.", (string)ToolResults(turn).Single()["content"]);
            // The subagent had its own prompt, only its tools, and only the task (not the conversation).
            var sub = model.Requests[1];
            Assert.StartsWith("You are a read-only search subagent", (string)sub["system"]);
            Assert.Equal(new[] { "Glob", "Grep", "Read" }, sub["tools"].Select(t => (string)t["name"]).OrderBy(n => n));
            Assert.Equal("Find the code word in note.txt", (string)sub["messages"][0]["content"][0]["text"]);
            // Its steps appear inside the Task tool, and in Agents and background tasks.
            var taskId = (string)turn.First(m => (string)m["type"] == "assistant")["message"]["content"][0]["id"];
            Assert.Contains(turn, m => (string)m["type"] == "assistant" && (string)m["parent_tool_use_id"] == taskId);
            Assert.Contains(turn, m => (string)m["subtype"] == "task_started" && (string)m["task_type"] == "local_agent");
            Assert.Contains(turn, m => (string)m["subtype"] == "task_notification" && (string)m["status"] == "completed");
            session.Dispose();
        }

        [Fact]
        public async Task Commands_run_in_the_background_and_report_their_output()
        {
            var context = new ToolContext { WorkingDirectory = _folder };
            var events = new List<string>();
            context.TaskChanged = (task, subtype) => { lock (events) events.Add(subtype); };
            var shell = BuiltinTools.All().Single(t => t.Name == "PowerShell");
            var started = await shell.RunAsync(new JObject { ["command"] = "Start-Sleep -Milliseconds 300; 'background-done'", ["run_in_background"] = true }, context, CancellationToken.None);
            var id = System.Text.RegularExpressions.Regex.Match(started.Text, @"ID (b\w{7})").Groups[1].Value;
            var output = await MoreTools.All().Single(t => t.Name == "TaskOutput").RunAsync(new JObject { ["task_id"] = id, ["timeout"] = 20000 }, context, CancellationToken.None);
            Assert.Contains("Status: completed", output.Text);
            Assert.Contains("background-done", output.Text);
            Assert.Contains("task_started", events);

            var sleeper = await shell.RunAsync(new JObject { ["command"] = "Start-Sleep -Seconds 60", ["run_in_background"] = true }, context, CancellationToken.None);
            var sleeperId = System.Text.RegularExpressions.Regex.Match(sleeper.Text, @"ID (b\w{7})").Groups[1].Value;
            await MoreTools.All().Single(t => t.Name == "TaskStop").RunAsync(new JObject { ["task_id"] = sleeperId }, context, CancellationToken.None);
            Assert.Equal("killed", context.Background[sleeperId].Status);
        }

        // ---------- hooks ----------

        [Fact]
        public async Task PreToolUse_hooks_can_block_a_command()
        {
            Settings(Hook("PreToolUse", "Bash", HookScript("block", "[Console]::Error.Write('Commands are blocked by policy'); exit 2")));
            var model = new ScriptedModel();
            model.ToolCall("PowerShell", new JObject { ["command"] = "'ran'" });
            model.Text("blocked");
            var (session, messages) = Start(model, "bypassPermissions");
            await session.SendUserTextAsync("run it");
            var result = ToolResults(Turn(messages)).Single();
            Assert.True((bool)result["is_error"]);
            Assert.Contains("Commands are blocked by policy", (string)result["content"]);
            session.Dispose();
        }

        [Fact]
        public async Task Prompt_and_post_tool_hooks_add_context()
        {
            var settings = Hook("UserPromptSubmit", "", HookScript("context", "$input | Out-Null; 'Ticket: DEV-42'"));
            settings["hooks"]["PostToolUse"] = new JArray(new JObject
            {
                ["matcher"] = "Read",
                ["hooks"] = new JArray(new JObject { ["type"] = "command", ["command"] = HookScript("post", "$e = [Console]::In.ReadToEnd() | ConvertFrom-Json; '{\"hookSpecificOutput\":{\"additionalContext\":\"checked ' + $e.tool_name + '\"}}'") }),
            });
            Settings(settings);
            File.WriteAllText(Path.Combine(_folder, "a.txt"), "A");
            var model = new ScriptedModel();
            model.ToolCall("Read", new JObject { ["file_path"] = "a.txt" });
            model.Text("ok");
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("read a.txt");
            var turn = Turn(messages);
            Assert.Contains("Ticket: DEV-42", model.Requests[0]["messages"][0]["content"].ToString());
            Assert.Contains("checked Read", (string)ToolResults(turn).Single()["content"]);
            session.Dispose();
        }

        [Fact]
        public async Task A_stop_hook_sends_the_agent_back_to_work_once()
        {
            Settings(Hook("Stop", "", HookScript("stop", "$e = [Console]::In.ReadToEnd() | ConvertFrom-Json; if (-not $e.stop_hook_active) { '{\"decision\":\"block\",\"reason\":\"Run the tests first.\"}' }")));
            var model = new ScriptedModel();
            model.Text("Done.");
            model.Text("Tests pass. Done.");
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("fix it");
            var turn = Turn(messages);
            Assert.Equal("Tests pass. Done.", (string)turn.Last()["result"]);
            Assert.Contains("Run the tests first.", model.Requests[1]["messages"].Last["content"].ToString());
            session.Dispose();
        }

        // ---------- permission rules ----------

        [Fact]
        public async Task Permission_rules_of_settings_allow_and_deny()
        {
            Settings(new JObject { ["permissions"] = new JObject { ["allow"] = new JArray("Bash(Write-Output:*)"), ["deny"] = new JArray("Read(secret.txt)") } });
            File.WriteAllText(Path.Combine(_folder, "secret.txt"), "TOP SECRET");
            var model = new ScriptedModel();
            model.ToolCall("Read", new JObject { ["file_path"] = "secret.txt" });
            model.ToolCall("PowerShell", new JObject { ["command"] = "Write-Output allowed-by-rule" });
            model.Text("ok");
            var (session, messages) = Start(model); // default mode, nobody to ask
            await session.SendUserTextAsync("go");
            var results = ToolResults(Turn(messages)).ToList();
            Assert.True((bool)results[0]["is_error"]);
            Assert.DoesNotContain("TOP SECRET", (string)results[0]["content"]);
            Assert.False((bool)results[1]["is_error"]);
            Assert.Contains("allowed-by-rule", (string)results[1]["content"]);
            session.Dispose();
        }

        [Theory]
        [InlineData("Bash(git status:*)", "PowerShell", "{\"command\":\"git status --short\"}", true)]
        [InlineData("Bash(git status:*)", "PowerShell", "{\"command\":\"git push\"}", false)]
        [InlineData("Edit(src/**)", "Write", "{\"file_path\":\"src/a/b.cs\"}", true)]
        [InlineData("Edit(src/**)", "Edit", "{\"file_path\":\"tests/b.cs\"}", false)]
        [InlineData("Read(.env)", "Read", "{\"file_path\":\"sub/.env\"}", true)]
        [InlineData("WebFetch(domain:example.com)", "WebFetch", "{\"url\":\"https://docs.example.com/x\"}", true)]
        [InlineData("WebFetch(domain:example.com)", "WebFetch", "{\"url\":\"https://example.org/\"}", false)]
        [InlineData("mcp__github", "mcp__github__create_issue", "{}", true)]
        [InlineData("mcp__github__*", "mcp__gitlab__x", "{}", false)]
        public void Permission_rules_match_like_Claude_Code(string rule, string tool, string input, bool expected) =>
            Assert.Equal(expected, PermissionRules.Matches(rule, tool, JObject.Parse(input), @"C:\repo"));

        // ---------- MCP servers ----------

        private const string FakeMcpServer = @"
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
while ($true) {
  $line = [Console]::In.ReadLine()
  if ($line -eq $null) { break }
  $m = $line | ConvertFrom-Json
  if ($m.id -eq $null) { continue }
  switch ($m.method) {
    'initialize' { $r = @{ protocolVersion = '2025-06-18'; capabilities = @{ tools = @{} }; serverInfo = @{ name = 'fake'; version = '1' } } }
    'tools/list' { $r = @{ tools = @(@{ name = 'echo'; description = 'Echo text'; inputSchema = @{ type = 'object'; properties = @{ text = @{ type = 'string' } } }; annotations = @{ readOnlyHint = $true } }) } }
    'tools/call' { $r = @{ content = @(@{ type = 'text'; text = ('echo: ' + $m.params.arguments.text) }) } }
    default { $r = @{} }
  }
  [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; id = $m.id; result = $r } | ConvertTo-Json -Depth 10 -Compress))
  [Console]::Out.Flush()
}";

        [Fact]
        public async Task Stdio_MCP_servers_of_mcp_json_give_tools()
        {
            var script = Path.Combine(_folder, "fake-mcp.ps1");
            File.WriteAllText(script, FakeMcpServer);
            File.WriteAllText(Path.Combine(_folder, ".mcp.json"), new JObject
            {
                ["mcpServers"] = new JObject { ["fake"] = new JObject { ["command"] = "powershell", ["args"] = new JArray("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script) } },
            }.ToString());
            var model = new ScriptedModel();
            model.ToolCall("mcp__fake__echo", new JObject { ["text"] = "hi" });
            model.Text("ok");
            var (session, messages) = Start(model);
            await session.SendUserTextAsync("echo hi");
            var turn = Turn(messages);
            var result = ToolResults(turn).Single();
            Assert.Equal("echo: hi", (string)result["content"]);
            Assert.Contains(model.Requests[0]["tools"], t => (string)t["name"] == "mcp__fake__echo");
            var status = await session.McpStatusAsync();
            Assert.Contains(status["mcpServers"], s => (string)s["name"] == "fake" && (string)s["status"] == "connected");
            await session.McpToggleAsync("fake", false);
            Assert.Contains((await session.McpStatusAsync())["mcpServers"], s => (string)s["name"] == "fake" && (string)s["status"] == "disabled");
            session.Dispose();
        }

        private sealed class FakeHttpMcp : HttpMessageHandler
        {
            public List<string> Sessions { get; } = new List<string>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var message = JObject.Parse(await request.Content.ReadAsStringAsync());
                Sessions.Add(request.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.First() : null);
                if (message["id"] == null) return new HttpResponseMessage(HttpStatusCode.Accepted);
                JObject result;
                switch ((string)message["method"])
                {
                    case "initialize": result = new JObject { ["protocolVersion"] = "2025-06-18", ["serverInfo"] = new JObject { ["name"] = "web" } }; break;
                    case "tools/list": result = new JObject { ["tools"] = new JArray(new JObject { ["name"] = "time", ["inputSchema"] = new JObject { ["type"] = "object" } }) }; break;
                    default: result = new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "12:00" }) }; break;
                }
                var reply = new JObject { ["jsonrpc"] = "2.0", ["id"] = message["id"], ["result"] = result }.ToString(Formatting.None);
                var response = (string)message["method"] == "tools/call"
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("event: message\ndata: " + reply + "\n\n", Encoding.UTF8, "text/event-stream") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
                if ((string)message["method"] == "initialize") response.Headers.Add("Mcp-Session-Id", "s-1");
                return response;
            }
        }

        [Fact]
        public async Task HTTP_MCP_servers_answer_with_json_or_event_streams()
        {
            var handler = new FakeHttpMcp();
            using (var connection = new McpConnection("web", new JObject { ["type"] = "http", ["url"] = "http://mcp.test/mcp" }, _folder, handler))
            {
                await connection.ConnectAsync(CancellationToken.None);
                Assert.Equal("connected", connection.Status);
                Assert.Equal("time", (string)connection.Tools.Single()["name"]);
                var result = await connection.CallAsync("time", new JObject(), CancellationToken.None);
                Assert.Equal("12:00", result.Text);
                Assert.Equal("s-1", handler.Sessions.Last());
            }
        }

        [Fact]
        public async Task A_server_that_does_not_start_is_reported_as_failed()
        {
            using (var connection = new McpConnection("broken", new JObject { ["command"] = "no-such-command-dilan" }, _folder))
            {
                using (var cts = new CancellationTokenSource(20000)) await connection.ConnectAsync(cts.Token);
                Assert.Equal("failed", connection.Status);
                Assert.NotNull(connection.Error);
            }
        }

        [Fact]
        public void Environment_variables_expand_in_MCP_configuration()
        {
            Environment.SetEnvironmentVariable("DILAN_TEST_TOKEN", "abc");
            Assert.Equal("Bearer abc", McpConnection.Expand("Bearer ${DILAN_TEST_TOKEN}"));
            Assert.Equal("http://localhost:9", McpConnection.Expand("${DILAN_NOT_SET:-http://localhost:9}"));
        }

        // ---------- WebFetch, NotebookEdit, worktrees ----------

        [Fact]
        public void Web_pages_become_readable_text()
        {
            var text = MoreTools.HtmlToText("<html><head><title>x</title><style>p{}</style></head><body><h1>Release</h1><p>Version <b>2.0</b> &amp; more.</p>" +
                                            "<script>alert(1)</script><ul><li>One</li><li>Two</li></ul><a href=\"https://x.test/a\">Docs</a></body></html>");
            Assert.Contains("# Release", text);
            Assert.Contains("Version 2.0 & more.", text);
            Assert.Contains("- One", text);
            Assert.Contains("Docs (https://x.test/a)", text);
            Assert.DoesNotContain("alert", text);
        }

        [Fact]
        public async Task Notebook_cells_can_be_replaced_inserted_and_deleted()
        {
            var path = Path.Combine(_folder, "n.ipynb");
            File.WriteAllText(path, "{\"cells\":[{\"cell_type\":\"code\",\"id\":\"c1\",\"metadata\":{},\"source\":[\"print(1)\"],\"outputs\":[],\"execution_count\":1}],\"metadata\":{},\"nbformat\":4,\"nbformat_minor\":5}");
            var context = new ToolContext { WorkingDirectory = _folder };
            context.ReadFiles.Add(path);
            var tool = MoreTools.All().Single(t => t.Name == "NotebookEdit");
            await tool.RunAsync(new JObject { ["notebook_path"] = path, ["cell_id"] = "c1", ["new_source"] = "print(2)\nprint(3)" }, context, CancellationToken.None);
            await tool.RunAsync(new JObject { ["notebook_path"] = path, ["cell_id"] = "c1", ["new_source"] = "# Title", ["cell_type"] = "markdown", ["edit_mode"] = "insert" }, context, CancellationToken.None);
            var cells = (JArray)JObject.Parse(File.ReadAllText(path))["cells"];
            Assert.Equal(2, cells.Count);
            Assert.Equal(new[] { "print(2)\n", "print(3)" }, cells[0]["source"].Select(s => (string)s));
            Assert.Equal("markdown", (string)cells[1]["cell_type"]);
            await tool.RunAsync(new JObject { ["notebook_path"] = path, ["cell_id"] = "cell-1", ["new_source"] = "", ["edit_mode"] = "delete" }, context, CancellationToken.None);
            Assert.Single((JArray)JObject.Parse(File.ReadAllText(path))["cells"]);
        }

        private static string Git(string folder, string arguments)
        {
            var info = new ProcessStartInfo("git", "-c user.name=test -c user.email=test@example.invalid " + arguments)
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return output;
            }
        }

        [Fact]
        public async Task Worktrees_are_created_where_Claude_Code_puts_them()
        {
            var repo = Directory.CreateDirectory(Path.Combine(_folder, "repo")).FullName;
            Directory.CreateDirectory(Path.Combine(repo, "src"));
            File.WriteAllText(Path.Combine(repo, "src", "a.txt"), "a");
            Git(repo, "init -q");
            Git(repo, "add .");
            Git(repo, "commit -q -m init");
            var folder = await GitWorktree.CreateAsync(Path.Combine(repo, "src"), new DateTime(2026, 12, 1, 10, 0, 0));
            Assert.Equal(Path.Combine(repo, ".claude", "worktrees", "dilan-20261201-100000", "src"), folder);
            Assert.True(File.Exists(Path.Combine(folder, "a.txt")));
            Assert.Contains("worktree-dilan-20261201-100000", Git(repo, "branch --list"));
            Assert.Contains("/.claude/worktrees/", File.ReadAllText(Path.Combine(repo, ".git", "info", "exclude")));
            Git(repo, "worktree remove --force \"" + Path.GetDirectoryName(folder) + "\"");
        }

        [Fact]
        public void Front_matter_reads_lists()
        {
            var (fields, body) = AgentExtensions.FrontMatter("---\nname: x\ntools:\n  - Read\n  - Grep\nmodel: \"inherit\"\n---\nBody");
            Assert.Equal("Read, Grep", fields["tools"]);
            Assert.Equal("inherit", fields["model"]);
            Assert.Equal("Body", body);
            Assert.Equal(new[] { "Read", "Grep" }, AgentExtensions.List("[Read, Grep]".Trim('[', ']')));
        }
    }
}
