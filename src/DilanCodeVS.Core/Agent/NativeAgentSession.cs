using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    public sealed class NativeAgentOptions
    {
        public ProviderSettings Provider { get; set; }
        public string WorkingDirectory { get; set; }
        public string PermissionMode { get; set; } = "default";
        /// <summary>Empty: the model of the provider.</summary>
        public string Model { get; set; }
        public string ResumeSessionId { get; set; }
        /// <summary>When resuming, continue in a new conversation and leave the original untouched.</summary>
        public bool ForkSession { get; set; }
        public string AppendSystemPrompt { get; set; }
        public IReadOnlyList<AgentTool> Tools { get; set; }
        public bool ProtectSecrets { get; set; } = true;
        /// <summary>The files of the solution as Solution Explorer knows them, for the file tools (null: only the folders).</summary>
        public Func<SolutionIndex> Solution { get; set; }
        /// <summary>Folder with the user's CLAUDE.md, settings, skills, agents and commands, and where conversations are saved (projects\...).</summary>
        public string Home { get; set; }
        /// <summary>Folder whose plugins\installed_plugins.json lists the Claude Code plugins to load (usually ~/.claude). Null: none.</summary>
        public string PluginHome { get; set; }
        /// <summary>~/.claude.json: only its MCP servers are read. Null: none.</summary>
        public string UserConfigFile { get; set; }
        /// <summary>Output style name; null: the outputStyle of settings.json, or the default.</summary>
        public string OutputStyle { get; set; }
        /// <summary>Starts the conversation in a new git worktree of the working directory.</summary>
        public bool CreateWorktree { get; set; }
        /// <summary>Starts the MCP servers of .mcp.json, ~/.claude.json and plugins.</summary>
        public bool UseMcpServers { get; set; } = true;
        /// <summary>Runs the hooks of settings.json and plugins.</summary>
        public bool UseHooks { get; set; } = true;
        /// <summary>Tokens of context of the model; 0: 65536. The conversation is summarized at 75%.</summary>
        public int ContextWindow { get; set; }
        /// <summary>How much the model reasons: low, medium, high, xhigh or max (empty: the server's default). Sent as reasoning_effort.</summary>
        public string Effort { get; set; }
        /// <summary>
        /// Offer only the essential tools at first and the others by domain, when the model asks for them with
        /// LoadTools (debugger, code, testing...). A model starts with a dozen tools instead of fifty.
        /// </summary>
        public bool ToolCatalog { get; set; }
        /// <summary>
        /// When the model ends a turn in which it used tools, one short request asks whether what the user asked is done;
        /// if not, the model is sent back to work with the next step (small models stop to summarize what is still to do).
        /// </summary>
        public bool CheckDone { get; set; }
        /// <summary>For tests: answers the model requests instead of the network.</summary>
        public HttpMessageHandler Handler { get; set; }
        public Func<DateTime> Clock { get; set; } = () => DateTime.Now;
    }

    /// <summary>
    /// The built-in agent: calls the model, runs the tools and asks for permissions without the Claude Code CLI.
    /// It emits the same stream-json messages as the CLI (system init, stream_event, assistant, user, result),
    /// so the panel works unchanged.
    /// </summary>
    public sealed class NativeAgentSession : IAgentSession
    {
        // Fixing several tests with the debugger and long files easily takes hundreds of steps (the context is summarized on the way).
        private const int MaxSteps = 400;
        internal const int MaxTodoNudges = 2;
        /// <summary>Times a turn in which the model goes round in circles is summarized and sent another way before it is stopped.</summary>
        internal const int MaxRecoveries = 3;
        /// <summary>Times the model is sent back to work when it ends a turn without finishing what the user asked.</summary>
        internal const int MaxDoneChecks = 3;
        private const int MaxSubagentSteps = 50;
        private const string ExitPlanTool = "ExitPlanMode";
        private const string TaskTool = "Task";
        private const string SkillTool = "Skill";
        private static readonly string[] BuiltinCommands = { "compact", "context", "cost", "init", "review", "mcp", "agents", "skills", "hooks", "help" };

        private readonly NativeAgentOptions _options;
        private readonly object _gate = new object();
        private readonly List<JObject> _messages = new List<JObject>();
        private readonly Queue<JArray> _steering = new Queue<JArray>();
        private readonly List<(string messageId, Dictionary<string, string> originals)> _checkpoints = new List<(string, Dictionary<string, string>)>();
        private readonly HashSet<string> _alwaysAllowed = new HashSet<string>(StringComparer.Ordinal);
        private readonly ToolContext _context;
        private readonly McpManager _mcp = new McpManager();
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly JObject _totals = new JObject { ["input_tokens"] = 0, ["output_tokens"] = 0 };
        private AgentExtensions _extensions = new AgentExtensions();
        private ModelClient _client;

        /// <summary>The effort of the next requests: it changes without starting the conversation again.</summary>
        public string Effort
        {
            get => _options.Effort;
            set { _options.Effort = value; if (_client != null) _client.Effort = value; }
        }

        private string _sessionId;
        private string _mode;
        private string _model;
        private string _style;
        private bool _running;
        private bool _busy;
        private bool _initSent;
        /// <summary>Tool domains loaded with LoadTools (or by calling one of their tools).</summary>
        private readonly HashSet<string> _loadedDomains = new HashSet<string>(StringComparer.Ordinal);
        private bool _sessionStarted;
        private bool _worktreePending;
        private CancellationTokenSource _turn;
        private Dictionary<string, string> _currentCheckpoint;

        public NativeAgentSession(NativeAgentOptions options)
        {
            _options = options;
            _mode = string.IsNullOrEmpty(options.PermissionMode) ? "default" : options.PermissionMode;
            _model = string.IsNullOrEmpty(options.Model) ? options.Provider.Model : options.Model;
            _worktreePending = options.CreateWorktree;
            _context = new ToolContext
            {
                WorkingDirectory = options.WorkingDirectory,
                ReadBudget = () => ContextWindow,
                ProtectSecrets = options.ProtectSecrets,
                Solution = options.Solution,
                BeforeWrite = BeforeWriteAsync,
                TaskChanged = OnTaskChanged,
                Summarize = (system, text, ct) => _client.CompleteAsync(system, new JArray(new JObject { ["role"] = "user", ["content"] = text }), 2048, ct),
            };
        }

        public event Action<JObject> MessageReceived;
        /// <summary>Never raised: there is no process that could exit.</summary>
        public event Action<int, string> Exited { add { } remove { } }
        public Func<JObject, CancellationToken, Task<PermissionDecision>> PermissionHandler { get; set; }
        public Func<string, Task> BeforeEdit { get; set; }
        public bool IsRunning => _running;
        public string SessionId => _sessionId;
        public string WorkingDirectory => _options.WorkingDirectory;
        /// <summary>The conversation as sent to the model (for tests and diagnostics).</summary>
        public IReadOnlyList<JObject> Messages { get { lock (_gate) return _messages.ToList(); } }
        public AgentExtensions Extensions => _extensions;

        /// <summary>Context the local server loaded the model with (asked at the start of each turn: the user may reload it); 0 if unknown.</summary>
        private int _loadedContext;

        /// <summary>
        /// The model's window: set for the session, set in the provider, said by the server, or a default (a local server is
        /// usually loaded with little context; a company or cloud server has more).
        /// </summary>
        private int ContextWindow =>
            _options.ContextWindow > 0 ? _options.ContextWindow
            : _options.Provider?.ContextWindow > 0 ? _options.Provider.ContextWindow
            : _loadedContext > 0 ? _loadedContext
            : IsLocal(_options.Provider?.BaseUrl) ? 65536 : 128000;

        private static bool IsLocal(string baseUrl) =>
            Uri.TryCreate(baseUrl ?? "", UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// What the conversation takes of the window now, as the summary decides it: the larger of what the server counted for the
        /// last request and the estimate from the text (a server may not count it), plus the answer.
        /// </summary>
        private int ContextUsed(JObject answer = null) =>
            Measured(Sent()) + ((int?)answer?["usage"]?["output_tokens"] ?? 0);

        /// <summary>The request as it is sent now: with the tools the model is offered, not all of them (the others are not sent).</summary>
        private JObject Sent() => Request(OfferedTools(Tools));

        /// <summary>The tools of the session: the given ones, WebFetch and the others, Skill, Task and those of the MCP servers.</summary>
        private IReadOnlyList<AgentTool> Tools
        {
            get
            {
                var tools = new List<AgentTool>(_options.Tools ?? BuiltinTools.All());
                foreach (var tool in MoreTools.All().Concat(SessionTools()).Concat(_mcp.Tools()))
                    if (tools.All(t => t.Name != tool.Name)) tools.Add(tool);
                return tools;
            }
        }

        private IEnumerable<AgentTool> SessionTools()
        {
            if (_extensions.Skills.Count > 0)
                yield return new AgentTool(SkillTool,
                    "Load a skill: instructions (and the folder of its files) for a kind of task. skill is its name from the list in the system prompt; args, optional text for it.",
                    ToolKind.Read, AgentTool.SchemaOf("skill:string!", "args:string"), (input, context, ct) => Task.FromResult(LoadSkill(input)));
            yield return new AgentTool(TaskTool,
                "Start a subagent that does a task on its own with the tools and returns a report. Use it for broad searches, research and independent pieces of work. " +
                "description: 3-5 words; prompt: the complete task (the subagent does not see this conversation); subagent_type: one of the subagents in the system prompt (default general-purpose); " +
                "run_in_background: start it and go on, its report arrives later.",
                ToolKind.Read, AgentTool.SchemaOf("description:string!", "prompt:string!", "subagent_type:string", "run_in_background:boolean"), null);
        }

        public void Start()
        {
            _client = new ModelClient(_options.Provider, _options.Handler) { Effort = _options.Effort };
            // Like Claude Code: the chat says that the server is busy and when it tries again.
            _client.Retrying = text => Emit(new JObject { ["type"] = "system", ["subtype"] = "api_retry", ["message"] = text, ["session_id"] = _sessionId });
            _sessionId = !string.IsNullOrEmpty(_options.ResumeSessionId) && !_options.ForkSession ? _options.ResumeSessionId : Guid.NewGuid().ToString();
            if (!string.IsNullOrEmpty(_options.ResumeSessionId)) LoadHistory(_options.ResumeSessionId);
            if (!_worktreePending) LoadExtensions(true);
            _running = true;
        }

        private void LoadExtensions(bool startServers)
        {
            _extensions = AgentExtensions.Load(_options.WorkingDirectory, _options.Home, _options.PluginHome, _options.UserConfigFile);
            if (_style == null) _style = _options.OutputStyle ?? _extensions.OutputStyleSetting ?? "default";
            if (startServers && _options.UseMcpServers && _extensions.McpServers.Count > 0)
                _mcp.Start(_extensions.McpServers, _options.WorkingDirectory);
        }

        public Task<JObject> InitializeAsync()
        {
            var commands = new JArray(BuiltinCommands.Select(c => new JObject { ["name"] = c, ["description"] = Describe(c) }));
            foreach (var command in Instructions.Commands(_options.WorkingDirectory, _options.Home, _extensions.CommandFolders))
                commands.Add(new JObject { ["name"] = command.Name, ["description"] = command.Description ?? "" });
            foreach (var skill in _extensions.Skills)
                if (commands.All(c => !string.Equals((string)c["name"], skill.Name, StringComparison.OrdinalIgnoreCase)))
                    commands.Add(new JObject { ["name"] = skill.Name, ["description"] = skill.Description ?? "" });
            return Task.FromResult(new JObject
            {
                ["commands"] = commands,
                ["models"] = new JArray(),
                ["output_style"] = _style ?? "default",
                ["available_output_styles"] = new JArray(new[] { "default" }.Concat(_extensions.OutputStyles.Select(s => s.Name))),
                ["engine"] = "native",
            });
        }

        private static string Describe(string command)
        {
            switch (command)
            {
                case "compact": return "Summarize the conversation to free context";
                case "context": return "How much of the model's context is used";
                case "cost": return "Tokens used in this conversation";
                case "init": return "Write a CLAUDE.md with what an agent needs to know about this code base";
                case "review": return "Review the uncommitted changes";
                case "mcp": return "MCP servers and their state";
                case "agents": return "Subagents the Task tool can start";
                case "skills": return "Skills the agent can load";
                case "hooks": return "Hooks that run on this conversation";
                default: return "What the built-in agent can do";
            }
        }

        // ---------- turns ----------

        public Task SendUserTextAsync(string text) => SendUserMessageAsync(new JArray(new JObject { ["type"] = "text", ["text"] = text }));

        public Task SendUserMessageAsync(JArray content, string messageId = null)
        {
            if (!_running) throw new InvalidOperationException("The agent is not running.");
            messageId = messageId ?? Guid.NewGuid().ToString();
            lock (_gate)
            {
                // A message sent during a turn steers it: it goes in before the next model call.
                if (_busy)
                {
                    _steering.Enqueue(content);
                    return Task.CompletedTask;
                }
                _busy = true;
                _turn = new CancellationTokenSource();
            }
            var token = _turn.Token;
            _ = Task.Run(() => RunTurnAsync(content, messageId, token));
            return Task.CompletedTask;
        }

        private async Task RunTurnAsync(JArray content, string messageId, CancellationToken ct)
        {
            var started = Stopwatch.StartNew();
            var steps = 0;
            var lastText = "";
            var usage = new JObject { ["input_tokens"] = 0, ["output_tokens"] = 0 };
            try
            {
                if (_worktreePending)
                {
                    _worktreePending = false;
                    var folder = await GitWorktree.CreateAsync(_options.WorkingDirectory, _options.Clock()).ConfigureAwait(false);
                    _options.WorkingDirectory = folder;
                    _context.WorkingDirectory = folder;
                    LoadExtensions(true);
                }
                else LoadExtensions(false);
                SendInit();
                await _mcp.ReadyAsync().ConfigureAwait(false);
                // A local model may be loaded with less context than 64k (LM Studio): summarize before it overflows.
                var loaded = await _client.LoadedContextAsync(_model, ct).ConfigureAwait(false);
                if (loaded > 0) _loadedContext = loaded;

                var text = FirstText(content);
                if (text != null && text.StartsWith("/", StringComparison.Ordinal))
                {
                    var handled = await CommandAsync(text, ct).ConfigureAwait(false);
                    if (handled.done)
                    {
                        Result(handled.text, false, started, steps, usage);
                        return;
                    }
                    content = new JArray(new JObject { ["type"] = "text", ["text"] = handled.text });
                    text = handled.text;
                }

                // Hooks: SessionStart once, then UserPromptSubmit, which may block the prompt or add context.
                if (!_sessionStarted)
                {
                    _sessionStarted = true;
                    var start = await HookAsync("SessionStart", string.IsNullOrEmpty(_options.ResumeSessionId) ? "startup" : "resume",
                        new JObject { ["source"] = string.IsNullOrEmpty(_options.ResumeSessionId) ? "startup" : "resume" }, ct).ConfigureAwait(false);
                    if (start.Context != null) content.Add(new JObject { ["type"] = "text", ["text"] = start.Context });
                }
                var submit = await HookAsync("UserPromptSubmit", null, new JObject { ["prompt"] = text ?? "" }, ct).ConfigureAwait(false);
                if (submit.Block || submit.Stop)
                {
                    Result("A hook blocked the prompt: " + (submit.Reason ?? submit.StopReason ?? ""), true, started, steps, usage);
                    return;
                }
                if (submit.Context != null) content.Add(new JObject { ["type"] = "text", ["text"] = submit.Context });

                lock (_gate)
                {
                    _currentCheckpoint = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _checkpoints.Add((messageId, _currentCheckpoint));
                }
                AddMessage(new JObject { ["role"] = "user", ["content"] = content }, messageId);
                LoadDomainsNamedIn(text);
                if (!string.IsNullOrWhiteSpace(text)) lock (_gate) _requests.Add(Cut(text.Trim(), 1500));

                var stopHookActive = false;
                string stopNote = null;
                var answered = false;
                var repeats = new RepeatGuard();
                var loops = 0;
                var forceTool = false;
                var todosAtStart = _context.Todos;
                var todoNudges = 0;
                var recoveries = 0;
                var doneChecks = 0;
                var usedTools = false;
                var overflowRetried = false;
                _userWrote = false;
                _reasonAsked = false;
                string failedCheck = null;
                var failedCheckTold = false;
                var required = RequiredTool;
                var requiredTold = false;
                // After a build or test run passes: how many calls only looked at things since (null: none passed, or it edited again).
                int? readsSincePass = null;
                var passTold = false;
                while (steps < MaxSteps)
                {
                    ct.ThrowIfCancellationRequested();
                    DrainSteering();
                    await CompactIfNeededAsync(false, ct).ConfigureAwait(false);
                    steps++;

                    var assistantId = Guid.NewGuid().ToString();
                    var all = Tools;
                    var offered = OfferedTools(all);
                    // Every tool can run (a call to one not offered yet loads its domain); the model sees the offered ones.
                    var tools = offered.Concat(all.Where(t => offered.All(o => o.Name != t.Name))).ToList();
                    var loop = new LoopDetector();
                    var request = Request(offered);
                    _sentEstimate = EstimateTokens(request);
                    // After a loop the model said what to do but did not do it: this time it must call a tool.
                    if (forceTool && request["tools"] is JArray offeredTools && offeredTools.Count > 0) request["tool_choice"] = new JObject { ["type"] = "any" };
                    forceTool = false;
                    JObject message;
                    try
                    {
                    message = await _client.StreamAsync(request, e =>
                    {
                        Emit(new JObject
                        {
                            ["type"] = "stream_event",
                            ["event"] = e,
                            ["session_id"] = _sessionId,
                            ["parent_tool_use_id"] = null,
                            ["uuid"] = Guid.NewGuid().ToString(),
                        });
                        if ((string)e["type"] == "content_block_delta")
                            loop.Add((string)e["delta"]?["text"] ?? (string)e["delta"]?["thinking"]);
                    }, () => loop.Looping, ct).ConfigureAwait(false);
                    }
                    catch (ModelException ex) when (!overflowRetried && IsContextOverflow(ex))
                    {
                        // The conversation no longer fits the model (the estimate fell short): summarize it and try again, once.
                        overflowRetried = true;
                        await CompactIfNeededAsync(false, ct, overflow: true).ConfigureAwait(false);
                        steps--;
                        continue;
                    }
                    overflowRetried = false;
                    Count(usage, message);
                    WrittenEdits(message, request["tool_choice"] != null);
                    var circling = (string)message["stop_reason"] == "loop";
                    if (circling)
                    {
                        // Only the start of the looping text stays in the conversation.
                        foreach (var block in message["content"].OfType<JObject>())
                        {
                            if (block["text"] != null) block["text"] = LoopDetector.Shorten((string)block["text"]);
                            if (block["thinking"] != null) block["thinking"] = LoopDetector.Shorten((string)block["thinking"]);
                        }
                        message["stop_reason"] = "end_turn";
                    }

                    Emit(new JObject
                    {
                        ["type"] = "assistant",
                        ["message"] = message,
                        // The panel's context meter: this model's window, not Claude's 200k (it summarizes at 75% of it).
                        ["context_window"] = ContextWindow,
                        ["context_tokens"] = ContextUsed(message),
                        ["session_id"] = _sessionId,
                        ["parent_tool_use_id"] = null,
                        ["uuid"] = assistantId,
                    });
                    var kept = Kept(message);
                    AddMessage(new JObject { ["role"] = "assistant", ["content"] = kept }, assistantId);

                    var said = string.Concat(kept.Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                    said = EchoedIdeState.Replace(said, "").Trim();
                    if (said.Length > 0) lastText = said;
                    answered = said.Length > 0;
                    if (circling)
                    {
                        // Small models reconsider again and again and never act: stop it and ask for a decision, once.
                        if (++loops >= 2)
                        {
                            var why = "Stopped: the model kept going round in circles (" + loop.Reason + ") without acting. " +
                                      "Try a more concrete request, or a bigger model.";
                            if (recoveries < MaxRecoveries)
                            {
                                recoveries++;
                                await RecoverAsync("it kept reconsidering without acting (" + loop.Reason + ")", ct).ConfigureAwait(false);
                                loops = 0;
                                repeats = new RepeatGuard();
                                forceTool = true;
                                continue;
                            }
                            stopNote = why;
                            break;
                        }
                        AddMessage(new JObject
                        {
                            ["role"] = "user",
                            ["content"] = new JArray(new JObject
                            {
                                ["type"] = "text",
                                ["text"] = "[Dilan] Your answer was stopped because " + loop.Reason + ". Do not reconsider again: you already have " +
                                           "the information you need. Decide now, say your decision and why in one or two sentences, and act on it " +
                                           "(call the tool or make the edit), or answer the user.",
                            }),
                        }, Guid.NewGuid().ToString());
                        forceTool = true;
                        continue;
                    }
                    var calls = kept.OfType<JObject>().Where(b => (string)b["type"] == "tool_use").ToList();
                    // What it said before its calls: the why of an edit, when the edit itself does not say it.
                    _saidBeforeTools = kept.OfType<JObject>().Where(b => (string)b["type"] == "text").Sum(b => ((string)b["text"] ?? "").Trim().Length) >= 20;
                    if (calls.Count == 0)
                    {
                        // A Stop hook may send the agent back to work, once.
                        var stop = await HookAsync("Stop", null, new JObject { ["stop_hook_active"] = stopHookActive }, ct).ConfigureAwait(false);
                        if (stop.Block && !stopHookActive && !stop.Stop)
                        {
                            stopHookActive = true;
                            AddMessage(new JObject { ["role"] = "user", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "Stop hook: " + (stop.Reason ?? "continue") }) }, Guid.NewGuid().ToString());
                            continue;
                        }
                        // It wrote a to-do list in this turn and stops with items left (it summarizes what is still to do): back to work.
                        // The user rejected an action with a question or a request: the reply is for them, not a stop to undo.
                        if (_userWrote) break;
                        var pending = PendingTodos(todosAtStart);
                        if (pending.Count > 0 && todoNudges < MaxTodoNudges)
                        {
                            todoNudges++;
                            AddMessage(new JObject
                            {
                                ["role"] = "user",
                                ["content"] = new JArray(new JObject
                                {
                                    ["type"] = "text",
                                    ["text"] = "[Dilan] Your to-do list still has items that are not done: " + string.Join("; ", pending) +
                                               ". Do not stop to summarize: continue with the next one now (call the tools). Stop only if you " +
                                               "need something from the user, and then say what.",
                                }),
                            }, Guid.NewGuid().ToString());
                            continue;
                        }
                        // The turn has to leave something with a tool (a review: its findings next to the lines) and it did not.
                        if (required != null && !requiredTold)
                        {
                            requiredTold = true;
                            Nudge("[Dilan] You have not called " + required + ". Call it now with what you found (the user sees it next to " +
                                  "the code, not only in your answer), then end with your answer.");
                            continue;
                        }
                        // Its last build or test run failed and it stops: once, so it fixes it or says so plainly instead of "it passes".
                        if (failedCheck != null && !failedCheckTold)
                        {
                            failedCheckTold = true;
                            Nudge("[Dilan] " + failedCheck + " Fix it and run it again; if you stop without fixing it, say plainly in your " +
                                  "answer that it still fails and why. Never say it passes or builds unless the last run says so.");
                            continue;
                        }
                        // It used tools and stops: ask whether what the user asked is done; if not, back to work with the next step.
                        if (_options.CheckDone && usedTools && doneChecks < MaxDoneChecks)
                        {
                            doneChecks++;
                            var next = await NotDoneAsync(said, ct).ConfigureAwait(false);
                            if (next != null)
                            {
                                Nudge("[Dilan] What the user asked is not finished yet: " + next + " Continue now (call the tools); if a tool fails, " +
                                      "get the same in another way. Stop only when it is done, or when you need something only the user can give (then ask for it).");
                                continue;
                            }
                        }
                        break;
                    }
                    usedTools = true;

                    var results = new JArray();
                    string stuck = null;
                    foreach (var call in calls)
                    {
                        ct.ThrowIfCancellationRequested();
                        var repeated = repeats.Check(call, tools);
                        if (repeated.StopWith != null) stuck = repeated.StopWith;
                        var result = repeated.Reply ?? await RunToolAsync(call, tools, null, ct).ConfigureAwait(false);
                        if (repeated.Reply == null) repeats.Record(call, tools, result);
                        results.Add(result);
                        if (required != null && ((string)call["name"] ?? "").EndsWith(required, StringComparison.Ordinal)) required = null;
                        var check = FailedCheck((string)call["name"], result["content"]?.Type == JTokenType.String ? (string)result["content"] : null);
                        if (check != null) failedCheck = check.Length == 0 ? null : check;
                        if (check != null) readsSincePass = check.Length == 0 ? 0 : (int?)null;
                        else if (readsSincePass != null && check == null)
                            readsSincePass = tools.FirstOrDefault(t => t.Name == (string)call["name"])?.Kind is ToolKind k && k != ToolKind.Read && (bool?)result["is_error"] != true
                                ? (int?)null : readsSincePass + 1;
                        // Progress (an edit, a command that ran): an earlier loop no longer counts towards stopping.
                        if (repeated.Reply == null && (bool?)result["is_error"] != true &&
                            tools.FirstOrDefault(t => t.Name == (string)call["name"])?.Kind is ToolKind kind && kind != ToolKind.Read)
                            loops = 0;
                    }
                    // Its check passed and it keeps looking around without changing anything (a weaker model can go on for an hour).
                    if (readsSincePass >= PassedLooking && !passTold)
                    {
                        passTold = true;
                        results.Add(new JObject { ["type"] = "text", ["text"] = PassedNote });
                    }
                    var resultsId = Guid.NewGuid().ToString();
                    Emit(new JObject
                    {
                        ["type"] = "user",
                        ["message"] = new JObject { ["role"] = "user", ["content"] = results },
                        ["session_id"] = _sessionId,
                        ["parent_tool_use_id"] = null,
                        ["uuid"] = resultsId,
                    });
                    AddMessage(new JObject { ["role"] = "user", ["content"] = results }, resultsId);
                    if (stuck != null)
                    {
                        if (recoveries < MaxRecoveries)
                        {
                            // Summarize (what failed stays written down) and send it another way, instead of ending the turn.
                            recoveries++;
                            await RecoverAsync(stuck.Replace("Stopped: the model", "it").Replace(" Try rephrasing the request, or a bigger model.", "")
                                .Replace(" Try a more concrete request (for example naming the tool to use), or a bigger model.", ""), ct).ConfigureAwait(false);
                            repeats = new RepeatGuard();
                            continue;
                        }
                        stopNote = stuck;
                        break;
                    }
                }
                if (steps >= MaxSteps) stopNote = $"Stopped after {MaxSteps} steps.";
                // Stopped by Dilan, or ended without a word: what it found so far, so the turn never ends in silence.
                if (stopNote != null || !answered)
                    lastText = await ClosingSummaryAsync(lastText, stopNote, ct).ConfigureAwait(false);
                Result(lastText, false, started, steps, usage, null, stopNote);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Result("", false, started, steps, usage, "interrupted");
            }
            catch (OperationCanceledException)
            {
                // Not the user's Stop: something timed out. The turn must not end without a word.
                Result("The turn stopped because an operation timed out (the model server or a tool did not answer in time). " +
                       "Send the request again, or a smaller one.", true, started, steps, usage);
            }
            catch (StopTurnException ex)
            {
                Result(ex.Message, false, started, steps, usage);
            }
            catch (Exception ex) when (ex is ModelException || ex is HttpRequestException || ex is IOException || ex is JsonException || ex is InvalidOperationException)
            {
                var message = ex is HttpRequestException ? "Could not reach the model server (" + _options.Provider.BaseUrl + "): " + Inner(ex) : ex.Message;
                if (ex is ModelException model && model.Status == 400 && ex.Message.IndexOf("context", StringComparison.OrdinalIgnoreCase) >= 0)
                    message += "\nThe model's context is too small for the conversation: load the model with a larger context, or set the context and Max output tokens of the provider.";
                Result(message, true, started, steps, usage);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is OutOfMemoryException))
            {
                // Any other failure (a bug) must not end the turn in silence either.
                Result("The turn stopped because of an unexpected error: " + ex.Message + " Write \"continue\" to go on from here.", true, started, steps, usage);
            }
            finally
            {
                lock (_gate)
                {
                    _busy = false;
                    _currentCheckpoint = null;
                }
            }
        }

        /// <summary>The items not done of the to-do list, if the model wrote it in this turn (TodoWrite replaces the list).</summary>
        private List<string> PendingTodos(JArray atStart) =>
            ReferenceEquals(_context.Todos, atStart) || _context.Todos == null
                ? new List<string>()
                : _context.Todos.OfType<JObject>()
                    .Where(t => (string)t["status"] != "completed" && (string)t["status"] != "cancelled")
                    .Select(t => (string)t["content"]).Where(c => !string.IsNullOrEmpty(c)).Take(5).ToList();

        private sealed class StopTurnException : Exception
        {
            public StopTurnException(string message) : base(message) { }
        }

        /// <summary>The estimate from the text of the last request of the conversation, to compare with what the server counted.</summary>
        private int _sentEstimate;

        /// <summary>Tokens the server counts for each token estimated from the text (code and JSON take more, prose less); 1 until a server says.</summary>
        private double _ratio = 1;

        /// <summary>The tokens a request takes: the estimate from its text, corrected by what the server counted for the last ones.</summary>
        private int Measured(JObject request) => (int)(EstimateTokens(request) * _ratio);

        private void Count(JObject usage, JObject message)
        {
            var input = (int?)message["usage"]?["input_tokens"] ?? 0;
            // Only the conversation's own requests: a subagent's have another context.
            if (input > 0 && usage != null)
            {
                if (_sentEstimate > 0) _ratio = Math.Max(0.5, Math.Min(2, (double)input / _sentEstimate));
            }
            foreach (var key in new[] { "input_tokens", "output_tokens" })
            {
                var value = (int?)message["usage"]?[key] ?? 0;
                if (usage != null) usage[key] = (int)usage[key] + value;
                lock (_gate) _totals[key] = (int)_totals[key] + value;
            }
        }

        /// <summary>Thinking stays out of the history: servers differ in how (and whether) they accept it back.</summary>
        private static JArray Kept(JObject message)
        {
            var kept = new JArray((message["content"] as JArray ?? new JArray()).OfType<JObject>().Where(b => (string)b["type"] == "text" || (string)b["type"] == "tool_use"));
            if (kept.Count == 0) kept.Add(new JObject { ["type"] = "text", ["text"] = "(no answer)" });
            return kept;
        }

        private static string Inner(Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }

        private static string FirstText(JArray content) =>
            content.OfType<JObject>().Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]).FirstOrDefault()?.TrimStart();

        /// <summary>
        /// When Dilan stopped the model, or the model ended without saying anything: one more request, without tools,
        /// for what it found and did and what is left, shown as its answer. Without it the turn ended in silence.
        /// </summary>
        private async Task<string> ClosingSummaryAsync(string lastText, string stopNote, CancellationToken ct)
        {
            var ask = (stopNote != null ? "[Dilan] You were stopped: " + stopNote + "\n" : "[Dilan] You ended without an answer.\n") +
                      "Do not call any tool. Tell the user in a few sentences what you found and what you did, what is still unknown or " +
                      "left to do, and what you would try next (another tool, or a fact the user could give you).";
            JArray messages;
            lock (_gate) messages = new JArray(_messages.Select(m => m.DeepClone()));
            var endsWithAssistant = messages.Last is JObject final && (string)final["role"] == "assistant";
            if (messages.Last is JObject last && (string)last["role"] == "user")
            {
                var content = last["content"] as JArray ?? new JArray(new JObject { ["type"] = "text", ["text"] = (string)last["content"] ?? "" });
                content.Add(new JObject { ["type"] = "text", ["text"] = ask });
                last["content"] = content;
            }
            else messages.Add(new JObject { ["role"] = "user", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = ask }) });
            string summary;
            try { summary = (await _client.CompleteAsync(SystemPrompt(false), messages, Math.Min(MaxTokens, 2048), ct).ConfigureAwait(false))?.Trim(); }
            catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested) { summary = null; }
            if (string.IsNullOrEmpty(summary))
                return string.IsNullOrEmpty(lastText) ? (stopNote ?? "The model ended without an answer.") : lastText;
            var id = Guid.NewGuid().ToString();
            var message = new JObject
            {
                ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
                ["type"] = "message",
                ["role"] = "assistant",
                ["model"] = _model,
                ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = summary }),
                ["stop_reason"] = "end_turn",
            };
            Emit(new JObject { ["type"] = "assistant", ["message"] = message, ["session_id"] = _sessionId, ["parent_tool_use_id"] = null, ["uuid"] = id, ["context_window"] = ContextWindow, ["context_tokens"] = ContextUsed() });
            // The history keeps user and assistant turns alternating.
            if (endsWithAssistant) AddMessage(new JObject { ["role"] = "user", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = ask }) }, Guid.NewGuid().ToString());
            AddMessage(new JObject { ["role"] = "assistant", ["content"] = message["content"] }, id);
            return summary;
        }

        private void DrainSteering()
        {
            lock (_gate)
            {
                while (_steering.Count > 0)
                {
                    var content = _steering.Dequeue();
                    var last = _messages.LastOrDefault();
                    // Roles must alternate: steering joins the last user message (usually tool results).
                    if (last != null && (string)last["role"] == "user") foreach (var block in content) ((JArray)last["content"]).Add(block);
                    else _messages.Add(new JObject { ["role"] = "user", ["content"] = content });
                    Save("user", new JObject { ["role"] = "user", ["content"] = content }, Guid.NewGuid().ToString());
                }
            }
        }

        private OutputStyle CurrentStyle =>
            _style == null || _style == "default" ? null : _extensions.OutputStyles.FirstOrDefault(s => string.Equals(s.Name, _style, StringComparison.OrdinalIgnoreCase));

        private string SystemPrompt(bool plan) =>
            Instructions.SystemPrompt(_options.WorkingDirectory, _options.Home, _options.AppendSystemPrompt, plan, _options.Clock(), _extensions, CurrentStyle)
            + DomainsSection();

        // ---------- tool catalog ----------

        /// <summary>The tools the model sees now: all, or with ToolCatalog the essential ones, the loaded domains and LoadTools.</summary>
        private IReadOnlyList<AgentTool> OfferedTools(IReadOnlyList<AgentTool> all)
        {
            if (!_options.ToolCatalog) return all;
            List<AgentTool> offered;
            bool pending;
            lock (_loadedDomains)
            {
                offered = all.Where(t => { var d = ToolDomains.Of(t.Name); return d == null || _loadedDomains.Contains(d); }).ToList();
                pending = all.Any(t => { var d = ToolDomains.Of(t.Name); return d != null && !_loadedDomains.Contains(d); });
            }
            if (pending) offered.Add(LoadToolsTool(all));
            return offered;
        }

        /// <summary>Domains with tools in this session and the names of their tools.</summary>
        private List<(string Domain, List<AgentTool> Tools)> Domains(IReadOnlyList<AgentTool> all) =>
            all.GroupBy(t => ToolDomains.Of(t.Name)).Where(g => g.Key != null)
                .OrderBy(g => { var i = ToolDomains.All.ToList().FindIndex(d => d.Name == g.Key); return i < 0 ? 100 : i; })
                .Select(g => (g.Key, g.ToList())).ToList();

        private static string ShortName(string tool)
        {
            var ide = "mcp__" + ClaudeSession.McpServerName + "__";
            return tool.StartsWith(ide, StringComparison.Ordinal) ? tool.Substring(ide.Length) : tool;
        }

        /// <summary>Loads the domains of the tools the user names ("run the tests with runTests"): the model may not think of LoadTools.</summary>
        private void LoadDomainsNamedIn(string text)
        {
            if (!_options.ToolCatalog || string.IsNullOrEmpty(text)) return;
            foreach (var tool in Tools)
            {
                var domain = ToolDomains.Of(tool.Name);
                if (domain == null) continue;
                var name = ShortName(tool.Name);
                if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![\w])" + System.Text.RegularExpressions.Regex.Escape(name) + @"(?![\w])", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    lock (_loadedDomains) _loadedDomains.Add(domain);
            }
        }

        private string DomainsSection()
        {
            if (!_options.ToolCatalog) return "";
            var all = Tools;
            List<(string Domain, List<AgentTool> Tools)> pending;
            lock (_loadedDomains) pending = Domains(all).Where(d => !_loadedDomains.Contains(d.Domain)).ToList();
            if (pending.Count == 0) return "";
            var text = new StringBuilder("\n\n# More tools\nOnly the essential tools are loaded. Before doing something of one of these domains, call LoadTools with its name " +
                                         "(several separated by commas) and its tools become available:\n");
            foreach (var domain in pending)
                text.Append("- ").Append(domain.Domain).Append(": ").Append(ToolDomains.SummaryOf(domain.Domain))
                    .Append(" (").Append(string.Join(", ", domain.Tools.Select(t => ShortName(t.Name)))).Append(")\n");
            return text.ToString();
        }

        private AgentTool LoadToolsTool(IReadOnlyList<AgentTool> all) => new AgentTool(ToolDomains.LoadToolsName,
            "Load the tools of one or more domains (see 'More tools' in the system prompt), for example debugger, code, testing. Without domain, lists the domains.",
            ToolKind.Read, AgentTool.SchemaOf("domain:string:Domain name, or several separated by commas"), (input, context, ct) =>
            {
                var domains = Domains(all);
                var asked = ((string)input["domain"] ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim()).ToList();
                if (asked.Count == 0)
                    return Task.FromResult(new ToolResult(string.Join("\n", domains.Select(d => $"- {d.Domain}: {ToolDomains.SummaryOf(d.Domain)}"))));
                var text = new StringBuilder();
                foreach (var name in asked)
                {
                    var domain = domains.FirstOrDefault(d => string.Equals(d.Domain, name, StringComparison.OrdinalIgnoreCase));
                    if (domain.Tools == null)
                    {
                        text.Append($"Unknown domain '{name}'. Domains: {string.Join(", ", domains.Select(d => d.Domain))}.\n");
                        continue;
                    }
                    lock (_loadedDomains) _loadedDomains.Add(domain.Domain);
                    text.Append($"Loaded {domain.Domain}:\n");
                    foreach (var tool in domain.Tools)
                    {
                        var parameters = (tool.Schema?["properties"] as JObject)?.Properties().Select(p => p.Name) ?? Enumerable.Empty<string>();
                        text.Append($"- {tool.Name}({string.Join(", ", parameters)}): {tool.Description}\n");
                    }
                }
                return Task.FromResult(new ToolResult(text.ToString().TrimEnd()));
            });

        /// <summary>
        /// The model wrote its change as a diff in the answer instead of calling Edit: the Edit calls it meant are added to
        /// the message and run as usual (permission, review with Keep or Undo). A looping answer that wrote them is no longer a loop.
        /// </summary>
        /// <param name="mustAct">The model was told to act now (after a loop): a diff it writes is meant to be applied.</param>
        private void WrittenEdits(JObject message, bool mustAct)
        {
            // Only when it is clear the model meant to apply it: a diff in an answer that proposes or reviews stays text.
            if (!mustAct && (string)message["stop_reason"] != "loop") return;
            if (_mode == "plan" || !(message["content"] is JArray content) || Tools.All(t => t.Name != "Edit")) return;
            if (content.OfType<JObject>().Any(b => (string)b["type"] == "tool_use")) return;
            var text = string.Concat(content.OfType<JObject>().Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
            var calls = TextEdits.Find(text, _context.ReadFiles, _context.WorkingDirectory);
            if (calls.Count == 0) return;
            if ((string)message["stop_reason"] == "loop")
                foreach (var block in content.OfType<JObject>())
                {
                    if (block["text"] != null) block["text"] = LoopDetector.Shorten((string)block["text"]);
                    if (block["thinking"] != null) block["thinking"] = LoopDetector.Shorten((string)block["thinking"]);
                }
            foreach (var call in calls) content.Add(call);
            message["stop_reason"] = "tool_use";
        }

        /// <summary>An &lt;ide_state&gt; block the model copied into its answer (small models do), with the code fence around it.</summary>
        private static readonly System.Text.RegularExpressions.Regex EchoedIdeState =
            new System.Text.RegularExpressions.Regex(@"(```[a-z]*\s*)?<ide_state[^>]*>[\s\S]*?</ide_state>(\s*```)?", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>The IDE state sent with each message: only the latest one matters, the earlier ones are replaced to save context.</summary>
        private static readonly System.Text.RegularExpressions.Regex IdeStateBlock =
            new System.Text.RegularExpressions.Regex(@"<ide_state[^>]*>[\s\S]*?</ide_state>", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// The messages with every IDE state but the latest one (in the user's text or a getIdeState result) replaced
        /// by a short note: each is up to 30k characters and only the current one describes the IDE.
        /// </summary>
        internal static JArray WithLatestIdeState(IEnumerable<JObject> messages)
        {
            var copy = new JArray(messages.Select(m => m.DeepClone()));
            var places = new List<(JObject Block, string Field)>();
            foreach (var block in copy.OfType<JObject>().Where(m => (string)m["role"] == "user")
                         .SelectMany(m => (m["content"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()))
            {
                var field = (string)block["type"] == "text" ? "text" : (string)block["type"] == "tool_result" && block["content"]?.Type == JTokenType.String ? "content" : null;
                if (field != null && ((string)block[field] ?? "").Contains("<ide_state")) places.Add((block, field));
            }
            foreach (var (block, field) in places.Take(Math.Max(0, places.Count - 1)))
                block[field] = IdeStateBlock.Replace((string)block[field], "<ide_state>(earlier state omitted: see the latest one)</ide_state>");
            return copy;
        }

        private JObject Request(IReadOnlyList<AgentTool> all = null)
        {
            var plan = _mode == "plan";
            var tools = new JArray((all ?? Tools).Where(t => !plan || t.Kind == ToolKind.Read).Select(t => t.Definition()));
            if (plan) tools.Add(new AgentTool(ExitPlanTool, "Present your plan to the user for approval. plan is the plan in Markdown.",
                ToolKind.Execute, AgentTool.SchemaOf("plan:string!"), null).Definition());
            var system = SystemPrompt(plan);
            lock (_gate)
            {
                return new JObject
                {
                    ["model"] = _model,
                    ["system"] = system,
                    ["messages"] = WithLatestIdeState(_messages),
                    ["tools"] = tools,
                    ["max_tokens"] = MaxTokens,
                };
            }
        }

        private int MaxTokens => _options.Provider.MaxOutputTokens > 0 ? _options.Provider.MaxOutputTokens : 8192;

        private void Result(string text, bool error, Stopwatch started, int steps, JObject usage, string subtype = null, string note = null)
        {
            Emit(new JObject
            {
                ["dilan_note"] = note,
                ["type"] = "result",
                ["subtype"] = subtype ?? (error ? "error_during_execution" : "success"),
                ["is_error"] = error,
                ["result"] = text ?? "",
                ["duration_ms"] = started.ElapsedMilliseconds,
                ["num_turns"] = steps,
                ["session_id"] = _sessionId,
                ["total_cost_usd"] = 0,
                ["usage"] = usage,
                ["modelUsage"] = new JObject { [_model ?? "model"] = new JObject { ["contextWindow"] = ContextWindow } },
            });
        }

        private void SendInit()
        {
            if (_initSent) return;
            _initSent = true;
            Emit(new JObject
            {
                ["type"] = "system",
                ["subtype"] = "init",
                ["session_id"] = _sessionId,
                ["cwd"] = _options.WorkingDirectory,
                ["model"] = _model,
                ["permissionMode"] = _mode,
                ["tools"] = new JArray(Tools.Select(t => t.Name)),
                ["output_style"] = _style,
                ["apiKeySource"] = "none",
                ["engine"] = "native",
            });
        }

        /// <summary>Sends a message to the listeners; one that fails must not stop the agent.</summary>
        private void Emit(JObject message)
        {
            var handlers = MessageReceived;
            if (handlers == null) return;
            foreach (Action<JObject> handler in handlers.GetInvocationList())
            {
                try { handler(message); }
                catch (Exception e) { System.Diagnostics.Trace.WriteLine("Dilan: a message listener failed: " + e); }
            }
        }

        // ---------- hooks ----------

        private Task<HookOutcome> HookAsync(string hookEvent, string matchValue, JObject payload, CancellationToken ct)
        {
            if (!_options.UseHooks || _extensions.Hooks.Count == 0) return Task.FromResult(new HookOutcome());
            payload["session_id"] = _sessionId;
            payload["transcript_path"] = TranscriptPath;
            payload["permission_mode"] = _mode;
            return HookRunner.RunAsync(_extensions.Hooks, hookEvent, matchValue, payload, _options.WorkingDirectory, ct);
        }

        // ---------- tools and permissions ----------

        /// <summary>
        /// The tool a name means: the same name, or written as the instructions and the answers of other tools call it
        /// ("searchCode" for "mcp__visualstudio__searchCode"), with another case, or with a prefix some models add
        /// ("functions.Read", "visualstudio.searchCode"); null when it is none or could be more than one.
        /// </summary>
        internal static string ResolveToolName(string name, IEnumerable<string> available)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var names = available.ToList();
            if (names.Contains(name)) return name;
            var bare = name.Trim();
            var dot = bare.LastIndexOf('.');
            if (dot >= 0) bare = bare.Substring(dot + 1);
            var slash = bare.LastIndexOf("__", StringComparison.Ordinal);
            if (slash >= 0) bare = bare.Substring(slash + 2);
            string Short(string full) { var i = full.LastIndexOf("__", StringComparison.Ordinal); return i >= 0 ? full.Substring(i + 2) : full; }
            var matches = names.Where(n => string.Equals(n, bare, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) matches = names.Where(n => string.Equals(Short(n), bare, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1) matches = matches.Where(n => n == bare || Short(n) == bare).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private async Task<JObject> RunToolAsync(JObject call, IReadOnlyList<AgentTool> tools, string parentId, CancellationToken ct)
        {
            var id = (string)call["id"];
            var name = (string)call["name"];
            var input = call["input"] as JObject ?? new JObject();
            JObject Reply(string text, bool error) => new JObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = id,
                ["content"] = text,
                ["is_error"] = error,
            };

            if (input["_invalid_json"] != null) return Reply("The tool input was not valid JSON. Call the tool again with a JSON object.", true);
            if (name == ExitPlanTool && parentId == null) return await ExitPlanAsync(input, Reply, ct).ConfigureAwait(false);
            // Models call a tool by the name the instructions use ("searchCode" for mcp__visualstudio__searchCode, "functions.Read").
            var resolved = ResolveToolName(name, tools.Select(t => t.Name));
            var tool = resolved == null ? null : tools.FirstOrDefault(t => t.Name == resolved);
            if (tool == null) return Reply($"Unknown tool {name}. Available: {string.Join(", ", tools.Select(t => t.Name))}.", true);
            name = tool.Name;
            var domainOfTool = ToolDomains.Of(name);
            lock (_loadedDomains)
            {
                if (domainOfTool != null) _loadedDomains.Add(domainOfTool);
                foreach (var follower in ToolDomains.FollowersOf(name)) _loadedDomains.Add(follower);
            }
            if (_mode == "plan" && tool.Kind != ToolKind.Read) return Reply("Plan mode: you may only read. Present your plan with ExitPlanMode.", true);
            if (BlockEdits != null && tool.Kind == ToolKind.Edit) return Reply(BlockEdits, true);
            // The user sees why next to the change: an edit without it is asked again once in the turn.
            if (!_reasonAsked && !_saidBeforeTools && (name == "Edit" || name == "MultiEdit" || name == "Write") && string.IsNullOrWhiteSpace((string)input["reason"]))
            {
                _reasonAsked = true;
                return Reply("Not applied: say why in reason (one or two sentences for the user: what causes the problem and why this change " +
                             "fixes it, or what the change is for) and call " + name + " again with the same change.", true);
            }

            var pre = await HookAsync("PreToolUse", name, new JObject { ["tool_name"] = name, ["tool_input"] = input.DeepClone() }, ct).ConfigureAwait(false);
            if (pre.Stop) throw new StopTurnException(pre.StopReason ?? "A hook stopped the agent.");
            if (pre.UpdatedInput != null) input = pre.UpdatedInput;
            var rule = pre.PermissionDecision ?? _extensions.Permissions.Decide(name, input, _options.WorkingDirectory);
            if (rule == "deny")
                return Reply(pre.PermissionDecision != null ? "A hook denied this action: " + (pre.Reason ?? "") : "A permission rule in settings.json denies this action.", true);
            if (rule == "ask" || (rule != "allow" && !Allowed(tool, input)))
            {
                _ = HookAsync("Notification", null, new JObject { ["message"] = "Dilan needs your permission to use " + name }, CancellationToken.None);
                var decision = await AskAsync(name, id, input, ct).ConfigureAwait(false);
                if (!decision.Allow)
                {
                    if (decision.UserMessage != null) _userWrote = true;
                    return Reply(decision.DenyMessage ?? "The user rejected this action.", true);
                }
                if (decision.UpdatedInput != null) input = decision.UpdatedInput;
                if (decision.UpdatedPermissions != null) lock (_gate) _alwaysAllowed.Add(name);
            }

            ToolResult result;
            try
            {
                result = name == TaskTool ? await RunSubagentAsync(input, id, ct).ConfigureAwait(false)
                    : await tool.RunAsync(input, _context, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // A time limit of the tool itself, not the user's Stop: the turn goes on with the reason.
            catch (OperationCanceledException) { return Reply($"{name} did not finish in time and was stopped. Try it with a narrower input, or another tool." + Alternative(name), true); }
            catch (Exception ex) { return Reply(ex.Message + Alternative(name), true); }

            // One huge output must not fill the context: its start and end, and how to ask for less.
            var text = Fit(result.Text, ContextWindow);
            if (result.IsError) text += Alternative(name);
            var post = await HookAsync("PostToolUse", name, new JObject { ["tool_name"] = name, ["tool_input"] = input, ["tool_response"] = result.Text }, ct).ConfigureAwait(false);
            if (post.Block) text += "\n\nPostToolUse hook: " + (post.Reason ?? "blocked");
            if (post.Context != null) text += "\n\n" + post.Context;
            if (post.Stop) throw new StopTurnException(post.StopReason ?? "A hook stopped the agent.");
            return Reply(text, result.IsError);
        }

        /// <summary>When a tool fails: another way to get the same, even if slower, so the model does not stop or try the same again.</summary>
        private static string Alternative(string tool)
        {
            var other = ToolDomains.AlternativeTo(tool);
            return other == null ? "" : "\n\nIf it keeps failing, get the same in another way: " + other;
        }

        /// <summary>While set, edits are refused with this text (a turn that only investigates); whatever the permission mode.</summary>
        public string BlockEdits { get; set; }

        /// <summary>
        /// A tool this turn must call before it ends, e.g. reportFindings for a review: if the agent writes its answer without it,
        /// it is reminded once. Set for each turn.
        /// </summary>
        public string RequiredTool { get; set; }

        /// <summary>In this turn the user rejected an action and wrote something (a question, what to do instead).</summary>
        private volatile bool _userWrote;

        /// <summary>An edit without a reason was sent back once in this turn.</summary>
        private bool _reasonAsked;

        /// <summary>
        /// For a build or a test run: what failed, in one line, or "" when it passed. null for any other tool or a result that is not
        /// one (it could not run). The last one of the turn is what the agent may claim.
        /// </summary>
        /// <summary>Calls that only look at things after a passing check before Dilan reminds it that it passed.</summary>
        public const int PassedLooking = 8;

        public const string PassedNote = "[Dilan] Your last build or test run passed, and since then you have only been looking at code. " +
            "If what you were asked is done, stop now and end with your summary (the cause, what you changed, the result). Continue only " +
            "if something you were asked is still missing, and then do it.";

        public static string FailedCheck(string tool, string result)
        {
            if (tool == null || string.IsNullOrEmpty(result)) return null;
            var tests = tool.EndsWith("runTests", StringComparison.Ordinal);
            if (!tests && !tool.EndsWith("buildSolution", StringComparison.Ordinal)) return null;
            JObject json;
            try { json = JObject.Parse(result); }
            catch (Newtonsoft.Json.JsonException) { return null; }
            // runTests returns the build when the build failed.
            if (json["succeeded"]?.Type == JTokenType.Boolean)
                return (bool)json["succeeded"] ? (tests ? null : "") : "The last build failed (" + ((json["errors"] as JArray)?.Count ?? 0) + " errors).";
            if (json["failed"] == null) return null;
            var failed = (int?)json["failed"] ?? 0;
            if (failed == 0) return "";
            var names = (json["failures"] as JArray)?.Select(f => (string)f["test"]).Where(n => n != null).Take(5);
            return $"The last test run failed: {failed} of {(int?)json["total"] ?? failed} tests fail" + (names != null && names.Any() ? " (" + string.Join(", ", names) + ")." : ".");
        }
        private bool _saidBeforeTools;

        private bool Allowed(AgentTool tool, JObject input)
        {
            if (tool.Kind == ToolKind.Read) return true;
            lock (_gate) if (_alwaysAllowed.Contains(tool.Name)) return true;
            switch (_mode)
            {
                case "bypassPermissions": return true;
                case "auto": return Safety.Risk(tool.Name, input) != "high";
                // What cannot be undone goes to the permission handler, which refuses it while the user is away.
                case Unattended.Mode: return Safety.Risk(tool.Name, input) != "high";
                case "acceptEdits": return tool.Kind == ToolKind.Edit;
                default: return false;
            }
        }

        private Task<PermissionDecision> AskAsync(string name, string id, JObject input, CancellationToken ct)
        {
            if (PermissionHandler == null) return Task.FromResult(new PermissionDecision { DenyMessage = "No one can approve this action." });
            // A relative path (to the build folder, say) is shown with the file the tool will change.
            var file = (string)input?["file_path"];
            if (!string.IsNullOrEmpty(file) && (name == "Edit" || name == "MultiEdit" || name == "Write"))
                file = BuiltinTools.FileToEdit(_context, file, creates: name == "Write");
            return PermissionHandler(new JObject
            {
                ["subtype"] = "can_use_tool",
                ["tool_name"] = name,
                ["input"] = input,
                ["file"] = file,
                ["tool_use_id"] = id,
                ["permission_suggestions"] = name == ExitPlanTool ? new JArray() : new JArray(new JObject
                {
                    ["type"] = "addRules",
                    ["rules"] = new JArray(new JObject { ["toolName"] = name }),
                    ["behavior"] = "allow",
                    ["destination"] = "session",
                }),
            }, ct);
        }

        private async Task<JObject> ExitPlanAsync(JObject input, Func<string, bool, JObject> reply, CancellationToken ct)
        {
            var decision = await AskAsync(ExitPlanTool, Guid.NewGuid().ToString(), input, ct).ConfigureAwait(false);
            if (!decision.Allow) return reply("The user wants to keep planning. " + (decision.DenyMessage ?? ""), true);
            _mode = "default";
            Emit(new JObject { ["type"] = "system", ["subtype"] = "status", ["permissionMode"] = _mode, ["session_id"] = _sessionId });
            return reply("The user approved the plan. Carry it out now.", false);
        }

        /// <summary>Before a file changes: its previous text goes into the checkpoint of the turn, then the IDE is told.</summary>
        private async Task BeforeWriteAsync(string path)
        {
            lock (_gate)
            {
                if (_currentCheckpoint != null && !_currentCheckpoint.ContainsKey(path))
                    _currentCheckpoint[path] = File.Exists(path) ? File.ReadAllText(path) : null;
            }
            if (BeforeEdit != null) await BeforeEdit(path).ConfigureAwait(false);
        }

        // ---------- skills ----------

        private ToolResult LoadSkill(JObject input)
        {
            var name = ((string)input["skill"] ?? "").TrimStart('/');
            var skill = _extensions.Skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? _extensions.Skills.FirstOrDefault(s => s.Name.EndsWith(":" + name, StringComparison.OrdinalIgnoreCase));
            if (skill == null) return ToolResult.Error($"There is no skill {name}. Available: {string.Join(", ", _extensions.Skills.Select(s => s.Name))}.");
            var text = $"Skill {skill.Name}. Its files are in {skill.Directory} (read them with Read when it refers to them).\n\n{skill.Body}";
            var args = (string)input["args"];
            if (!string.IsNullOrWhiteSpace(args)) text = text.Contains("$ARGUMENTS") ? text.Replace("$ARGUMENTS", args) : text + "\n\nARGUMENTS: " + args;
            return new ToolResult(text);
        }

        // ---------- subagents and background tasks ----------

        private async Task<ToolResult> RunSubagentAsync(JObject input, string toolUseId, CancellationToken ct)
        {
            var type = string.IsNullOrWhiteSpace((string)input["subagent_type"]) ? AgentExtensions.GeneralAgent : (string)input["subagent_type"];
            var definition = _extensions.Agents.FirstOrDefault(a => string.Equals(a.Name, type, StringComparison.OrdinalIgnoreCase));
            if (definition == null) return ToolResult.Error($"There is no subagent {type}. Available: {string.Join(", ", _extensions.Agents.Select(a => a.Name))}.");
            var prompt = (string)input["prompt"];
            if (string.IsNullOrWhiteSpace(prompt)) return ToolResult.Error("prompt is required: the complete task for the subagent.");
            var background = (bool?)input["run_in_background"] == true;
            var task = new BackgroundTask
            {
                Id = "a" + Guid.NewGuid().ToString("N").Substring(0, 7),
                Type = "local_agent",
                Description = (string)input["description"] ?? definition.Name,
            };
            var cts = CancellationTokenSource.CreateLinkedTokenSource(background ? _lifetime.Token : ct);
            task.Cancel = () => { try { cts.Cancel(); } catch (ObjectDisposedException) { } };
            _context.Background[task.Id] = task;
            OnTaskChanged(task, "task_started");

            if (background)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        task.Append(await SubagentLoopAsync(definition, prompt, null, task, cts.Token).ConfigureAwait(false));
                        task.Finish("completed");
                    }
                    catch (OperationCanceledException) { task.Finish("killed"); }
                    catch (Exception ex) { task.Append(ex.Message); task.Finish("failed"); }
                    finally { cts.Dispose(); }
                    OnTaskChanged(task, "task_notification");
                    if (task.Status != "killed" && _running)
                        Deliver($"The background agent {task.Id} ({task.Description}) finished ({task.Status}). Its report:\n\n{task.Output}");
                });
                return new ToolResult($"Agent started in the background with ID {task.Id}. Its report will arrive in a later message; TaskOutput reads it and TaskStop stops it.");
            }
            try
            {
                var report = await SubagentLoopAsync(definition, prompt, toolUseId, task, cts.Token).ConfigureAwait(false);
                task.Append(report);
                task.Finish("completed");
                return new ToolResult(report);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                task.Finish("killed");
                return ToolResult.Error("The subagent was stopped.");
            }
            catch (OperationCanceledException)
            {
                task.Finish("killed");
                throw;
            }
            catch (Exception ex) when (ex is ModelException || ex is HttpRequestException || ex is IOException || ex is JsonException || ex is InvalidOperationException)
            {
                task.Finish("failed");
                return ToolResult.Error("The subagent failed: " + ex.Message);
            }
            finally
            {
                OnTaskChanged(task, "task_notification");
                cts.Dispose();
            }
        }

        /// <summary>The loop of a subagent: its own conversation and prompt, the tools it may use, the permissions of the session.</summary>
        private async Task<string> SubagentLoopAsync(SubagentDefinition definition, string prompt, string parentId, BackgroundTask task, CancellationToken ct)
        {
            var allowed = definition.Tools?.Select(t => t == "Bash" ? "PowerShell" : t).ToList();
            var tools = Tools.Where(t => t.Name != TaskTool && t.Name != "TodoWrite" && t.Name != ExitPlanTool)
                .Where(t => allowed == null || allowed.Any(a => a == t.Name || (a.StartsWith("mcp__") && t.Name.StartsWith(a.TrimEnd('*')))))
                .Where(t => _mode != "plan" || t.Kind == ToolKind.Read)
                .Where(t => allowed != null || !_options.ToolCatalog || t.Name == ToolDomains.LoadToolsName || OfferedTools(Tools).Any(o => o.Name == t.Name))
                .ToList();
            var model = string.IsNullOrEmpty(definition.Model) || new[] { "inherit", "sonnet", "opus", "haiku" }.Contains(definition.Model.ToLowerInvariant())
                ? _model : definition.Model;
            var system = Instructions.SystemPrompt(_options.WorkingDirectory, _options.Home, null, false, _options.Clock(), basePrompt: definition.Prompt);
            var messages = new JArray(new JObject { ["role"] = "user", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = prompt }) });
            var report = "";
            for (var step = 0; step < MaxSubagentSteps; step++)
            {
                ct.ThrowIfCancellationRequested();
                var message = await _client.StreamAsync(new JObject
                {
                    ["model"] = model,
                    ["system"] = system,
                    ["messages"] = messages.DeepClone(),
                    ["tools"] = new JArray(tools.Select(t => t.Definition())),
                    ["max_tokens"] = MaxTokens,
                }, e => { }, ct).ConfigureAwait(false);
                Count(null, message);
                if (parentId != null)
                    Emit(new JObject { ["type"] = "assistant", ["message"] = message, ["session_id"] = _sessionId, ["parent_tool_use_id"] = parentId, ["uuid"] = Guid.NewGuid().ToString() });
                var kept = Kept(message);
                messages.Add(new JObject { ["role"] = "assistant", ["content"] = kept });
                var said = string.Concat(kept.Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                if (said.Trim().Length > 0) report = said;
                var calls = kept.OfType<JObject>().Where(b => (string)b["type"] == "tool_use").ToList();
                if (calls.Count == 0) break;
                task.ToolUses += calls.Count;
                task.LastTool = (string)calls.Last()["name"];
                OnTaskChanged(task, "task_progress");
                var results = new JArray();
                foreach (var call in calls) results.Add(await RunToolAsync(call, tools, parentId ?? task.Id, ct).ConfigureAwait(false));
                if (parentId != null)
                    Emit(new JObject { ["type"] = "user", ["message"] = new JObject { ["role"] = "user", ["content"] = results }, ["session_id"] = _sessionId, ["parent_tool_use_id"] = parentId, ["uuid"] = Guid.NewGuid().ToString() });
                messages.Add(new JObject { ["role"] = "user", ["content"] = results });
            }
            await HookAsync("SubagentStop", null, new JObject { ["stop_hook_active"] = false }, CancellationToken.None).ConfigureAwait(false);
            return report.Trim().Length > 0 ? report : "(the subagent gave no report)";
        }

        /// <summary>A message for the model from a background task: steers the running turn, or starts one.</summary>
        private void Deliver(string text)
        {
            try { SendUserTextAsync(text); }
            catch (InvalidOperationException) { }
        }

        private void OnTaskChanged(BackgroundTask task, string subtype)
        {
            var message = new JObject
            {
                ["type"] = "system",
                ["subtype"] = subtype,
                ["task_id"] = task.Id,
                ["description"] = task.Description,
                ["task_type"] = task.Type,
                ["session_id"] = _sessionId,
            };
            if (subtype == "task_progress") message["last_tool_name"] = task.LastTool;
            if (task.Type == "local_agent") message["usage"] = new JObject { ["tool_uses"] = task.ToolUses };
            if (subtype == "task_notification")
            {
                message["status"] = task.Status;
                var output = task.Output;
                message["summary"] = output.Length > 500 ? output.Substring(output.Length - 500) : output;
            }
            Emit(message);
        }

        // ---------- rewind ----------

        public async Task<JObject> RewindFilesAsync(string userMessageId, bool dryRun)
        {
            Dictionary<string, string> originals;
            lock (_gate)
            {
                var index = _checkpoints.FindIndex(c => c.messageId == userMessageId);
                if (index < 0) return new JObject { ["canRewind"] = false, ["error"] = "There is no checkpoint for that message (only messages sent in this session can be undone)." };
                // For each file, the text before the first change made since that message.
                originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var checkpoint in _checkpoints.Skip(index))
                    foreach (var pair in checkpoint.originals)
                        if (!originals.ContainsKey(pair.Key)) originals[pair.Key] = pair.Value;
            }
            var changed = new JArray();
            int insertions = 0, deletions = 0;
            foreach (var pair in originals)
            {
                var current = File.Exists(pair.Key) ? File.ReadAllText(pair.Key) : null;
                if (current == pair.Value) continue;
                var (added, removed) = LineDiff.Count(pair.Value ?? "", current ?? "");
                insertions += added;
                deletions += removed;
                changed.Add(pair.Key);
                if (dryRun) continue;
                if (BeforeEdit != null) await BeforeEdit(pair.Key).ConfigureAwait(false);
                if (pair.Value == null) File.Delete(pair.Key);
                else await BuiltinTools.WriteFileAsync(new ToolContext { WorkingDirectory = _options.WorkingDirectory }, pair.Key, pair.Value).ConfigureAwait(false);
            }
            return new JObject { ["canRewind"] = true, ["filesChanged"] = changed, ["insertions"] = insertions, ["deletions"] = deletions };
        }

        // ---------- commands and compaction ----------

        private const string InitPrompt =
            "Analyze this code base and create a CLAUDE.md file in the working directory (or improve the existing one) for future agents working here. Include: " +
            "the commands to build, test (also a single test), lint and run; the high-level architecture and the structure that needs several files to understand; " +
            "conventions that are not obvious. Keep it short: no generic advice, no lists of every file. Read README, existing CLAUDE.md, AGENTS.md and " +
            ".cursor or .github/copilot-instructions.md rules first and include what matters from them.";

        private const string ReviewPrompt =
            "Review the uncommitted changes of this repository (git diff HEAD, and new untracked files) as an expert reviewer. Look for bugs, " +
            "behavior changes, missing error handling, security problems, performance issues and missing tests. Report each finding with path:line, " +
            "what is wrong and how to fix it, most important first. Do not change any file.";

        /// <summary>done: the command answered by itself; otherwise text is the prompt to send.</summary>
        private async Task<(bool done, string text)> CommandAsync(string text, CancellationToken ct)
        {
            var space = text.IndexOfAny(new[] { ' ', '\n' });
            var name = (space < 0 ? text.Substring(1) : text.Substring(1, space - 1)).Trim();
            var arguments = space < 0 ? "" : text.Substring(space + 1);
            // The user's own commands win over the built-in ones of the same name (except /compact).
            var custom = Instructions.Commands(_options.WorkingDirectory, _options.Home, _extensions.CommandFolders).FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (custom != null && name != "compact") return (false, Instructions.Expand(custom, arguments));
            switch (name)
            {
                case "compact":
                    return (true, await CompactIfNeededAsync(true, ct).ConfigureAwait(false) ? "Conversation summarized." : "There is nothing to summarize yet.");
                case "context":
                    // What the server counted in the last request, when it is more than the estimate from the text.
                    var sent = Sent();
                    var used = Measured(sent);
                    return (true, $"About {used:N0} of {ContextWindow:N0} tokens of context are used ({used * 100 / ContextWindow}%). " +
                                  "The conversation is summarized automatically at 75%; /compact does it now.\n\n" + ContextBreakdown(sent) +
                                  $"\n\nWindow: {ContextSource()}.");
                case "cost":
                    lock (_gate)
                        return (true, $"This conversation used {(int)_totals["input_tokens"]:N0} input and {(int)_totals["output_tokens"]:N0} output tokens of {_model} " +
                                      $"({_options.Provider.Label ?? _options.Provider.Kind.ToString()}). The built-in agent does not know prices.");
                case "init":
                    return (false, InitPrompt + (arguments.Trim().Length > 0 ? "\n\n" + arguments : ""));
                case "review":
                    return (false, ReviewPrompt + (arguments.Trim().Length > 0 ? "\n\nFocus: " + arguments : ""));
                case "mcp":
                {
                    var lines = _mcp.Connections.Select(c => $"- {c.Name}: {c.Status}" + (c.Status == "connected" ? $" ({c.Tools.Count} tools)" : c.Error != null ? " - " + c.Error : "")).ToList();
                    return (true, "MCP servers: visualstudio (connected, the Visual Studio tools)" + (lines.Count > 0 ? "\n" + string.Join("\n", lines) : "") +
                                  "\nThey come from .mcp.json, ~/.claude.json and plugins.");
                }
                case "agents":
                    return (true, "Subagents (Task tool):\n" + string.Join("\n", _extensions.Agents.Select(a => $"- {a.Name}: {a.Description}" + (a.Tools != null ? $" [tools: {string.Join(", ", a.Tools)}]" : ""))) +
                                  "\nAdd your own as .md files in .claude/agents.");
                case "skills":
                    return (true, _extensions.Skills.Count == 0 ? "No skills. Add them as folders with a SKILL.md in .claude/skills."
                        : "Skills:\n" + string.Join("\n", _extensions.Skills.Select(s => $"- {s.Name}: {s.Description}")));
                case "hooks":
                    return (true, _extensions.Hooks.Count == 0 ? "No hooks. They are configured in settings.json (hooks) and plugins."
                        : "Hooks:\n" + string.Join("\n", _extensions.Hooks.Select(h => $"- {h.Event}{(string.IsNullOrEmpty(h.Matcher) ? "" : " [" + h.Matcher + "]")}: {h.Command}")));
                case "help":
                    return (true, "Built-in agent (no Claude Code CLI). Tools: " + string.Join(", ", Tools.Select(t => t.Name)) +
                                  ". Commands: /" + string.Join(", /", BuiltinCommands) + ", your commands of .claude/commands and your skills. " +
                                  "It reads CLAUDE.md, AGENTS.md and rules, and runs the hooks, permission rules and MCP servers of your settings.");
            }
            var skill = _extensions.Skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (skill != null) return (false, LoadSkill(new JObject { ["skill"] = skill.Name, ["args"] = arguments }).Text);
            return (true, $"Unknown command /{name}. Try /help.");
        }

        private static int EstimateTokens(JObject request) => request.ToString(Formatting.None).Length / 4;

        /// <summary>What takes the context of a request, for /context: instructions, tools, conversation, the IDE state.</summary>
        private string ContextBreakdown(JObject request)
        {
            int Size(JToken token) => token == null ? 0 : (int)(token.ToString(Formatting.None).Length / 4 * _ratio);
            var system = request["system"];
            var tools = request["tools"] as JArray ?? new JArray();
            var messages = request["messages"] as JArray ?? new JArray();
            var ideState = messages.SelectMany(m => m["content"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(b => ((string)b["text"] ?? "").StartsWith("<ide_state", StringComparison.Ordinal)).Sum(b => Size(b));
            var results = messages.SelectMany(m => m["content"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(b => (string)b["type"] == "tool_result").Sum(b => Size(b));
            var text = new StringBuilder();
            text.Append($"- Instructions (system prompt: CLAUDE.md, AGENTS.md, rules, skills, the solution map): {Size(system):N0}\n");
            text.Append($"- Tool definitions ({tools.Count}): {Size(tools):N0}\n");
            text.Append($"- Conversation ({messages.Count} messages): {Size(messages):N0}, of which tool results {results:N0} and the IDE state {ideState:N0}\n");
            // The biggest tools and memory files: what to turn off when the instructions or the tools take most of it.
            var biggest = tools.OfType<JObject>().Select(t => ((string)t["name"], Size(t))).OrderByDescending(t => t.Item2).Take(5).ToList();
            if (biggest.Count > 0) text.Append("Largest tool definitions: ").Append(string.Join(", ", biggest.Select(t => $"{t.Item1} {t.Item2:N0}"))).Append('\n');
            var sections = Regex.Matches((string)system ?? "", @"^#{1,2} [^\n]+", RegexOptions.Multiline).Cast<Match>().ToList();
            if (sections.Count > 1)
            {
                var prompt = (string)system;
                var sizes = sections.Select((m, i) => (m.Value.TrimStart('#', ' '), (int)((((i + 1 < sections.Count ? sections[i + 1].Index : prompt.Length) - m.Index) / 4) * _ratio)))
                    .OrderByDescending(s => s.Item2).Take(5);
                text.Append("Largest parts of the instructions: ").Append(string.Join(", ", sizes.Select(s => $"{s.Item1} {s.Item2:N0}"))).Append('\n');
            }
            return text.ToString().TrimEnd();
        }

        /// <summary>Where the context window comes from, for /context.</summary>
        private string ContextSource() =>
            _options.ContextWindow > 0 ? "set for this conversation"
            : _options.Provider?.ContextWindow > 0 ? "Context window of the provider's settings"
            : _loadedContext > 0 ? "what the server says of the model (/models)"
            : "not known: the server does not say it, so " + (IsLocal(_options.Provider?.BaseUrl) ? "65,536 is assumed for a local server" : "128,000 is assumed")
              + ". Set Context window in the provider's settings (Settings > Providers) to the model's real limit";

        private static int Tokens(JObject message) => message.ToString(Formatting.None).Length / 4;

        private static bool IsContextOverflow(ModelException ex) =>
            ex.Status == 400 && Regex.IsMatch(ex.Message ?? "", @"context|too long|too many tokens|maximum.{0,40}tokens|exceeds", RegexOptions.IgnoreCase);

        private static bool IsNote(string text) =>
            text.StartsWith("[Dilan]", StringComparison.Ordinal) || text.StartsWith("Stop hook:", StringComparison.Ordinal) ||
            text.StartsWith("Summary of the earlier part", StringComparison.Ordinal);

        /// <summary>The user's own words in a message (without the notes of Dilan and the summary), or null.</summary>
        private static string UserWords(JObject message)
        {
            if ((string)message["role"] != "user" || !(message["content"] is JArray content)) return null;
            var words = string.Join("\n", content.OfType<JObject>().Where(b => (string)b["type"] == "text").Select(b => (string)b["text"] ?? "").Where(t => !IsNote(t)));
            return words.Trim().Length > 0 ? words.Trim() : null;
        }

        /// <summary>The index of the user message that started the current turn.</summary>
        private int TurnStart() => _messages.FindLastIndex(m => UserWords(m) != null);

        /// <summary>The last requests of the user (the current one is often just "continue").</summary>
        private string UserRequests(int max = 3)
        {
            lock (_gate)
            {
                // A resumed conversation: the requests are those still in it.
                var requests = _requests.Count > 0 ? _requests : _messages.Select(UserWords).Where(w => w != null).Select(w => Cut(w, 1500)).ToList();
                return string.Join("\n---\n", requests.Skip(Math.Max(0, requests.Count - max)));
            }
        }

        /// <summary>What the user asked in each turn: kept apart, a summary of the conversation must not lose it.</summary>
        private readonly List<string> _requests = new List<string>();

        /// <summary>Tool results longer than max characters keep their start and end: one huge output must not fill the context.</summary>
        private static void ShrinkResults(IEnumerable<JObject> messages, int max)
        {
            foreach (var message in messages)
                if (message["content"] is JArray content)
                    foreach (var block in content.OfType<JObject>().Where(b => (string)b["type"] == "tool_result" && b["content"]?.Type == JTokenType.String))
                        block["content"] = Fit((string)block["content"], max);
        }

        private static string Fit(string text, int max)
        {
            if (text == null || text.Length <= max || max < 400) return text;
            var head = max * 2 / 3;
            var tail = max - head;
            return text.Substring(0, head) + $"\n[… {text.Length - head - tail:N0} characters left out to fit the context: ask for a narrower part (Read with offset and limit, Grep, a filter) …]\n" +
                   text.Substring(text.Length - tail);
        }

        /// <summary>
        /// Summarizes the conversation when it nears the model's context (and on /compact, when the model server says it
        /// does not fit, or when the model goes round in circles). Earlier turns are summarized first; when the current
        /// turn is itself too long (a long investigation), its oldest steps are summarized too and the latest kept as they are,
        /// with the user's request: the turn goes on instead of filling the context until it fails.
        /// </summary>
        /// <returns>Whether it summarized.</returns>
        private async Task<bool> CompactIfNeededAsync(bool force, CancellationToken ct, bool overflow = false, string stuck = null)
        {
            List<JObject> older;
            List<JObject> recent;
            string request = null;
            var midTurn = overflow || stuck != null;
            // Going round in circles: only the last step stays, so the model starts again from a clean summary.
            var keep = stuck != null ? 0 : ContextWindow * (overflow ? 15 : 30) / 100;
            var full = Sent();
            lock (_gate)
            {
                if (_messages.Count < 2) return false;
                var used = Measured(full);
                if (!force && !midTurn && used < ContextWindow * 3 / 4) return false;
                int start;
                if (force) start = _messages.Count;
                else
                {
                    var turn = TurnStart();
                    if (!midTurn && turn > 0 && _messages.Skip(turn).Sum(Tokens) <= keep) start = turn;
                    else
                    {
                        // The newest steps that fit in what is kept, cut before an answer of the model (a tool call and its result stay together).
                        start = -1;
                        var size = 0;
                        for (var i = _messages.Count - 1; i >= 1; i--)
                        {
                            size += Tokens(_messages[i]);
                            if ((string)_messages[i]["role"] != "assistant") continue;
                            if (size <= keep) start = i;
                            else { if (start < 0) start = i; break; }
                        }
                        if (start <= 0) return false;
                        if (start > turn) request = "";   // the turn's request goes into the summary
                    }
                }
                if (start == 0) return false;
                older = _messages.Take(start).ToList();
                recent = _messages.Skip(start).Select(m => (JObject)m.DeepClone()).ToList();
            }
            if (!force) ShrinkResults(recent, Math.Max(2000, keep * 4 / Math.Max(1, recent.Count)));
            await HookAsync("PreCompact", force ? "manual" : "auto", new JObject { ["trigger"] = force ? "manual" : "auto" }, ct).ConfigureAwait(false);

            var transcript = new StringBuilder();
            foreach (var message in older)
                foreach (var block in (JArray)message["content"])
                {
                    var type = (string)block["type"];
                    if (type == "text") transcript.Append((string)message["role"]).Append(": ").Append((string)block["text"]).Append("\n\n");
                    else if (type == "tool_use") transcript.Append("assistant called ").Append((string)block["name"]).Append(' ').Append(Cut(block["input"]?.ToString(Formatting.None), 600)).Append("\n\n");
                    else if (type == "tool_result") transcript.Append("tool result: ").Append(Cut(OpenAITranslator.Text(block["content"]), 1500)).Append("\n\n");
                }
            var summary = await _client.CompleteAsync(
                "You summarize a conversation between a user and a coding agent so the agent can continue it. Keep: the user's goals and requests, " +
                "decisions, files read or changed (with paths), important code facts and values found, errors found, what was tried and what it gave " +
                "(so nothing is tried again in vain), the current hypothesis, and what is still pending with the next step. Be concise." +
                (stuck != null ? " The agent was going round in circles (" + stuck + "): list plainly the approaches and tool calls that failed or gave nothing new." : ""),
                new JArray(new JObject { ["role"] = "user", ["content"] = "Summarize this conversation:\n\n" + Cut(transcript.ToString(), ContextWindow * 2) }),
                2048, ct).ConfigureAwait(false);

            var text = "Summary of the earlier part of this conversation:\n" + summary.Trim();
            if (request != null) text += "\n\nWhat the user asked (the last request is the one still to be finished):\n" + UserRequests();
            var todos = _context.Todos?.OfType<JObject>().Select(t => $"- [{(string)t["status"]}] {(string)t["content"]}").ToList();
            if (midTurn || request != null)
                text += (todos != null && todos.Count > 0 ? "\n\nYour to-do list:\n" + string.Join("\n", todos) : "") + "\n\nContinue the task from where it is.";
            lock (_gate)
            {
                _messages.Clear();
                var note = new JObject { ["type"] = "text", ["text"] = text };
                if (recent.Count > 0 && (string)recent[0]["role"] == "user")
                {
                    ((JArray)recent[0]["content"]).Insert(0, note);
                    _messages.AddRange(recent);
                }
                else if (recent.Count > 0)
                {
                    // Mid-turn: the summary is the user message before the kept steps.
                    _messages.Add(new JObject { ["role"] = "user", ["content"] = new JArray(note) });
                    _messages.AddRange(recent);
                }
                else
                {
                    _messages.Add(new JObject { ["role"] = "user", ["content"] = new JArray(note) });
                    _messages.Add(new JObject { ["role"] = "assistant", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "Understood. I will continue from the summary." }) });
                }
            }
            // The files read whole are in the summary no more: a Read gives them whole again.
            _context.WholeFiles.Clear();
            // What is left after the summary, for the meter (it would show nothing until the next answer).
            Emit(new JObject { ["type"] = "system", ["subtype"] = "compact_boundary", ["session_id"] = _sessionId, ["context_tokens"] = ContextUsed(), ["context_window"] = ContextWindow });
            return true;
        }

        /// <summary>A note of Dilan to the model, as a user message (merged into the last one if it is the user's, such as tool results).</summary>
        private void Nudge(string text)
        {
            var block = new JObject { ["type"] = "text", ["text"] = text };
            lock (_gate)
            {
                if (_messages.Count > 0 && (string)_messages[_messages.Count - 1]["role"] == "user" && _messages[_messages.Count - 1]["content"] is JArray content)
                {
                    content.Add(block);
                    return;
                }
            }
            AddMessage(new JObject { ["role"] = "user", ["content"] = new JArray(block) }, Guid.NewGuid().ToString());
        }

        /// <summary>
        /// The model goes round in circles: summarize what was done (with what failed) to give it a clean context, and send
        /// it another way. A small model with a fresh context often gets out of the loop; ending the turn left the task undone.
        /// </summary>
        private async Task RecoverAsync(string why, CancellationToken ct)
        {
            try { await CompactIfNeededAsync(false, ct, stuck: why).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { /* without the summary it still goes another way */ }
            Nudge("[Dilan] You were going round in circles: " + why + ". Do not try again what already failed. Get what you need in another way, " +
                  "even if it is slower: read the code instead of asking the debugger, evaluate a variable itself (its members) instead of calling its functions, " +
                  "add a temporary log line and run the test, search with Grep, or try a different fix. Then continue with what the user asked.");
        }

        /// <summary>Whether the user's request is done, asked in one short request; null if done (or unknown), else the next step.</summary>
        private async Task<string> NotDoneAsync(string lastAnswer, CancellationToken ct)
        {
            var results = new List<string>();
            lock (_gate)
                for (var i = _messages.Count - 1; i >= 0 && results.Count < 3; i--)
                    if (_messages[i]["content"] is JArray content)
                        foreach (var block in content.OfType<JObject>().Where(b => (string)b["type"] == "tool_result"))
                            results.Add(Cut(OpenAITranslator.Text(block["content"]), 600));
            var ask = "The user asked:\n" + UserRequests() + "\n\nThe agent's last tool results:\n" + string.Join("\n---\n", results) +
                      "\n\nThe agent's last message:\n" + Cut(lastAnswer, 2000) +
                      "\n\nIs what the user asked done? Answer DONE if it is done, or if the agent asks the user something or needs something only the user can give " +
                      "(a decision, a permission, information), or if the user only asked a question that is answered. Otherwise answer NOT DONE: and the next step in one sentence.";
            try
            {
                var answer = (await _client.CompleteAsync("You check whether a coding agent finished what the user asked. Answer in one line.",
                    new JArray(new JObject { ["role"] = "user", ["content"] = ask }), 120, ct).ConfigureAwait(false))?.Trim() ?? "";
                var match = Regex.Match(answer, @"^\W*NOT\s+DONE\W*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (!match.Success) return null;
                var next = match.Groups[1].Value.Trim();
                return next.Length > 0 ? Cut(next, 400) : "continue with the next step.";
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested) { return null; }
        }

        private static string Cut(string text, int max) => text == null || text.Length <= max ? text ?? "" : text.Substring(0, max) + "...";

        // ---------- conversation file ----------

        private void AddMessage(JObject message, string uuid)
        {
            lock (_gate) _messages.Add(message);
            Save((string)message["role"], message, uuid);
        }

        private string TranscriptPath =>
            string.IsNullOrEmpty(_options.Home) ? null : Path.Combine(SessionHistory.ProjectDirectory(_options.WorkingDirectory, _options.Home), _sessionId + ".jsonl");

        /// <summary>Same format as the CLI, so the panel's history lists and reloads these conversations too.</summary>
        private void Save(string type, JObject message, string uuid)
        {
            var path = TranscriptPath;
            if (path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var entry = new JObject
                {
                    ["type"] = type,
                    ["uuid"] = uuid,
                    ["sessionId"] = _sessionId,
                    ["isSidechain"] = false,
                    ["timestamp"] = DateTime.UtcNow.ToString("o"),
                    ["cwd"] = _options.WorkingDirectory,
                    ["message"] = message,
                };
                lock (_gate) File.AppendAllText(path, entry.ToString(Formatting.None) + "\n", new UTF8Encoding(false));
            }
            catch (IOException ex) { Trace.WriteLine("Could not save the conversation: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Trace.WriteLine("Could not save the conversation: " + ex.Message); }
        }

        private void LoadHistory(string sessionId)
        {
            var entries = SessionHistory.Load(_options.WorkingDirectory, sessionId, _options.Home);
            foreach (var entry in entries)
            {
                var message = entry["message"] as JObject;
                var role = (string)message?["role"];
                if (role != "user" && role != "assistant") continue;
                var content = message["content"] is JArray blocks
                    ? new JArray(blocks.OfType<JObject>().Where(b => (string)b["type"] != "thinking" && (string)b["type"] != "redacted_thinking"))
                    : new JArray(new JObject { ["type"] = "text", ["text"] = (string)message["content"] ?? "" });
                if (content.Count == 0) continue;
                var last = _messages.LastOrDefault();
                if (last != null && (string)last["role"] == role) foreach (var block in content) ((JArray)last["content"]).Add(block);
                else _messages.Add(new JObject { ["role"] = role, ["content"] = content });
                if (_options.ForkSession) Save(role, new JObject { ["role"] = role, ["content"] = content }, Guid.NewGuid().ToString());
            }
            // A conversation that ended in tool calls without results cannot be continued as is.
            var final = _messages.LastOrDefault();
            if (final != null && (string)final["role"] == "assistant" && ((JArray)final["content"]).Any(b => (string)b["type"] == "tool_use"))
            {
                var results = new JArray(((JArray)final["content"]).Where(b => (string)b["type"] == "tool_use")
                    .Select(b => new JObject { ["type"] = "tool_result", ["tool_use_id"] = b["id"], ["content"] = "Interrupted.", ["is_error"] = true }));
                _messages.Add(new JObject { ["role"] = "user", ["content"] = results });
            }
        }

        // ---------- control requests ----------

        public Task<JObject> InterruptAsync()
        {
            lock (_gate)
            {
                _steering.Clear();
                _turn?.Cancel();
            }
            return Task.FromResult(new JObject());
        }

        public Task<JObject> SetPermissionModeAsync(string mode)
        {
            _mode = string.IsNullOrEmpty(mode) ? "default" : mode;
            return Task.FromResult(new JObject());
        }

        public Task<JObject> SetModelAsync(string model)
        {
            _model = string.IsNullOrEmpty(model) || model == "default" ? _options.Provider.Model : model;
            return Task.FromResult(new JObject());
        }

        public Task<JObject> McpStatusAsync()
        {
            var servers = new JArray(new JObject
            {
                ["name"] = ClaudeSession.McpServerName,
                ["status"] = "connected",
                ["tools"] = new JArray(Tools.Where(t => t.Name.StartsWith("mcp__" + ClaudeSession.McpServerName + "__")).Select(t => new JObject { ["name"] = t.Name })),
            });
            foreach (var server in _mcp.Status()) servers.Add(server);
            return Task.FromResult(new JObject { ["mcpServers"] = servers });
        }

        public async Task<JObject> McpToggleAsync(string serverName, bool enabled)
        {
            if (string.Equals(serverName, ClaudeSession.McpServerName, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("The Visual Studio tools are always on.");
            await _mcp.ToggleAsync(serverName, enabled).ConfigureAwait(false);
            return new JObject();
        }

        public async Task<JObject> RequestAsync(string subtype, JObject arguments = null)
        {
            switch (subtype)
            {
                case "side_question":
                {
                    JArray history;
                    lock (_gate) history = new JArray(_messages.Select(m => m.DeepClone()));
                    var last = history.LastOrDefault() as JObject;
                    var question = new JObject { ["type"] = "text", ["text"] = "Side question (answer briefly, without tools): " + (string)arguments?["question"] };
                    if (last != null && (string)last["role"] == "user") ((JArray)last["content"]).Add(question);
                    else history.Add(new JObject { ["role"] = "user", ["content"] = new JArray(question) });
                    var answer = await _client.CompleteAsync(SystemPrompt(false), history, 2048, CancellationToken.None).ConfigureAwait(false);
                    return new JObject { ["response"] = answer, ["synthetic"] = false };
                }
                case "get_context_usage":
                    return new JObject { ["totalTokens"] = Measured(Sent()), ["maxTokens"] = ContextWindow };
                case "get_usage":
                    lock (_gate) return new JObject { ["session"] = _totals.DeepClone(), ["model"] = _model, ["engine"] = "native" };
                case "stop_task":
                {
                    if (_context.Background.TryGetValue((string)arguments?["task_id"] ?? "", out var task))
                    {
                        task.Cancel?.Invoke();
                        task.Finish("killed");
                        OnTaskChanged(task, "task_notification");
                    }
                    return new JObject();
                }
                case "apply_flag_settings":
                {
                    var style = (string)arguments?["settings"]?["outputStyle"];
                    if (style != null)
                    {
                        if (style != "default" && _extensions.OutputStyles.All(s => !string.Equals(s.Name, style, StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidOperationException("There is no output style " + style + ".");
                        _style = style;
                    }
                    return new JObject();
                }
                default:
                    throw new NotSupportedException("Not available with the built-in agent (it needs Claude Code): " + subtype);
            }
        }

        public void Dispose()
        {
            if (!_running) return;
            _running = false;
            lock (_gate) _turn?.Cancel();
            _lifetime.Cancel();
            foreach (var task in _context.Background.Values.Where(t => t.Status == "running")) task.Cancel?.Invoke();
            if (_options.UseHooks && _extensions.Hooks.Any(h => h.Event == "SessionEnd"))
                _ = HookAsync("SessionEnd", null, new JObject { ["reason"] = "other" }, CancellationToken.None);
            _mcp.Dispose();
            _client?.Dispose();
        }
    }
}
