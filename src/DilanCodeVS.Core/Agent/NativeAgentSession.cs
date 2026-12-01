using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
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
        /// <summary>Folder with the user's CLAUDE.md and commands, and where conversations are saved (projects\...).</summary>
        public string Home { get; set; }
        /// <summary>Tokens of context of the model; 0: 65536. The conversation is summarized at 75%.</summary>
        public int ContextWindow { get; set; }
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
        private const int MaxSteps = 100;
        private const string ExitPlanTool = "ExitPlanMode";
        private static readonly string[] BuiltinCommands = { "compact", "context", "help" };

        private readonly NativeAgentOptions _options;
        private readonly object _gate = new object();
        private readonly List<JObject> _messages = new List<JObject>();
        private readonly Queue<JArray> _steering = new Queue<JArray>();
        private readonly List<(string messageId, Dictionary<string, string> originals)> _checkpoints = new List<(string, Dictionary<string, string>)>();
        private readonly HashSet<string> _alwaysAllowed = new HashSet<string>(StringComparer.Ordinal);
        private readonly ToolContext _context;
        private ModelClient _client;
        private string _sessionId;
        private string _mode;
        private string _model;
        private bool _running;
        private bool _busy;
        private bool _initSent;
        private CancellationTokenSource _turn;
        private Dictionary<string, string> _currentCheckpoint;

        public NativeAgentSession(NativeAgentOptions options)
        {
            _options = options;
            _mode = string.IsNullOrEmpty(options.PermissionMode) ? "default" : options.PermissionMode;
            _model = string.IsNullOrEmpty(options.Model) ? options.Provider.Model : options.Model;
            _context = new ToolContext
            {
                WorkingDirectory = options.WorkingDirectory,
                ProtectSecrets = options.ProtectSecrets,
                BeforeWrite = BeforeWriteAsync,
            };
        }

        public event Action<JObject> MessageReceived;
        /// <summary>Never raised: there is no process that could exit.</summary>
        public event Action<int, string> Exited { add { } remove { } }
        public Func<JObject, CancellationToken, Task<PermissionDecision>> PermissionHandler { get; set; }
        public Func<string, Task> BeforeEdit { get; set; }
        public bool IsRunning => _running;
        public string SessionId => _sessionId;
        /// <summary>The conversation as sent to the model (for tests and diagnostics).</summary>
        public IReadOnlyList<JObject> Messages { get { lock (_gate) return _messages.ToList(); } }

        private int ContextWindow => _options.ContextWindow > 0 ? _options.ContextWindow : 65536;
        private IReadOnlyList<AgentTool> Tools => _options.Tools ?? BuiltinTools.All();

        public void Start()
        {
            _client = new ModelClient(_options.Provider, _options.Handler);
            _sessionId = !string.IsNullOrEmpty(_options.ResumeSessionId) && !_options.ForkSession ? _options.ResumeSessionId : Guid.NewGuid().ToString();
            if (!string.IsNullOrEmpty(_options.ResumeSessionId)) LoadHistory(_options.ResumeSessionId);
            _running = true;
        }

        public Task<JObject> InitializeAsync()
        {
            var commands = new JArray(BuiltinCommands.Select(c => new JObject { ["name"] = c, ["description"] = Describe(c) }));
            foreach (var command in Instructions.Commands(_options.WorkingDirectory, _options.Home))
                commands.Add(new JObject { ["name"] = command.Name, ["description"] = command.Description ?? "" });
            return Task.FromResult(new JObject
            {
                ["commands"] = commands,
                ["models"] = new JArray(),
                ["output_style"] = "default",
                ["available_output_styles"] = new JArray("default"),
                ["engine"] = "native",
            });
        }

        private static string Describe(string command)
        {
            switch (command)
            {
                case "compact": return "Summarize the conversation to free context";
                case "context": return "How much of the model's context is used";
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
                SendInit();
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
                }

                lock (_gate)
                {
                    _currentCheckpoint = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _checkpoints.Add((messageId, _currentCheckpoint));
                }
                AddMessage(new JObject { ["role"] = "user", ["content"] = content }, messageId);

                while (steps < MaxSteps)
                {
                    ct.ThrowIfCancellationRequested();
                    DrainSteering();
                    await CompactIfNeededAsync(false, ct).ConfigureAwait(false);
                    steps++;

                    var assistantId = Guid.NewGuid().ToString();
                    var message = await _client.StreamAsync(Request(), e => Emit(new JObject
                    {
                        ["type"] = "stream_event",
                        ["event"] = e,
                        ["session_id"] = _sessionId,
                        ["parent_tool_use_id"] = null,
                        ["uuid"] = Guid.NewGuid().ToString(),
                    }), ct).ConfigureAwait(false);
                    foreach (var key in new[] { "input_tokens", "output_tokens" })
                        usage[key] = (int)usage[key] + ((int?)message["usage"]?[key] ?? 0);

                    Emit(new JObject
                    {
                        ["type"] = "assistant",
                        ["message"] = message,
                        ["session_id"] = _sessionId,
                        ["parent_tool_use_id"] = null,
                        ["uuid"] = assistantId,
                    });
                    // Thinking stays out of the history: servers differ in how (and whether) they accept it back.
                    var kept = new JArray(message["content"].OfType<JObject>().Where(b => (string)b["type"] == "text" || (string)b["type"] == "tool_use"));
                    if (kept.Count == 0) kept.Add(new JObject { ["type"] = "text", ["text"] = "(no answer)" });
                    AddMessage(new JObject { ["role"] = "assistant", ["content"] = kept }, assistantId);

                    var said = string.Concat(kept.Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                    if (said.Trim().Length > 0) lastText = said;
                    var calls = kept.OfType<JObject>().Where(b => (string)b["type"] == "tool_use").ToList();
                    if (calls.Count == 0) break;

                    var results = new JArray();
                    foreach (var call in calls)
                    {
                        ct.ThrowIfCancellationRequested();
                        results.Add(await RunToolAsync(call, ct).ConfigureAwait(false));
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
                }
                if (steps >= MaxSteps) lastText += $"\n\nStopped after {MaxSteps} steps.";
                Result(lastText, false, started, steps, usage);
            }
            catch (OperationCanceledException)
            {
                Result("", false, started, steps, usage, "interrupted");
            }
            catch (Exception ex) when (ex is ModelException || ex is HttpRequestException || ex is IOException || ex is JsonException || ex is InvalidOperationException)
            {
                var message = ex is HttpRequestException ? "Could not reach the model server (" + _options.Provider.BaseUrl + "): " + Inner(ex) : ex.Message;
                if (ex is ModelException model && model.Status == 400 && ex.Message.IndexOf("context", StringComparison.OrdinalIgnoreCase) >= 0)
                    message += "\nThe model's context is too small for the conversation: load the model with a larger context, or set the context and Max output tokens of the provider.";
                Result(message, true, started, steps, usage);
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

        private static string Inner(Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }

        private static string FirstText(JArray content) =>
            content.OfType<JObject>().Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]).FirstOrDefault()?.TrimStart();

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

        private JObject Request()
        {
            var plan = _mode == "plan";
            var tools = new JArray(Tools.Where(t => !plan || t.Kind == ToolKind.Read).Select(t => t.Definition()));
            if (plan) tools.Add(new AgentTool(ExitPlanTool, "Present your plan to the user for approval. plan is the plan in Markdown.",
                ToolKind.Execute, AgentTool.SchemaOf("plan:string!"), null).Definition());
            lock (_gate)
            {
                return new JObject
                {
                    ["model"] = _model,
                    ["system"] = Instructions.SystemPrompt(_options.WorkingDirectory, _options.Home, _options.AppendSystemPrompt, plan, _options.Clock()),
                    ["messages"] = new JArray(_messages.Select(m => m.DeepClone())),
                    ["tools"] = tools,
                    ["max_tokens"] = _options.Provider.MaxOutputTokens > 0 ? _options.Provider.MaxOutputTokens : 8192,
                };
            }
        }

        private void Result(string text, bool error, Stopwatch started, int steps, JObject usage, string subtype = null)
        {
            Emit(new JObject
            {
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
                ["apiKeySource"] = "none",
                ["engine"] = "native",
            });
        }

        private void Emit(JObject message) => MessageReceived?.Invoke(message);

        // ---------- tools and permissions ----------

        private async Task<JObject> RunToolAsync(JObject call, CancellationToken ct)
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
            if (name == ExitPlanTool) return await ExitPlanAsync(input, Reply, ct).ConfigureAwait(false);
            var tool = Tools.FirstOrDefault(t => t.Name == name);
            if (tool == null) return Reply($"Unknown tool {name}. Available: {string.Join(", ", Tools.Select(t => t.Name))}.", true);
            if (_mode == "plan" && tool.Kind != ToolKind.Read) return Reply("Plan mode: you may only read. Present your plan with ExitPlanMode.", true);

            if (!Allowed(tool, input))
            {
                var decision = await AskAsync(name, id, input, ct).ConfigureAwait(false);
                if (!decision.Allow) return Reply(decision.DenyMessage ?? "The user rejected this action.", true);
                if (decision.UpdatedInput != null) input = decision.UpdatedInput;
                if (decision.UpdatedPermissions != null) lock (_gate) _alwaysAllowed.Add(name);
            }

            try
            {
                var result = await tool.RunAsync(input, _context, ct).ConfigureAwait(false);
                return Reply(result.Text, result.IsError);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return Reply(ex.Message, true); }
        }

        private bool Allowed(AgentTool tool, JObject input)
        {
            if (tool.Kind == ToolKind.Read) return true;
            lock (_gate) if (_alwaysAllowed.Contains(tool.Name)) return true;
            switch (_mode)
            {
                case "bypassPermissions": return true;
                case "auto": return Safety.Risk(tool.Name, input) != "high";
                case "acceptEdits": return tool.Kind == ToolKind.Edit;
                default: return false;
            }
        }

        private Task<PermissionDecision> AskAsync(string name, string id, JObject input, CancellationToken ct)
        {
            if (PermissionHandler == null) return Task.FromResult(new PermissionDecision { DenyMessage = "No one can approve this action." });
            return PermissionHandler(new JObject
            {
                ["subtype"] = "can_use_tool",
                ["tool_name"] = name,
                ["input"] = input,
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

        /// <summary>done: the command answered by itself; otherwise text is the prompt to send.</summary>
        private async Task<(bool done, string text)> CommandAsync(string text, CancellationToken ct)
        {
            var space = text.IndexOfAny(new[] { ' ', '\n' });
            var name = (space < 0 ? text.Substring(1) : text.Substring(1, space - 1)).Trim();
            var arguments = space < 0 ? "" : text.Substring(space + 1);
            switch (name)
            {
                case "compact":
                    return (true, await CompactIfNeededAsync(true, ct).ConfigureAwait(false) ? "Conversation summarized." : "There is nothing to summarize yet.");
                case "context":
                    var used = EstimateTokens(Request());
                    return (true, $"About {used:N0} of {ContextWindow:N0} tokens of context are used ({used * 100 / ContextWindow}%). " +
                                  "The conversation is summarized automatically at 75%; /compact does it now.");
                case "help":
                    return (true, "Built-in agent (no Claude Code CLI). Tools: " + string.Join(", ", Tools.Select(t => t.Name)) +
                                  ". Commands: /compact, /context and those in .claude/commands. Instructions are read from CLAUDE.md and AGENTS.md.");
            }
            var command = Instructions.Commands(_options.WorkingDirectory, _options.Home).FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (command != null) return (false, Instructions.Expand(command, arguments));
            return (true, $"Unknown command /{name}. Try /help.");
        }

        private static int EstimateTokens(JObject request) => request.ToString(Formatting.None).Length / 4;

        /// <returns>Whether it summarized.</returns>
        private async Task<bool> CompactIfNeededAsync(bool force, CancellationToken ct)
        {
            List<JObject> older;
            List<JObject> recent;
            lock (_gate)
            {
                if (_messages.Count < 2) return false;
                if (!force && EstimateTokens(Request()) < ContextWindow * 3 / 4) return false;
                // The current turn (from its user message with text) is kept whole; what came before is summarized.
                var start = _messages.FindLastIndex(m => (string)m["role"] == "user" && ((JArray)m["content"]).Any(b => (string)b["type"] == "text"));
                if (force || start <= 0) start = force ? _messages.Count : Math.Max(start, 0);
                if (start == 0) return false;
                older = _messages.Take(start).ToList();
                recent = _messages.Skip(start).ToList();
            }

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
                "decisions, files read or changed (with paths), important code facts, errors found and what is still pending. Be concise.",
                new JArray(new JObject { ["role"] = "user", ["content"] = "Summarize this conversation:\n\n" + Cut(transcript.ToString(), ContextWindow * 2) }),
                2048, ct).ConfigureAwait(false);

            lock (_gate)
            {
                _messages.Clear();
                var note = new JObject { ["type"] = "text", ["text"] = "Summary of the earlier part of this conversation:\n" + summary.Trim() };
                if (recent.Count > 0 && (string)recent[0]["role"] == "user")
                {
                    ((JArray)recent[0]["content"]).Insert(0, note);
                    _messages.AddRange(recent);
                }
                else
                {
                    _messages.Add(new JObject { ["role"] = "user", ["content"] = new JArray(note) });
                    _messages.Add(new JObject { ["role"] = "assistant", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "Understood. I will continue from the summary." }) });
                    _messages.AddRange(recent);
                }
            }
            Emit(new JObject { ["type"] = "system", ["subtype"] = "compact_boundary", ["session_id"] = _sessionId });
            return true;
        }

        private static string Cut(string text, int max) => text == null || text.Length <= max ? text ?? "" : text.Substring(0, max) + "â€¦";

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

        public Task<JObject> McpStatusAsync() => Task.FromResult(new JObject
        {
            ["mcpServers"] = new JArray(new JObject
            {
                ["name"] = ClaudeSession.McpServerName,
                ["status"] = "connected",
                ["tools"] = new JArray(Tools.Where(t => t.Name.StartsWith("mcp__")).Select(t => new JObject { ["name"] = t.Name })),
            }),
        });

        public Task<JObject> McpToggleAsync(string serverName, bool enabled) =>
            throw new NotSupportedException("The built-in agent only has the Visual Studio tools; other MCP servers need Claude Code.");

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
                    var answer = await _client.CompleteAsync(Instructions.SystemPrompt(_options.WorkingDirectory, _options.Home, _options.AppendSystemPrompt, false, _options.Clock()),
                        history, 2048, CancellationToken.None).ConfigureAwait(false);
                    return new JObject { ["response"] = answer, ["synthetic"] = false };
                }
                case "get_context_usage":
                    return new JObject { ["totalTokens"] = EstimateTokens(Request()), ["maxTokens"] = ContextWindow };
                case "stop_task":
                    return new JObject();
                default:
                    throw new NotSupportedException("Not available with the built-in agent (it needs Claude Code): " + subtype);
            }
        }

        public void Dispose()
        {
            if (!_running) return;
            _running = false;
            lock (_gate) _turn?.Cancel();
            _client?.Dispose();
        }
    }
}

