using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>Sends JSON-RPC messages to an MCP server.</summary>
    public interface IMcpTransport : IDisposable
    {
        Task<JObject> RequestAsync(string method, JObject parameters, CancellationToken ct);
        Task NotifyAsync(string method, JObject parameters, CancellationToken ct);
    }

    /// <summary>An MCP server started as a process, with newline-delimited JSON-RPC on stdin and stdout.</summary>
    public sealed class StdioMcpTransport : IMcpTransport
    {
        private readonly Process _process;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JObject>> _pending = new ConcurrentDictionary<long, TaskCompletionSource<JObject>>();
        private readonly SemaphoreSlim _write = new SemaphoreSlim(1, 1);
        private readonly StringBuilder _stderr = new StringBuilder();
        private readonly string _root;
        private long _next;

        public StdioMcpTransport(string command, IEnumerable<string> args, IDictionary<string, string> env, string workingDirectory)
        {
            _root = workingDirectory;
            var (file, arguments) = CommandLine(command, args.ToList());
            var info = new ProcessStartInfo(file, arguments)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            foreach (var pair in env) info.EnvironmentVariables[pair.Key] = pair.Value;
            _process = Process.Start(info) ?? throw new InvalidOperationException("Could not start " + command);
            _process.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (_stderr) if (_stderr.Length < 4000) _stderr.AppendLine(e.Data); };
            _process.BeginErrorReadLine();
            _ = Task.Run(ReadLoopAsync);
        }

        public string Stderr { get { lock (_stderr) return _stderr.ToString(); } }

        /// <summary>npx, uvx and other .cmd scripts must run through cmd.exe on Windows.</summary>
        public static (string file, string arguments) CommandLine(string command, IReadOnlyList<string> args)
        {
            var quoted = string.Join(" ", args.Select(Cli.ClaudeSession.Quote));
            var resolved = Resolve(command);
            if (resolved != null && (resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || resolved.EndsWith(".com", StringComparison.OrdinalIgnoreCase)))
                return (resolved, quoted);
            var target = Cli.ClaudeSession.Quote(resolved ?? command);
            return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"" + target + (quoted.Length > 0 ? " " + quoted : "") + "\"");
        }

        private static string Resolve(string command)
        {
            if (Path.IsPathRooted(command)) return File.Exists(command) ? command : null;
            var extensions = Path.HasExtension(command) ? new[] { "" } : (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';');
            foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(f => f.Length > 0))
                foreach (var extension in extensions)
                {
                    try
                    {
                        var candidate = Path.Combine(folder.Trim('"'), command + extension.ToLowerInvariant());
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch (ArgumentException) { }
                }
            return null;
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                string line;
                while ((line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    JObject message;
                    try { message = JObject.Parse(line); }
                    catch (JsonException) { continue; } // servers sometimes log to stdout
                    await HandleAsync(message).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
            foreach (var pending in _pending.Values) pending.TrySetException(new IOException("The MCP server stopped. " + Stderr.Trim()));
        }

        private async Task HandleAsync(JObject message)
        {
            if (message["method"] != null)
            {
                // A request of the server: answer the few a client must support.
                if (message["id"] == null) return;
                var method = (string)message["method"];
                JObject reply = method == "ping" ? new JObject { ["result"] = new JObject() }
                    : method == "roots/list" ? new JObject { ["result"] = new JObject { ["roots"] = new JArray(new JObject { ["uri"] = new Uri(_root + "\\").AbsoluteUri, ["name"] = Path.GetFileName(_root) }) } }
                    : new JObject { ["error"] = new JObject { ["code"] = -32601, ["message"] = "Not supported: " + method } };
                reply["jsonrpc"] = "2.0";
                reply["id"] = message["id"];
                await WriteAsync(reply, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            if (message["id"] != null && message["id"].Type == JTokenType.Integer && _pending.TryRemove((long)message["id"], out var waiting))
                waiting.TrySetResult(message);
        }

        private async Task WriteAsync(JObject message, CancellationToken ct)
        {
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _process.StandardInput.WriteAsync(message.ToString(Formatting.None) + "\n").ConfigureAwait(false);
                await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            finally { _write.Release(); }
        }

        public async Task<JObject> RequestAsync(string method, JObject parameters, CancellationToken ct)
        {
            if (_process.HasExited) throw new IOException("The MCP server stopped. " + Stderr.Trim());
            var id = Interlocked.Increment(ref _next);
            var answer = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = answer;
            using (ct.Register(() => { if (_pending.TryRemove(id, out var p)) p.TrySetCanceled(); }))
            {
                await WriteAsync(new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JObject() }, ct).ConfigureAwait(false);
                return McpConnection.Unwrap(await answer.Task.ConfigureAwait(false));
            }
        }

        public Task NotifyAsync(string method, JObject parameters, CancellationToken ct) =>
            WriteAsync(new JObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters ?? new JObject() }, ct);

        public void Dispose()
        {
            try
            {
                if (_process.HasExited) return;
                _process.StandardInput.Close();
                if (!_process.WaitForExit(1000))
                    using (var kill = Process.Start(new ProcessStartInfo("taskkill.exe", "/t /f /pid " + _process.Id) { CreateNoWindow = true, UseShellExecute = false }))
                        kill?.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is System.ComponentModel.Win32Exception) { }
            finally { _process.Dispose(); }
        }
    }

    /// <summary>An MCP server over Streamable HTTP: each message is a POST, answered with JSON or an event stream.</summary>
    public sealed class HttpMcpTransport : IMcpTransport
    {
        private readonly HttpClient _http;
        private readonly Uri _url;
        private string _session;
        private long _next;

        public HttpMcpTransport(string url, IDictionary<string, string> headers, HttpMessageHandler handler = null)
        {
            _url = new Uri(url);
            _http = handler == null ? new HttpClient(DilanCodeVS.Core.Providers.ProxySettings.InternetHandler(), true) : new HttpClient(handler, false);
            _http.Timeout = TimeSpan.FromMinutes(10);
            foreach (var header in headers) _http.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        public async Task<JObject> RequestAsync(string method, JObject parameters, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _next);
            var message = new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JObject() };
            using (var response = await PostAsync(message, ct).ConfigureAwait(false))
            {
                var type = response.Content.Headers.ContentType?.MediaType ?? "";
                if (type == "text/event-stream")
                {
                    using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync().ConfigureAwait(false), Encoding.UTF8))
                    {
                        var data = new StringBuilder();
                        string line;
                        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (line.StartsWith("data:")) { data.Append(line.Substring(5).TrimStart()); continue; }
                            if (line.Length > 0 || data.Length == 0) continue;
                            JObject reply = null;
                            try { reply = JObject.Parse(data.ToString()); }
                            catch (JsonException) { }
                            data.Clear();
                            if (reply != null && reply["id"] != null && reply["method"] == null && (long?)reply["id"] == id) return McpConnection.Unwrap(reply);
                        }
                    }
                    throw new IOException("The MCP server closed the stream without answering " + method + ".");
                }
                return McpConnection.Unwrap(JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)));
            }
        }

        public async Task NotifyAsync(string method, JObject parameters, CancellationToken ct)
        {
            using (await PostAsync(new JObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters ?? new JObject() }, ct).ConfigureAwait(false)) { }
        }

        private async Task<HttpResponseMessage> PostAsync(JObject message, CancellationToken ct)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(message.ToString(Formatting.None), Encoding.UTF8, "application/json") };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (_session != null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var values)) _session = values.FirstOrDefault() ?? _session;
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                response.Dispose();
                throw new HttpRequestException($"The MCP server answered {(int)response.StatusCode} {response.ReasonPhrase}. {body}".Trim());
            }
            return response;
        }

        public void Dispose() => _http.Dispose();
    }

    /// <summary>One MCP server of the built-in agent: connects, lists its tools and calls them.</summary>
    public sealed class McpConnection : IDisposable
    {
        private readonly JObject _config;
        private readonly string _workingDirectory;
        private readonly HttpMessageHandler _handler;
        private IMcpTransport _transport;

        public McpConnection(string name, JObject config, string workingDirectory, HttpMessageHandler handler = null)
        {
            Name = name;
            _config = config;
            _workingDirectory = workingDirectory;
            _handler = handler;
        }

        public string Name { get; }
        /// <summary>pending, connected, failed or disabled, like the CLI reports.</summary>
        public string Status { get; private set; } = "pending";
        public string Error { get; private set; }
        public IReadOnlyList<JObject> Tools { get; private set; } = new JObject[0];
        public JObject ServerInfo { get; private set; }

        public async Task ConnectAsync(CancellationToken ct)
        {
            try
            {
                _transport = CreateTransport();
                var init = await _transport.RequestAsync("initialize", new JObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JObject { ["roots"] = new JObject { ["listChanged"] = false } },
                    ["clientInfo"] = new JObject { ["name"] = "dilan-code-vs", ["version"] = "1.2" },
                }, ct).ConfigureAwait(false);
                ServerInfo = init["serverInfo"] as JObject;
                await _transport.NotifyAsync("notifications/initialized", null, ct).ConfigureAwait(false);
                var tools = new List<JObject>();
                string cursor = null;
                do
                {
                    var page = await _transport.RequestAsync("tools/list", cursor == null ? new JObject() : new JObject { ["cursor"] = cursor }, ct).ConfigureAwait(false);
                    tools.AddRange((page["tools"] as JArray ?? new JArray()).OfType<JObject>());
                    cursor = (string)page["nextCursor"];
                } while (!string.IsNullOrEmpty(cursor) && tools.Count < 1000);
                Tools = tools;
                Status = "connected";
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested)
            {
                Status = "failed";
                Error = ex is OperationCanceledException ? "It did not answer in time." : ex.Message;
                if (_transport is StdioMcpTransport stdio && stdio.Stderr.Trim().Length > 0) Error += " " + stdio.Stderr.Trim();
                _transport?.Dispose();
                _transport = null;
            }
        }

        private IMcpTransport CreateTransport()
        {
            var type = (string)_config["type"] ?? (_config["url"] != null ? "http" : "stdio");
            if (type == "sse") throw new NotSupportedException("SSE servers (the old MCP transport) are not supported by the built-in agent; use the HTTP address of the server.");
            if (type == "http")
                return new HttpMcpTransport(Expand((string)_config["url"]), Map(_config["headers"]), _handler);
            var command = Expand((string)_config["command"]);
            if (string.IsNullOrWhiteSpace(command)) throw new InvalidOperationException("The server has no command.");
            var args = (_config["args"] as JArray ?? new JArray()).Select(a => Expand((string)a)).ToList();
            return new StdioMcpTransport(command, args, Map(_config["env"]), _workingDirectory);
        }

        private static Dictionary<string, string> Map(JToken token)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (token is JObject values) foreach (var pair in values.Properties()) map[pair.Name] = Expand((string)pair.Value);
            return map;
        }

        /// <summary>${VAR} and ${VAR:-default}, as in .mcp.json.</summary>
        public static string Expand(string text) => text == null ? null : Regex.Replace(text, @"\$\{([A-Za-z_][A-Za-z0-9_]*)(?::-([^}]*))?\}", m =>
        {
            var value = Environment.GetEnvironmentVariable(m.Groups[1].Value);
            return !string.IsNullOrEmpty(value) ? value : m.Groups[2].Success ? m.Groups[2].Value : "";
        });

        public async Task<ToolResult> CallAsync(string tool, JObject arguments, CancellationToken ct)
        {
            if (_transport == null) return ToolResult.Error($"The MCP server {Name} is not connected. {Error}".Trim());
            var result = await _transport.RequestAsync("tools/call", new JObject { ["name"] = tool, ["arguments"] = arguments ?? new JObject() }, ct).ConfigureAwait(false);
            var parts = new List<string>();
            foreach (var block in (result["content"] as JArray ?? new JArray()).OfType<JObject>())
            {
                switch ((string)block["type"])
                {
                    case "text": parts.Add((string)block["text"]); break;
                    case "resource": parts.Add((string)block["resource"]?["text"] ?? "[resource " + (string)block["resource"]?["uri"] + "]"); break;
                    case "resource_link": parts.Add("[resource " + (string)block["uri"] + "]"); break;
                    default: parts.Add("[" + (string)block["type"] + "]"); break;
                }
            }
            if (parts.Count == 0 && result["structuredContent"] != null) parts.Add(result["structuredContent"].ToString(Formatting.None));
            return new ToolResult(BuiltinTools.Shorten(string.Join("\n", parts)), (bool?)result["isError"] == true);
        }

        public static JObject Unwrap(JObject reply)
        {
            if (reply["error"] is JObject error) throw new InvalidOperationException("MCP error " + (string)error["code"] + ": " + (string)error["message"]);
            return reply["result"] as JObject ?? new JObject();
        }

        public void Dispose()
        {
            _transport?.Dispose();
            _transport = null;
        }
    }

    /// <summary>The MCP servers of a session: connects them in the background and offers their tools as mcp__server__tool.</summary>
    public sealed class McpManager : IDisposable
    {
        private readonly List<McpConnection> _connections = new List<McpConnection>();
        private readonly HashSet<string> _disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Task _ready = Task.CompletedTask;

        public void Start(IReadOnlyDictionary<string, JObject> servers, string workingDirectory, HttpMessageHandler handler = null)
        {
            foreach (var server in servers)
            {
                if ((bool?)server.Value["disabled"] == true) _disabled.Add(server.Key);
                _connections.Add(new McpConnection(server.Key, server.Value, workingDirectory, handler));
            }
            var timeout = int.TryParse(Environment.GetEnvironmentVariable("MCP_TIMEOUT"), out var ms) && ms > 0 ? ms : 30000;
            _ready = Task.WhenAll(_connections.Where(c => !_disabled.Contains(c.Name)).Select(c => Task.Run(async () =>
            {
                using (var cts = new CancellationTokenSource(timeout)) await c.ConnectAsync(cts.Token).ConfigureAwait(false);
            })));
        }

        public IReadOnlyList<McpConnection> Connections => _connections;

        /// <summary>Waits for the servers that are still connecting.</summary>
        public Task ReadyAsync() => _ready;

        public static string ToolName(string server, string tool)
        {
            var name = "mcp__" + Regex.Replace(server, "[^A-Za-z0-9_-]", "_") + "__" + Regex.Replace(tool, "[^A-Za-z0-9_-]", "_");
            return name.Length <= 64 ? name : name.Substring(0, 64);
        }

        public IEnumerable<AgentTool> Tools()
        {
            foreach (var connection in _connections.Where(c => c.Status == "connected" && !_disabled.Contains(c.Name)))
                foreach (var tool in connection.Tools)
                {
                    var name = (string)tool["name"];
                    var readOnly = (bool?)tool["annotations"]?["readOnlyHint"] == true;
                    var schema = tool["inputSchema"] as JObject ?? new JObject { ["type"] = "object", ["properties"] = new JObject() };
                    var target = connection;
                    yield return new AgentTool(ToolName(connection.Name, name), (string)tool["description"] ?? name,
                        readOnly ? ToolKind.Read : ToolKind.Execute, schema, (input, context, ct) => target.CallAsync(name, input, ct));
                }
        }

        public JArray Status() => new JArray(_connections.Select(c => new JObject
        {
            ["name"] = c.Name,
            ["status"] = _disabled.Contains(c.Name) ? "disabled" : c.Status,
            ["error"] = c.Error,
            ["serverInfo"] = c.ServerInfo,
            ["tools"] = new JArray(c.Tools.Select(t => new JObject { ["name"] = (string)t["name"] })),
        }));

        public async Task ToggleAsync(string name, bool enabled)
        {
            var connection = _connections.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("There is no MCP server named " + name + ".");
            if (!enabled)
            {
                _disabled.Add(connection.Name);
                return;
            }
            _disabled.Remove(connection.Name);
            if (connection.Status != "connected")
                using (var cts = new CancellationTokenSource(30000)) await connection.ConnectAsync(cts.Token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (var connection in _connections) connection.Dispose();
        }
    }
}
