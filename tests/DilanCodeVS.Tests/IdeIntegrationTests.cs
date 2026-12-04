using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>What makes the built-in agent feel part of Visual Studio: Ctrl+T search, the solution map, the tool catalog and the IDE state.</summary>
    public class IdeIntegrationTests : IDisposable
    {
        private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ide-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try { Directory.Delete(_folder, true); }
            catch (IOException) { }
        }

        private string Create(string relative, string text = "x")
        {
            var path = Path.Combine(_folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            return path;
        }

        [Theory]
        [InlineData("CustomerService.cs", "CustomerService", 100)]
        [InlineData("CustomerService.cs", "customer", 80)]
        [InlineData("CustomerService.cs", "CuSe", 70)]
        [InlineData("CustomerService.cs", "CS", 70)]
        [InlineData("CustomerService.cs", "Service", 70)]
        [InlineData("CustomerService.cs", "tomerServ", 50)]
        [InlineData("CustomerService.cs", "service customer", 40)]
        [InlineData("CustomerService.cs", "Order", 0)]
        public void Names_match_like_Go_to_All(string name, string query, int expected) =>
            Assert.Equal(expected, CodeSearch.Score(name, query));

        [Fact]
        public void File_search_skips_build_output_and_ranks_the_best_first()
        {
            Create(@"src\App\CustomerService.cs");
            Create(@"src\App\CustomerServiceTests.cs");
            Create(@"src\App\bin\Debug\CustomerService.cs");
            Create(@"src\App\obj\CustomerService.cs");

            var found = CodeSearch.Files(_folder, "CustomerService");

            Assert.Equal(2, found.Count);
            Assert.EndsWith(@"src\App\CustomerService.cs", found[0].Path);
            Assert.DoesNotContain(found, f => f.Path.Contains(@"\bin\") || f.Path.Contains(@"\obj\"));
        }

        [Fact]
        public void The_solution_map_shows_source_folders_and_projects_but_not_build_output()
        {
            Create(@"src\App\App.csproj");
            Create(@"src\App\Program.cs");
            Create(@"src\App\Services\Orders.cs");
            Create(@"src\App\bin\Debug\App.dll");
            Create(@"docs\images\logo.png");

            var tree = CodeSearch.Tree(_folder);

            Assert.Contains("src\\", tree);
            Assert.Contains("App\\ (2 files) [project App.csproj]", tree);
            Assert.Contains("Services\\ (1 files)", tree);
            Assert.DoesNotContain("bin", tree);
            Assert.DoesNotContain("docs", tree);
        }

        [Fact]
        public void Tools_have_domains_and_the_essential_ones_are_always_loaded()
        {
            Assert.Equal("debugger", ToolDomains.Of("mcp__visualstudio__debugState"));
            Assert.Equal("code", ToolDomains.Of("mcp__visualstudio__quickInfo"));
            Assert.Equal("mcp:github", ToolDomains.Of("mcp__github__create_issue"));
            Assert.Null(ToolDomains.Of("mcp__visualstudio__getIdeState"));
            Assert.Null(ToolDomains.Of("mcp__visualstudio__searchCode"));
            Assert.Null(ToolDomains.Of("mcp__visualstudio__buildSolution"));
            Assert.Null(ToolDomains.Of("Read"));
            Assert.Null(ToolDomains.Of("Grep"));
        }

        [Fact]
        public void Only_the_latest_IDE_state_is_kept_in_the_request()
        {
            JObject User(string text) => new JObject { ["role"] = "user", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }) };
            var messages = new List<JObject>
            {
                User("first\n<ide_state time=\"10:00:00\">old state</ide_state>"),
                new JObject { ["role"] = "assistant", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "ok" }) },
                new JObject { ["role"] = "user", ["content"] = new JArray(new JObject { ["type"] = "tool_result", ["tool_use_id"] = "t1", ["content"] = "<ide_state time=\"10:01:00\">tool state</ide_state>" }) },
                User("second\n<ide_state time=\"10:02:00\">new state</ide_state>"),
            };

            var sent = NativeAgentSession.WithLatestIdeState(messages).ToString();

            Assert.DoesNotContain("old state", sent);
            Assert.DoesNotContain("tool state", sent);
            Assert.Contains("new state", sent);
            Assert.Contains("first", sent);
            // The stored conversation is not changed.
            Assert.Contains("old state", messages[0].ToString());
        }

        [Fact]
        public async Task LS_lists_a_folder_without_build_output()
        {
            Create(@"src\Program.cs", "class P {}");
            Create(@"src\bin\Debug\App.dll");
            var context = new ToolContext { WorkingDirectory = _folder };
            var ls = BuiltinTools.All().Single(t => t.Name == "LS");

            var result = await ls.RunAsync(new JObject { ["path"] = "src" }, context, CancellationToken.None);

            Assert.False(result.IsError, result.Text);
            Assert.Contains("Program.cs", result.Text);
            Assert.DoesNotContain("App.dll", result.Text);
        }

        [Fact]
        public async Task Read_finds_a_file_by_name_when_the_path_is_wrong()
        {
            Create(@"src\App\Services\Orders.cs", "class Orders {}");
            var context = new ToolContext { WorkingDirectory = _folder };
            var read = BuiltinTools.All().Single(t => t.Name == "Read");

            var result = await read.RunAsync(new JObject { ["file_path"] = "Orders.cs" }, context, CancellationToken.None);

            Assert.False(result.IsError, result.Text);
            Assert.Contains("class Orders", result.Text);
            Assert.Contains("Not found where asked", result.Text);
        }

        [Fact]
        public async Task The_model_starts_with_the_essential_tools_and_loads_a_domain_when_it_needs_it()
        {
            var debugCalls = 0;
            var ide = new[]
            {
                new AgentTool("mcp__visualstudio__getIdeState", "IDE state", ToolKind.Read, AgentTool.SchemaOf(),
                    (i, c, ct) => Task.FromResult(new ToolResult("<ide_state>now</ide_state>"))),
                new AgentTool("mcp__visualstudio__debugState", "Debugger state", ToolKind.Read, AgentTool.SchemaOf("frameIndex:integer"),
                    (i, c, ct) => { debugCalls++; return Task.FromResult(new ToolResult("paused at Program.cs:12")); }),
            };
            var model = new NativeAgentTests.ScriptedModel();
            model.ToolCall(ToolDomains.LoadToolsName, new JObject { ["domain"] = "debugger" });
            model.ToolCall("mcp__visualstudio__debugState", new JObject());
            model.Text("It stopped at line 12.");
            var home = Directory.CreateDirectory(Path.Combine(_folder, "home")).FullName;
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                Home = home,
                Handler = model,
                Tools = BuiltinTools.All().Concat(ide).ToList(),
                ToolCatalog = true,
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();

            await session.SendUserTextAsync("Where did it stop?");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                    if ((string)message["type"] == "result") break;
            session.Dispose();

            List<string> Tools(int request) => model.Requests[request]["tools"].Select(t => (string)t["name"]).ToList();
            Assert.Contains("Read", Tools(0));
            Assert.Contains("mcp__visualstudio__getIdeState", Tools(0));
            Assert.Contains(ToolDomains.LoadToolsName, Tools(0));
            Assert.DoesNotContain("mcp__visualstudio__debugState", Tools(0));
            Assert.Contains("# More tools", model.Requests[0]["system"].ToString());
            Assert.Contains("debugState", model.Requests[0]["system"].ToString());

            // LoadTools described the tools and they are offered from then on.
            Assert.Contains("frameIndex", model.Requests[1]["messages"].ToString());
            Assert.Contains("mcp__visualstudio__debugState", Tools(1));
            Assert.Equal(1, debugCalls);
        }
    }
}

