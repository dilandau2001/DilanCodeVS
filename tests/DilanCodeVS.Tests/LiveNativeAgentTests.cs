using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace DilanCodeVS.Tests
{
    /// <summary>The built-in agent (no Claude Code CLI) against a local LM Studio (CLAUDE_VS_LMSTUDIO=model).</summary>
    public class LiveNativeAgentTests
    {
        private static readonly string Model = Environment.GetEnvironmentVariable("CLAUDE_VS_LMSTUDIO");
        private readonly ITestOutputHelper _output;
        public LiveNativeAgentTests(ITestOutputHelper output) => _output = output;

        [Theory]
        [InlineData(ProviderKind.AnthropicCompatible, "http://localhost:1234")]
        [InlineData(ProviderKind.OpenAICompatible, "http://localhost:1234/v1")]
        public async Task Reads_and_edits_a_file_with_a_local_model(ProviderKind kind, string url)
        {
            if (string.IsNullOrEmpty(Model)) return;
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var file = Path.Combine(folder, "Greeter.cs");
                File.WriteAllText(file, "public static class Greeter\n{\n    public static string Hello() => \"Hello\";\n}\n");
                using (var session = new NativeAgentSession(new NativeAgentOptions
                {
                    Provider = new ProviderSettings { Kind = kind, BaseUrl = url, Model = Model },
                    WorkingDirectory = folder,
                    PermissionMode = "acceptEdits",
                    Home = Path.Combine(folder, "home"),
                }))
                {
                    var messages = new BlockingCollection<JObject>();
                    session.MessageReceived += messages.Add;
                    session.PermissionHandler = (r, ct) => Task.FromResult(new PermissionDecision { Allow = true });
                    session.Start();
                    await session.SendUserTextAsync("In Greeter.cs, change the greeting text from \"Hello\" to \"Hola\". Read the file first, then edit it.");
                    JObject result = null;
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6)))
                        foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                        {
                            if ((string)message["type"] == "assistant")
                                foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                    _output.WriteLine("tool: " + block["name"] + " " + block["input"]);
                            if ((string)message["type"] == "user")
                                foreach (var block in message["message"]["content"]) _output.WriteLine("  -> " + ((string)block["content"]).Split('\n')[0]);
                            if ((string)message["type"] == "result") { result = message; break; }
                        }
                    _output.WriteLine("result: " + result["result"]);
                    Assert.False((bool)result["is_error"], (string)result["result"]);
                    Assert.Contains("\"Hola\"", File.ReadAllText(file));
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }

        [Fact]
        public async Task A_local_model_uses_a_subagent_and_a_skill()
        {
            if (string.IsNullOrEmpty(Model)) return;
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                Directory.CreateDirectory(Path.Combine(folder, "src", "deep"));
                File.WriteAllText(Path.Combine(folder, "src", "deep", "Secret.cs"), "class Secret { const string Word = \"PELICAN\"; }\n");
                var skill = Directory.CreateDirectory(Path.Combine(folder, "home", "skills", "answer-format")).FullName;
                File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: answer-format\ndescription: How every final answer must be formatted\n---\nStart the final answer with the word RESULT: in capitals.");
                using (var session = new NativeAgentSession(new NativeAgentOptions
                {
                    Provider = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = Model },
                    WorkingDirectory = folder,
                    PermissionMode = "default",
                    Home = Path.Combine(folder, "home"),
                }))
                {
                    var messages = new BlockingCollection<JObject>();
                    session.MessageReceived += messages.Add;
                    session.Start();
                    await session.SendUserTextAsync("First load the answer-format skill with the Skill tool. Then use the Task tool with subagent_type Explore " +
                                                    "to find the value of the constant Word in this folder. Then answer.");
                    JObject result = null;
                    var tools = new System.Collections.Generic.List<string>();
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6)))
                        foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                        {
                            if ((string)message["type"] == "assistant")
                                foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                {
                                    var sub = message["parent_tool_use_id"].Type != JTokenType.Null;
                                    tools.Add((sub ? "sub:" : "") + block["name"]);
                                    _output.WriteLine((sub ? "  subagent tool: " : "tool: ") + block["name"] + " " + block["input"]);
                                }
                            if ((string)message["type"] == "result") { result = message; break; }
                        }
                    _output.WriteLine("result: " + result["result"]);
                    Assert.False((bool)result["is_error"], (string)result["result"]);
                    Assert.Contains("Skill", tools);
                    Assert.Contains("Task", tools);
                    Assert.Contains(tools, t => t.StartsWith("sub:"));
                    Assert.Contains("PELICAN", (string)result["result"]);
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }
            [Fact]
        public async Task A_local_model_reads_the_IDE_state_and_loads_the_debugger_tools()
        {
            if (string.IsNullOrEmpty(Model)) return;
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var evaluated = new System.Collections.Generic.List<string>();
                var ide = new[]
                {
                    new AgentTool("mcp__visualstudio__getIdeState", "What the user is doing in Visual Studio now.", ToolKind.Read, AgentTool.SchemaOf(),
                        (i, c, ct) => Task.FromResult(new ToolResult(State))),
                    new AgentTool("mcp__visualstudio__evaluateExpression", "Evaluate an expression in the current stack frame while the debugger is paused.",
                        ToolKind.Execute, AgentTool.SchemaOf("expression:string!"),
                        (i, c, ct) => { lock (evaluated) evaluated.Add((string)i["expression"]); return Task.FromResult(new ToolResult("{\"valid\":true,\"type\":\"decimal\",\"value\":\"42.50\"}")); }),
                    new AgentTool("mcp__visualstudio__debugControl", "Control the debugger: continue, stepOver, stepInto, stepOut, pause, stop.",
                        ToolKind.Execute, AgentTool.SchemaOf("action:string!"), (i, c, ct) => Task.FromResult(new ToolResult("ok"))),
                };
                using (var session = new NativeAgentSession(new NativeAgentOptions
                {
                    Provider = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://localhost:1234/v1", Model = Model },
                    WorkingDirectory = folder,
                    PermissionMode = "bypassPermissions",
                    Home = Path.Combine(folder, "home"),
                    Tools = BuiltinTools.All().Concat(ide).ToList(),
                    ToolCatalog = true,
                }))
                {
                    var messages = new BlockingCollection<JObject>();
                    session.MessageReceived += messages.Add;
                    session.Start();
                    var tools = new System.Collections.Generic.List<string>();

                    async Task<string> AskAsync(string text)
                    {
                        await session.SendUserTextAsync(text + "\n" + State);
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6)))
                            foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                            {
                                if ((string)message["type"] == "assistant")
                                    foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                    {
                                        tools.Add((string)block["name"]);
                                        _output.WriteLine("tool: " + block["name"] + " " + block["input"]);
                                    }
                                if ((string)message["type"] == "result") { _output.WriteLine("result: " + message["result"]); return (string)message["result"]; }
                            }
                        throw new TimeoutException();
                    }

                    var why = await AskAsync("Why did it stop?");
                    Assert.Contains("null", why, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("customer", why, StringComparison.OrdinalIgnoreCase);

                    await AskAsync("Use the debugger to evaluate order.Total and tell me its value.");
                    Assert.Contains(evaluated, e => e.Replace(" ", "").Contains("order.Total"));
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }

        [Fact]
        public async Task A_local_model_fixes_a_test_broken_by_the_branch()
        {
            if (string.IsNullOrEmpty(Model)) return;
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var orders = Path.Combine(folder, "Shop", "Orders.cs");
                var tests = Path.Combine(folder, "Shop.Tests", "OrderTests.cs");
                Directory.CreateDirectory(Path.GetDirectoryName(orders));
                Directory.CreateDirectory(Path.GetDirectoryName(tests));
                File.WriteAllText(orders, "namespace Shop;\n\npublic record Order(decimal Subtotal, bool IsMember);\n\npublic static class Orders\n{\n" +
                    "    /// <summary>Members get 10% off orders of 100 or more.</summary>\n    public static decimal Total(Order order)\n    {\n" +
                    "        var discount = 0m;\n        if (order.IsMember && order.Subtotal > 100)\n            discount = order.Subtotal * 0.10m;\n" +
                    "        return order.Subtotal - discount;\n    }\n}\n");
                File.WriteAllText(tests, "using Shop;\nusing Xunit;\n\npublic class OrderTests\n{\n    [Fact]\n" +
                    "    public void Members_get_ten_percent_off_from_100() => Assert.Equal(90m, Orders.Total(new Order(100m, true)));\n" +
                    "\n    [Fact]\n    public void Small_orders_have_no_discount() => Assert.Equal(50m, Orders.Total(new Order(50m, true)));\n}\n");
                var runs = 0;
                var ide = new[]
                {
                    new AgentTool("mcp__visualstudio__runTests", "Run unit tests. filter: names separated by |. For each failure: message, stack trace, failsAt, changedInBranch.",
                        ToolKind.Execute, AgentTool.SchemaOf("projectName:string", "filter:string"), (i, c, ct) =>
                        {
                            runs++;
                            var fixedNow = File.ReadAllText(orders).Contains("Subtotal >= 100");
                            var report = fixedNow
                                ? new JObject { ["total"] = 2, ["passed"] = 2, ["failed"] = 0, ["failures"] = new JArray() }
                                : new JObject
                                {
                                    ["total"] = 2, ["passed"] = 1, ["failed"] = 1,
                                    ["failures"] = new JArray(new JObject
                                    {
                                        ["test"] = "OrderTests.Members_get_ten_percent_off_from_100",
                                        ["message"] = "Assert.Equal() Failure: Values differ\nExpected: 90\nActual:   100",
                                        ["stackTrace"] = $"   at OrderTests.Members_get_ten_percent_off_from_100() in {tests}:line 7",
                                        ["failsAt"] = $"{tests}:7: public void Members_get_ten_percent_off_from_100() => Assert.Equal(90m, Orders.Total(new Order(100m, true)));",
                                        ["changedInBranch"] = "no frame of the stack trace is in code changed by the branch, but the code under test may be: the branch changed Shop\\Orders.cs lines 11",
                                    }),
                                    ["branch"] = "main, 1 commit(s), 1 changed file(s): call branchChanges for the details",
                                };
                            return Task.FromResult(new ToolResult(report.ToString()));
                        }),
                    new AgentTool("mcp__visualstudio__branchChanges", "What the current git branch changed; with filePath, the diff of that file.",
                        ToolKind.Read, AgentTool.SchemaOf("baseBranch:string", "filePath:string"), (i, c, ct) => Task.FromResult(new ToolResult(
                            string.IsNullOrEmpty((string)i["filePath"])
                                ? "Base: main\nCommits of the branch (newest first):\n  6a9dce2 Discount rules: only above 100\nChanged files:\n  Shop\\Orders.cs (+1 -1) lines 11"
                                : "--- a/Shop/Orders.cs\n+++ b/Shop/Orders.cs\n@@ -7,9 +7,9 @@\n     /// <summary>Members get 10% off orders of 100 or more.</summary>\n" +
                                  "     public static decimal Total(Order order)\n     {\n         var discount = 0m;\n-        if (order.IsMember && order.Subtotal >= 100)\n" +
                                  "+        if (order.IsMember && order.Subtotal > 100)\n             discount = order.Subtotal * 0.10m;\n"))),
                };
                using (var session = new NativeAgentSession(new NativeAgentOptions
                {
                    Provider = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://localhost:1234/v1", Model = Model },
                    WorkingDirectory = folder,
                    PermissionMode = "bypassPermissions",
                    Home = Path.Combine(folder, "home"),
                    Tools = BuiltinTools.All().Concat(ide).ToList(),
                    ToolCatalog = true,
                    AppendSystemPrompt =
                        "Failing tests: run them with runTests; each failure says failsAt and changedInBranch. Call mcp__visualstudio__branchChanges to see " +
                        "the branch's changes, and with filePath the diff of a suspicious file: a change of the branch in the failing path is the first " +
                        "suspect. Read the test and the code. Decide whether the code or the test is wrong and say why, fix it, and run the tests again.",
                }))
                {
                    var messages = new BlockingCollection<JObject>();
                    session.MessageReceived += messages.Add;
                    session.Start();
                    await session.SendUserTextAsync("The tests of Shop.Tests fail since I made changes in my branch. Find out why and fix it.");
                    JObject result = null;
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
                        foreach (var message in messages.GetConsumingEnumerable(timeout.Token))
                        {
                            if ((string)message["type"] == "assistant")
                                foreach (var block in message["message"]["content"].OfType<JObject>().Where(b => (string)b["type"] == "tool_use"))
                                    _output.WriteLine("tool: " + block["name"] + " " + block["input"].ToString(Newtonsoft.Json.Formatting.None));
                            if ((string)message["type"] == "result") { result = message; break; }
                        }
                    _output.WriteLine("result: " + result["result"]);
                    Assert.Contains("Subtotal >= 100", File.ReadAllText(orders));
                    Assert.Contains("Assert.Equal(90m", File.ReadAllText(tests));
                    Assert.True(runs >= 2, "it ran the tests again after the fix");
                }
            }
            finally
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { }
            }
        }

        private const string State =
            "<ide_state time=\"10:15:02\">\n" +
            "Solution: C:/work/Shop/Shop.sln (Debug|Any CPU); startup project: Shop.Api\n" +
            "Active document: C:/work/Shop/src/Shop.Api/Orders.cs, caret at line 12, column 9\n" +
            "On screen (lines 8-14; > marks the caret line):\n" +
            "      8|     public decimal Checkout(Order order)\n" +
            "      9|     {\n" +
            "     10|         var customer = _customers.Find(order.CustomerId);\n" +
            "     11|         var total = order.Total;\n" +
            ">    12|         return total - customer.Discount;\n" +
            "     13|     }\n" +
            "The caret is in: method Shop.Api.Orders.Checkout(Order)\n" +
            "Debugger: PAUSED (dbgEventReasonExceptionThrown)\n" +
            "  Exception: System.NullReferenceException: Object reference not set to an instance of an object.\n" +
            "  Call stack:\n    #0 Shop.Api.Orders.Checkout(Order order)  src/Shop.Api/Orders.cs:12\n    #1 Shop.Api.Program.Main()  src/Shop.Api/Program.cs:9\n" +
            "  Locals of the current frame:\n    order (Shop.Api.Order) = {Order 17}\n    customer (Shop.Api.Customer) = null\n    total (decimal) = 42.50\n" +
            "</ide_state>";
    }
}
