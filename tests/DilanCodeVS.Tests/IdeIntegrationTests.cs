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
            Assert.Null(ToolDomains.Of("mcp__visualstudio__runTests"));
            Assert.Null(ToolDomains.Of("mcp__visualstudio__debugTest"));
            Assert.Equal("testing", ToolDomains.Of("mcp__visualstudio__listTests"));
            Assert.Contains("debugger", ToolDomains.FollowersOf("mcp__visualstudio__debugTest"));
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
        public async Task An_edit_of_text_seen_on_screen_works_without_reading_the_file_first()
        {
            var path = Create(@"Tests\OrderTests.cs", "class T\r\n{\r\n    void A() => Assert.Equal(51m, Total());\r\n}\r\n");
            var context = new ToolContext { WorkingDirectory = _folder };
            var edit = BuiltinTools.All().Single(t => t.Name == "Edit");

            var wrong = await edit.RunAsync(new JObject { ["file_path"] = @"Tests\OrderTests.cs", ["old_string"] = "Assert.Equal(52m", ["new_string"] = "x" }, context, CancellationToken.None);
            Assert.True(wrong.IsError);
            Assert.Contains("Read the file first", wrong.Text);

            var right = await edit.RunAsync(new JObject { ["file_path"] = @"Tests\OrderTests.cs", ["old_string"] = "Assert.Equal(51m", ["new_string"] = "Assert.Equal(50m" }, context, CancellationToken.None);
            Assert.False(right.IsError, right.Text);
            Assert.Contains("Assert.Equal(50m, Total());\r\n", File.ReadAllText(path));
        }

        [Fact]
        public async Task An_edit_with_the_folder_wrong_edits_the_file_of_that_name()
        {
            // As Gemma did from the build folder: src\calc\pricing.cpp relative to buildDebug.
            var path = Create(@"src\calc\pricing.cpp", "int f(int q) {\n    if (q > 10) return 5;\n    return 0;\n}\n");
            var build = Directory.CreateDirectory(Path.Combine(_folder, "buildDebug")).FullName;
            var context = new ToolContext { WorkingDirectory = build, AdditionalDirectories = new List<string> { _folder } };
            var edit = BuiltinTools.All().Single(t => t.Name == "Edit");

            var result = await edit.RunAsync(new JObject { ["file_path"] = @"src\calc\pricing.cpp", ["old_string"] = "if (q > 10)", ["new_string"] = "if (q >= 10)" }, context, CancellationToken.None);

            Assert.False(result.IsError, result.Text);
            Assert.Contains("this is " + path, result.Text);
            Assert.Contains("if (q >= 10)", File.ReadAllText(path));
        }

        [Fact]
        public async Task The_same_edit_again_says_it_is_already_done()
        {
            var path = Create("pricing.cpp", "int f(int q) {\n    if (q > 10) return 5;\n}\n");
            var context = new ToolContext { WorkingDirectory = _folder };
            var edit = BuiltinTools.All().Single(t => t.Name == "Edit");
            var change = new JObject { ["file_path"] = "pricing.cpp", ["old_string"] = "if (q > 10)", ["new_string"] = "if (q >= 10)" };

            Assert.False((await edit.RunAsync(change, context, CancellationToken.None)).IsError);
            var again = await edit.RunAsync(change, context, CancellationToken.None);

            Assert.False(again.IsError, again.Text);
            Assert.StartsWith("Already done", again.Text);
            Assert.Contains("if (q >= 10)", File.ReadAllText(path));
        }

        [Fact]
        public async Task An_edit_copied_from_Read_with_its_line_numbers_and_another_indentation_is_repaired_when_unambiguous()
        {
            var path = Create(@"Shop\Checkout.cs", "class C\r\n{\r\n    decimal Pay()\r\n    {\r\n        var vat = Tax.Vat(goods)\r\n        return Loyality.Points(vat);\r\n    }\r\n}\r\n");
            var context = new ToolContext { WorkingDirectory = _folder };
            var edit = BuiltinTools.All().Single(t => t.Name == "Edit");

            // What Gemma sent: the "    21\t" of Read, and 4 spaces where the file has 8.
            var result = await edit.RunAsync(new JObject
            {
                ["file_path"] = @"Shop\Checkout.cs",
                ["old_string"] = "    5\t    var vat = Tax.Vat(goods)\n    6\t    return Loyality.Points(vat);",
                ["new_string"] = "    5\t    var vat = Tax.Vat(goods);\n    6\t    return Loyalty.Points(vat);",
            }, context, CancellationToken.None);

            Assert.False(result.IsError, result.Text);
            Assert.Contains("line numbers of Read were removed", result.Text);
            Assert.Equal("class C\r\n{\r\n    decimal Pay()\r\n    {\r\n        var vat = Tax.Vat(goods);\r\n        return Loyalty.Points(vat);\r\n    }\r\n}\r\n", File.ReadAllText(path));

            // The same line twice in the file: no guessing.
            Create(@"Shop\Twice.cs", "class T\r\n{\r\n    int a = 1;\r\n    void M() { }\r\n        int a = 1;\r\n}\r\n");
            var ambiguous = await edit.RunAsync(new JObject { ["file_path"] = @"Shop\Twice.cs", ["old_string"] = "  int a = 1;", ["new_string"] = "  int a = 2;" }, context, CancellationToken.None);
            Assert.True(ambiguous.IsError);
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

        private static AgentTool Ide(string name, ToolKind kind = ToolKind.Read) =>
            new AgentTool("mcp__visualstudio__" + name, name, kind, AgentTool.SchemaOf(), (i, c, ct) => Task.FromResult(new ToolResult(name + " result")));

        private async Task<(NativeAgentTests.ScriptedModel Model, List<string> Results, JObject Result)> RunAsync(
            Action<NativeAgentTests.ScriptedModel> script, string prompt, IEnumerable<AgentTool> extra, bool catalog)
        {
            var model = new NativeAgentTests.ScriptedModel();
            script(model);
            var home = Directory.CreateDirectory(Path.Combine(_folder, "home-" + Guid.NewGuid().ToString("N"))).FullName;
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                Home = home,
                Handler = model,
                Tools = BuiltinTools.All().Concat(extra).ToList(),
                ToolCatalog = catalog,
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            await session.SendUserTextAsync(prompt);
            var results = new List<string>();
            JObject result = null;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                {
                    if ((string)message["type"] == "user")
                        results.AddRange(message["message"]["content"].Select(c => c["content"]?.ToString()));
                    if ((string)message["type"] == "result") { result = message; break; }
                }
            session.Dispose();
            return (model, results, result);
        }

        [Fact]
        public async Task A_listener_that_throws_does_not_stop_the_agent()
        {
            Create("note.txt", "hello");
            var model = new NativeAgentTests.ScriptedModel();
            model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" });
            model.Text("It says hello.");
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                Home = Directory.CreateDirectory(Path.Combine(_folder, "home-throws")).FullName,
                Handler = model,
                Tools = BuiltinTools.All(),
            });
            session.MessageReceived += m => throw new InvalidOperationException("only on the UI thread");
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            await session.SendUserTextAsync("What does note.txt say?");
            JObject result = null;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                    if ((string)message["type"] == "result") { result = message; break; }
            session.Dispose();

            Assert.Equal("It says hello.", (string)result["result"]);
        }

        [Fact]
        public async Task The_test_tools_are_offered_from_the_start_and_a_named_tool_loads_its_domain()
        {
            var tools = new[] { Ide("runTests", ToolKind.Execute), Ide("debugTest", ToolKind.Execute), Ide("listTests"), Ide("debugState"), Ide("findReferences") };
            var run = await RunAsync(m => m.Text("ok"), "List them with listTests and then run them", tools, true);

            var offered = run.Model.Requests[0]["tools"].Select(t => (string)t["name"]).ToList();
            Assert.Contains("mcp__visualstudio__runTests", offered);
            Assert.Contains("mcp__visualstudio__debugTest", offered);
            Assert.Contains("mcp__visualstudio__listTests", offered);       // named by the user
            Assert.DoesNotContain("mcp__visualstudio__findReferences", offered);
            Assert.DoesNotContain("mcp__visualstudio__debugState", offered);
        }

        [Fact]
        public async Task Debugging_a_test_loads_the_debugger_tools()
        {
            var tools = new[] { Ide("debugTest", ToolKind.Execute), Ide("debugState") };
            var run = await RunAsync(m => { m.ToolCall("mcp__visualstudio__debugTest", new JObject()); m.Text("paused"); }, "Why does it fail?", tools, true);

            Assert.Contains("mcp__visualstudio__debugState", run.Model.Requests[1]["tools"].Select(t => (string)t["name"]));
        }

        [Fact]
        public async Task Investigating_with_many_different_reads_is_not_stopped()
        {
            // Reading a long file a part at a time and evaluating values in the debugger: each read brings something new.
            Create("long.txt", string.Join("\n", Enumerable.Range(0, 3000).Select(i => "line " + i)));
            var names = Enumerable.Range(0, 15).Select(i => "evaluate" + i).ToList();
            var tools = names.Select(n => Ide(n)).ToList();
            var run = await RunAsync(m =>
            {
                for (var i = 0; i < 15; i++) m.ToolCall("Read", new JObject { ["file_path"] = "long.txt", ["offset"] = i * 200 + 1, ["limit"] = 200 });
                foreach (var n in names) m.ToolCall("mcp__visualstudio__" + n, new JObject());
                m.Text("found it");
            }, "Find why the test fails", tools, false);

            Assert.Equal(30, run.Results.Count);
            Assert.DoesNotContain(run.Results, r => r != null && (r.Contains("read in a row") || r.Contains("Not run")));
            Assert.Equal("found it", (string)run.Result["result"]);
        }

        [Fact]
        public async Task Waiting_on_the_debugger_is_not_going_round_in_circles()
        {
            var tools = new[] { Ide("debugState") };
            var run = await RunAsync(m =>
            {
                for (var i = 0; i < RepeatGuard.WanderStopAt + 5; i++) m.ToolCall("mcp__visualstudio__debugState", new JObject());
                m.Text("paused at the breakpoint");
            }, "Debug the test", tools, false);

            Assert.Equal("paused at the breakpoint", (string)run.Result["result"]);
        }

        [Fact]
        public async Task A_model_that_stops_with_items_left_on_its_to_do_list_is_sent_back_to_work()
        {
            var todos = new JArray(
                new JObject { ["content"] = "Fix the first group", ["status"] = "completed", ["activeForm"] = "Fixing" },
                new JObject { ["content"] = "Fix the second group", ["status"] = "pending", ["activeForm"] = "Fixing" });
            var run = await RunAsync(m =>
            {
                m.ToolCall("TodoWrite", new JObject { ["todos"] = todos });
                m.Text("Done the first group. Still to do: the second group.");
                m.ToolCall("TodoWrite", new JObject { ["todos"] = new JArray(todos.Select(t => { var c = (JObject)t.DeepClone(); c["status"] = "completed"; return c; })) });
                m.Text("All fixed");
            }, "Fix all the tests", new AgentTool[0], false);

            Assert.Equal("All fixed", (string)run.Result["result"]);
            var nudge = run.Model.Requests[2]["messages"].Last()["content"].ToString();
            Assert.Contains("Fix the second group", nudge);
        }

        [Fact]
        public async Task A_model_that_stops_with_items_left_is_sent_back_only_a_few_times()
        {
            var todos = new JArray(new JObject { ["content"] = "Fix it", ["status"] = "pending", ["activeForm"] = "Fixing" });
            var run = await RunAsync(m =>
            {
                m.ToolCall("TodoWrite", new JObject { ["todos"] = todos });
                for (var i = 0; i < 10; i++) m.Text("I cannot");
            }, "Fix the test", new AgentTool[0], false);

            Assert.Equal("I cannot", (string)run.Result["result"]);
            Assert.Equal(1 + 1 + NativeAgentSession.MaxTodoNudges, run.Model.Requests.Count);
        }

        [Fact]
        public async Task A_model_that_reads_again_what_it_already_read_is_nudged_and_then_stopped()
        {
            var names = Enumerable.Range(0, 12).Select(i => "read" + i).ToList();
            var tools = names.Select(n => Ide(n)).ToList();
            var run = await RunAsync(m =>
            {
                for (var round = 0; round < 12; round++) foreach (var n in names) m.ToolCall("mcp__visualstudio__" + n, new JObject());
                m.Text("never");
            }, "Fix the tests", tools, false);

            Assert.Contains(run.Results, r => r != null && r.Contains("read in a row of something you had already read"));
            Assert.Contains("times in a row things it had already read", (string)run.Result["result"]);
        }

        [Fact]
        public async Task Reads_that_are_not_run_because_they_repeat_also_count_as_wandering()
        {
            // As Gemma did: new reads mixed with the same ones again (those are answered without running).
            var names = Enumerable.Range(0, 12).Select(i => "read" + i).ToList();
            var tools = names.Select(n => Ide(n)).ToList();
            var run = await RunAsync(m =>
            {
                for (var round = 0; round < 6; round++) foreach (var n in names) for (var k = 0; k < RepeatGuard.NudgeAt; k++) m.ToolCall("mcp__visualstudio__" + n, new JObject());
                m.Text("never");
            }, "Fix the build", tools, false);

            Assert.Contains("times in a row things it had already read", (string)run.Result["result"]);
        }

        [Fact]
        public async Task A_model_that_repeats_the_same_call_is_nudged_and_then_stopped()
        {
            Create("note.txt", "hello");
            var model = new NativeAgentTests.ScriptedModel();
            for (var i = 0; i < 80; i++) model.ToolCall("Read", new JObject { ["file_path"] = "note.txt" });
            model.Text("never reached");
            var home = Directory.CreateDirectory(Path.Combine(_folder, "home")).FullName;
            var session = new NativeAgentSession(new NativeAgentOptions
            {
                Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://model.test", Model = "test-model" },
                WorkingDirectory = _folder,
                Home = home,
                Handler = model,
                Tools = BuiltinTools.All(),
            });
            var messages = new BlockingCollection<JObject>();
            session.MessageReceived += messages.Add;
            session.Start();
            await session.SendUserTextAsync("Read note.txt");
            var results = new List<string>();
            JObject result = null;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                {
                    if ((string)message["type"] == "user")
                        results.AddRange(message["message"]["content"].Select(c => (string)c["content"]));
                    if ((string)message["type"] == "result") { result = message; break; }
                }
            session.Dispose();

            Assert.Contains("hello", results[0]);
            Assert.Contains("hello", results[1]);
            Assert.StartsWith("Not run: you already called Read", results[2]);
            // Before stopping it is summarized and sent another way, a few times.
            Assert.Equal(NativeAgentSession.MaxRecoveries, model.Requests.Count(r => r["tools"] != null && r["messages"].Last.ToString().Contains("You were going round in circles")));
            Assert.Contains("Stopped: the model kept calling Read", (string)result["dilan_note"]);
            Assert.Null(model.Requests.Last()["tools"]);   // the last one asks for a summary, without tools
        }
    }
}
