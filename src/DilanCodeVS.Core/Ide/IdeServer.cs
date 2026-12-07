using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Ide
{
    /// <summary>
    /// MCP server over WebSocket that the Claude Code CLI discovers through
    /// ~/.claude/ide/[port].lock. It is the same mechanism the VS Code extension uses.
    /// </summary>
    public sealed class IdeServer : IDisposable
    {
        private readonly IIdeHost _host;
        private readonly string _lockDirectory;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly ConcurrentDictionary<WebSocketConnection, CancellationTokenSource> _clients =
            new ConcurrentDictionary<WebSocketConnection, CancellationTokenSource>();
        private TcpListener _listener;

        public IdeServer(IIdeHost host, string ideName = "Visual Studio", string lockDirectory = null)
        {
            _host = host;
            IdeName = ideName;
            _lockDirectory = lockDirectory ?? Path.Combine(ClaudeHome, "ide");
        }

        public static string ClaudeHome =>
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is string dir && dir.Length > 0
                ? dir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

        public string IdeName { get; }
        /// <summary>The IDE's own tools, besides those of the standard protocol.</summary>
        public List<IdeTool> Tools { get; } = new List<IdeTool>();
        public int Port { get; private set; }
        public string AuthToken { get; private set; }
        public int ClientCount => _clients.Count;
        public string LockFilePath => Path.Combine(_lockDirectory, Port + ".lock");
        public Action<string> Log { get; set; } = _ => { };
        /// <summary>
        /// Handles the "dilan/remote" method: remote control of the extension for development (send a prompt to the chat,
        /// read its state). Null (the default) leaves the method unknown. Same authentication as the rest of the server.
        /// </summary>
        public Func<JObject, CancellationToken, Task<JObject>> RemoteHandler { get; set; }

        public async Task StartAsync()
        {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            AuthToken = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            await WriteLockFileAsync().ConfigureAwait(false);
            _ = Task.Run(AcceptLoopAsync);
        }

        /// <summary>Must be called when the open solution changes.</summary>
        public async Task WriteLockFileAsync()
        {
            var folders = await _host.GetWorkspaceFoldersAsync().ConfigureAwait(false);
            Directory.CreateDirectory(_lockDirectory);
            File.WriteAllText(LockFilePath, JsonConvert.SerializeObject(new
            {
                pid = Process.GetCurrentProcess().Id,
                workspaceFolders = folders,
                ideName = IdeName,
                transport = "ws",
                authToken = AuthToken,
            }));
        }

        /// <summary>Environment variables so a CLI started from the IDE connects to this server.</summary>
        public IDictionary<string, string> TerminalEnvironment => new Dictionary<string, string>
        {
            ["CLAUDE_CODE_SSE_PORT"] = Port.ToString(),
            ["ENABLE_IDE_INTEGRATION"] = "true",
        };

        public Task NotifySelectionChangedAsync(SelectionInfo selection) =>
            BroadcastAsync("selection_changed", new JObject
            {
                ["text"] = selection.Text,
                ["filePath"] = selection.FilePath,
                ["fileUrl"] = ToUri(selection.FilePath),
                ["selection"] = SelectionRange(selection),
            });

        /// <summary>0-based lines; equivalent to "Insert @mention" in VS Code.</summary>
        public Task NotifyAtMentionedAsync(string filePath, int lineStart, int lineEnd) =>
            BroadcastAsync("at_mentioned", new JObject
            {
                ["filePath"] = filePath,
                ["lineStart"] = lineStart,
                ["lineEnd"] = lineEnd,
            });

        private async Task BroadcastAsync(string method, JObject parameters)
        {
            var text = new JObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }.ToString(Formatting.None);
            foreach (var client in _clients.Keys)
            {
                try { await client.SendAsync(text, _stop.Token).ConfigureAwait(false); }
                catch (Exception ex) { Log($"Could not notify {method}: {ex.Message}"); }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception) { return; }
                _ = Task.Run(() => ServeAsync(tcp));
            }
        }

        private async Task ServeAsync(TcpClient tcp)
        {
            WebSocketConnection socket = null;
            var disconnected = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            try
            {
                using (tcp)
                {
                    socket = await WebSocketConnection.AcceptAsync(tcp.GetStream(), AuthToken, _stop.Token).ConfigureAwait(false);
                    if (socket == null) return;
                    _clients[socket] = disconnected;
                    Log("Claude Code connected.");

                    string message;
                    while ((message = await socket.ReceiveAsync(_stop.Token).ConfigureAwait(false)) != null)
                    {
                        var text = message;
                        // In parallel: openDiff waits for the user and must not block the rest.
                        _ = Task.Run(() => HandleAsync(socket, text, disconnected.Token));
                    }
                }
            }
            catch (Exception ex) { Log("Connection closed: " + ex.Message); }
            finally
            {
                disconnected.Cancel();
                if (socket != null)
                {
                    _clients.TryRemove(socket, out _);
                    socket.Dispose();
                }
            }
        }

        private async Task HandleAsync(WebSocketConnection socket, string text, CancellationToken ct)
        {
            JToken id = null;
            try
            {
                var request = JObject.Parse(text);
                id = request["id"];
                var method = (string)request["method"];
                if (id == null || method == null) return; // notifications and responses

                var parameters = request["params"] as JObject ?? new JObject();
                JObject result;
                switch (method)
                {
                    case "initialize":
                        result = new JObject
                        {
                            ["protocolVersion"] = (string)parameters["protocolVersion"] ?? "2025-03-26",
                            ["capabilities"] = new JObject { ["tools"] = new JObject() },
                            ["serverInfo"] = new JObject { ["name"] = "claude-code-visual-studio", ["version"] = "0.1.0" },
                        };
                        break;
                    case "ping":
                        result = new JObject();
                        break;
                    case "tools/list":
                        var described = IdeToolCatalog.Describe();
                        foreach (var tool in Tools) described.Add(tool.Describe());
                        result = new JObject { ["tools"] = described };
                        break;
                    case "tools/call":
                        result = await CallToolAsync((string)parameters["name"], parameters["arguments"] as JObject ?? new JObject(), ct).ConfigureAwait(false);
                        break;
                    case "dilan/remote" when RemoteHandler != null:
                        // Development remote control (not a tool: agents do not see it). Only when the IDE enables it.
                        result = await RemoteHandler(parameters, ct).ConfigureAwait(false);
                        break;
                    default:
                        await ReplyErrorAsync(socket, id, -32601, "Method not found: " + method, ct).ConfigureAwait(false);
                        return;
                }
                await socket.SendAsync(new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToString(Formatting.None), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log("IDE request error: " + ex);
                if (id != null)
                {
                    try { await ReplyErrorAsync(socket, id, -32603, ex.Message, ct).ConfigureAwait(false); }
                    catch (Exception) { /* la conexión ya no existe */ }
                }
            }
        }

        private static Task ReplyErrorAsync(WebSocketConnection socket, JToken id, int code, string message, CancellationToken ct) =>
            socket.SendAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JObject { ["code"] = code, ["message"] = message },
            }.ToString(Formatting.None), ct);

        /// <summary>Standard IDE tools that the built-in agent also offers; the rest belong to the CLI's diff flow.</summary>
        private static readonly string[] AgentStandardTools = { "getDiagnostics", "getOpenEditors", "getCurrentSelection", "openFile" };

        /// <summary>Tool definitions for the built-in agent (name, description, inputSchema, readOnly).</summary>
        public JArray AgentToolDefinitions()
        {
            var result = new JArray();
            foreach (var tool in IdeToolCatalog.Describe().OfType<JObject>().Where(t => AgentStandardTools.Contains((string)t["name"])))
            {
                tool["readOnly"] = true;
                result.Add(tool);
            }
            foreach (var tool in Tools)
            {
                var described = tool.Describe();
                described["readOnly"] = tool.ReadOnly;
                result.Add(described);
            }
            return result;
        }

        /// <summary>Calls a tool in process, as tools/call does for the CLI. The result has content and isError.</summary>
        public Task<JObject> CallAsync(string name, JObject args, CancellationToken ct) => CallToolAsync(name, args ?? new JObject(), ct);

        private async Task<JObject> CallToolAsync(string name, JObject args, CancellationToken ct)
        {
            switch (name)
            {
                case "openFile":
                {
                    var path = Required(args, "filePath");
                    await _host.OpenFileAsync(path, (string)args["startText"], (string)args["endText"], (bool?)args["makeFrontmost"] ?? true).ConfigureAwait(false);
                    return Text("Opened file: " + path);
                }
                case "openDiff":
                {
                    var diff = await _host.ShowDiffAsync(new DiffRequest
                    {
                        OldFilePath = Required(args, "old_file_path"),
                        NewFilePath = Required(args, "new_file_path"),
                        NewContents = (string)args["new_file_contents"] ?? "",
                        TabName = Required(args, "tab_name"),
                    }, ct).ConfigureAwait(false);
                    return diff.Accepted ? Text("FILE_SAVED", diff.FinalContents) : Text("DIFF_REJECTED", (string)args["tab_name"]);
                }
                case "getCurrentSelection":
                case "getLatestSelection":
                {
                    var selection = await _host.GetSelectionAsync().ConfigureAwait(false);
                    if (selection == null) return Json(new JObject { ["success"] = false, ["message"] = "No active editor found" });
                    return Json(new JObject
                    {
                        ["success"] = true,
                        ["text"] = selection.Text,
                        ["filePath"] = selection.FilePath,
                        ["selection"] = SelectionRange(selection),
                    });
                }
                case "getOpenEditors":
                {
                    var tabs = await _host.GetOpenEditorsAsync().ConfigureAwait(false);
                    return Json(new JObject
                    {
                        ["tabs"] = new JArray(tabs.Select(t => new JObject
                        {
                            ["uri"] = ToUri(t.FilePath),
                            ["isActive"] = t.IsActive,
                            ["label"] = Path.GetFileName(t.FilePath),
                            ["languageId"] = t.LanguageId,
                            ["isDirty"] = t.IsDirty,
                        })),
                    });
                }
                case "getWorkspaceFolders":
                {
                    var folders = await _host.GetWorkspaceFoldersAsync().ConfigureAwait(false);
                    return Json(new JObject
                    {
                        ["success"] = true,
                        ["folders"] = new JArray(folders.Select(f => new JObject
                        {
                            ["name"] = Path.GetFileName(f.TrimEnd('\\', '/')),
                            ["uri"] = ToUri(f),
                            ["path"] = f,
                        })),
                        ["rootPath"] = folders.FirstOrDefault(),
                    });
                }
                case "getDiagnostics":
                {
                    var files = await _host.GetDiagnosticsAsync(FromUri((string)args["uri"])).ConfigureAwait(false);
                    return Json(new JArray(files.Select(f => new JObject
                    {
                        ["uri"] = ToUri(f.FilePath),
                        ["diagnostics"] = new JArray(f.Diagnostics.Select(d => new JObject
                        {
                            ["message"] = d.Message,
                            ["severity"] = d.Severity,
                            ["range"] = new JObject
                            {
                                ["start"] = Position(d.Line, d.Character),
                                ["end"] = Position(d.Line, d.Character),
                            },
                            ["source"] = d.Source,
                        })),
                    })));
                }
                case "checkDocumentDirty":
                {
                    var path = Required(args, "filePath");
                    var dirty = await _host.IsDirtyAsync(path).ConfigureAwait(false);
                    return Json(dirty == null
                        ? NotOpen(path)
                        : new JObject { ["success"] = true, ["filePath"] = path, ["isDirty"] = dirty, ["isUntitled"] = false });
                }
                case "saveDocument":
                {
                    var path = Required(args, "filePath");
                    var saved = await _host.SaveAsync(path).ConfigureAwait(false);
                    return Json(saved == null
                        ? NotOpen(path)
                        : new JObject { ["success"] = true, ["filePath"] = path, ["saved"] = saved, ["message"] = "Document saved" });
                }
                case "close_tab":
                    await _host.CloseDiffAsync(Required(args, "tab_name")).ConfigureAwait(false);
                    return Text("TAB_CLOSED");
                case "closeAllDiffTabs":
                    return Text($"CLOSED_{await _host.CloseAllDiffsAsync().ConfigureAwait(false)}_DIFF_TABS");
                default:
                    var custom = Tools.FirstOrDefault(t => t.Name == name) ?? throw new ArgumentException("Unknown tool: " + name);
                    try
                    {
                        var value = await custom.InvokeAsync(args, ct).ConfigureAwait(false);
                        return value.Type == JTokenType.String ? Text((string)value) : Json(value);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        // Tool error (not a protocol error): the model reads it and can correct itself.
                        var failed = Text(ex.Message);
                        failed["isError"] = true;
                        return failed;
                    }
            }
        }

        private static string Required(JObject args, string name) =>
            (string)args[name] ?? throw new ArgumentException("Missing argument: " + name);

        private static JObject NotOpen(string path) =>
            new JObject { ["success"] = false, ["message"] = "Document not open: " + path };

        private static JObject Text(params string[] texts) => new JObject
        {
            ["content"] = new JArray(texts.Select(t => new JObject { ["type"] = "text", ["text"] = t ?? "" })),
        };

        private static JObject Json(JToken value) => Text(value.ToString(Formatting.None));

        private static JObject Position(int line, int character) => new JObject { ["line"] = line, ["character"] = character };

        private static JObject SelectionRange(SelectionInfo s) => new JObject
        {
            ["start"] = Position(s.StartLine, s.StartCharacter),
            ["end"] = Position(s.EndLine, s.EndCharacter),
            ["isEmpty"] = s.IsEmpty,
        };

        internal static string ToUri(string path) =>
            Uri.TryCreate(path, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : path;

        internal static string FromUri(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : value;
        }

        public void Dispose()
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            _listener?.Stop();
            foreach (var client in _clients.Keys) client.Dispose();
            try { if (Port != 0) File.Delete(LockFilePath); }
            catch (IOException) { }
        }
    }
}
