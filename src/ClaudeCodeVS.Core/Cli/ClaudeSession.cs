using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCodeVS.Core.Cli
{
    public sealed class ClaudeSessionOptions
    {
        public string ExecutablePath { get; set; }
        public string WorkingDirectory { get; set; }
        public string PermissionMode { get; set; }
        public string Model { get; set; }
        public string ResumeSessionId { get; set; }
        public string AppendSystemPrompt { get; set; }
        /// <summary>Permite elegir el modo bypassPermissions (desactivado por defecto).</summary>
        public bool AllowBypassPermissions { get; set; }
        /// <summary>Usar ANTHROPIC_API_KEY si existe (facturación aparte de la suscripción).</summary>
        public bool AllowApiKey { get; set; }
        public string SystemPrompt { get; set; }
        /// <summary>Sin herramientas, configuración, hooks, MCP ni historial: para completar código.</summary>
        public bool Isolated { get; set; }
        /// <summary>Puerto y token del <c>IdeServer</c>; si se indican, el CLI recibe las herramientas del IDE.</summary>
        public int IdePort { get; set; }
        public string IdeAuthToken { get; set; }
        /// <summary>low, medium, high, xhigh o max; vacío: el configurado en Claude Code.</summary>
        public string Effort { get; set; }
        /// <summary>Al reanudar, continuar en una conversación nueva sin tocar la original.</summary>
        public bool ForkSession { get; set; }
        /// <summary>El CLI crea un worktree de git para que la sesión no comparta la copia de trabajo.</summary>
        public bool Worktree { get; set; }
        /// <summary>Impide que Claude lea los ficheros de secretos habituales.</summary>
        public bool ProtectSecrets { get; set; }
        /// <summary>Carpeta fuera del proyecto a la que Claude puede acceder (adjuntos).</summary>
        public string AdditionalDirectory { get; set; }
        /// <summary>Tras cada turno el CLI propone el siguiente mensaje (usa algo de cuota).</summary>
        public bool PromptSuggestions { get; set; }
        /// <summary>Conecta con Claude in Chrome.</summary>
        public bool Chrome { get; set; }
    }

    public sealed class PermissionDecision
    {
        public bool Allow { get; set; }
        public JObject UpdatedInput { get; set; }
        public JArray UpdatedPermissions { get; set; }
        public string DenyMessage { get; set; }
    }

    /// <summary>
    /// Un proceso del CLI en modo stream-json bidireccional: el mismo protocolo que usa el Agent SDK.
    /// </summary>
    public sealed class ClaudeSession : IDisposable
    {
        public const string McpServerName = "visualstudio";
        private readonly ClaudeSessionOptions _options;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JObject>> _pending =
            new ConcurrentDictionary<string, TaskCompletionSource<JObject>>();
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _incoming =
            new ConcurrentDictionary<string, CancellationTokenSource>();
        private Process _process;
        private string _mcpConfigPath;
        private int _nextRequest;
        private volatile bool _disposed;

        public ClaudeSession(ClaudeSessionOptions options) => _options = options;

        /// <summary>Cada línea de salida del CLI que no es de control.</summary>
        public event Action<JObject> MessageReceived;
        public event Action<int, string> Exited;
        /// <summary>Pregunta al usuario si permite una herramienta.</summary>
        public Func<JObject, CancellationToken, Task<PermissionDecision>> PermissionHandler { get; set; }
        /// <summary>
        /// Se llama antes de que una herramienta modifique un fichero (con su ruta), también cuando no hace falta permiso.
        /// El CLI espera a que termine. Debe asignarse antes de <see cref="InitializeAsync"/>.
        /// </summary>
        public Func<string, Task> BeforeEdit { get; set; }
        private const string EditHook = "vs_before_edit";

        public bool IsRunning => _process != null && !_disposed && !_process.HasExited;

        public void Start()
        {
            var args = new List<string>
            {
                "-p", "--input-format", "stream-json", "--output-format", "stream-json",
                "--verbose", "--include-partial-messages", "--permission-prompt-tool", "stdio",
            };
            if (!string.IsNullOrEmpty(_options.PermissionMode) && _options.PermissionMode != "default")
                args.AddRange(new[] { "--permission-mode", _options.PermissionMode });
            if (!string.IsNullOrEmpty(_options.Model)) args.AddRange(new[] { "--model", _options.Model });
            if (!string.IsNullOrEmpty(_options.ResumeSessionId)) args.AddRange(new[] { "--resume", _options.ResumeSessionId });
            if (!string.IsNullOrEmpty(_options.AppendSystemPrompt))
                args.AddRange(new[] { "--append-system-prompt", _options.AppendSystemPrompt });
            if (_options.AllowBypassPermissions) args.Add("--allow-dangerously-skip-permissions");
            if (!string.IsNullOrEmpty(_options.SystemPrompt)) args.AddRange(new[] { "--system-prompt", _options.SystemPrompt });
            if (_options.Isolated) args.AddRange(new[] { "--tools", "", "--safe-mode", "--strict-mcp-config", "--no-session-persistence" });
            if (!string.IsNullOrEmpty(_options.Effort)) args.AddRange(new[] { "--effort", _options.Effort });
            if (_options.ForkSession && !string.IsNullOrEmpty(_options.ResumeSessionId)) args.Add("--fork-session");
            if (_options.Worktree) args.Add("--worktree");
            if (_options.PromptSuggestions) args.AddRange(new[] { "--prompt-suggestions", "true" });
            if (_options.Chrome) args.Add("--chrome");
            if (!string.IsNullOrEmpty(_options.AdditionalDirectory)) args.AddRange(new[] { "--add-dir", _options.AdditionalDirectory });
            var denied = new List<string>();
            if (_options.IdePort > 0)
            {
                _mcpConfigPath = WriteMcpConfig(_options.IdePort, _options.IdeAuthToken);
                args.AddRange(new[] { "--mcp-config", _mcpConfigPath });
                // openDiff y similares los gestiona el propio plugin; el modelo solo consulta el IDE.
                denied.AddRange(new[] { "openDiff", "close_tab", "closeAllDiffTabs", "saveDocument" }
                    .Select(t => $"mcp__{McpServerName}__{t}"));
            }
            if (_options.ProtectSecrets) denied.AddRange(Safety.SecretDenyRules);
            if (denied.Count > 0) args.AddRange(new[] { "--disallowedTools", string.Join(",", denied) });

            var info = new ProcessStartInfo
            {
                FileName = _options.ExecutablePath,
                Arguments = string.Join(" ", args.Select(Quote)),
                WorkingDirectory = _options.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // Un .cmd (instalación npm) necesita cmd.exe como intérprete.
            if (_options.ExecutablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                info.Arguments = $"/d /s /c \"{Quote(_options.ExecutablePath)} {info.Arguments}\"";
                info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            }

            // Copias de seguridad de los ficheros editados, para poder deshacer cambios.
            info.EnvironmentVariables["CLAUDE_CODE_ENABLE_SDK_FILE_CHECKPOINTING"] = "1";
            // Claude con la suscripción, u otro proveedor con su propia dirección y clave.
            Providers.ModelProvider.Apply(info.EnvironmentVariables, _options.AllowApiKey);
            _process = Process.Start(info);
            _ = Task.Run(ReadLoopAsync);
        }

        /// <summary>Envía un turno del usuario. <paramref name="content"/> son bloques de la API (texto, imagen).</summary>
        public Task SendUserMessageAsync(JArray content, string messageId = null) => WriteAsync(new JObject
        {
            ["type"] = "user",
            ["uuid"] = messageId ?? Guid.NewGuid().ToString(),
            ["message"] = new JObject { ["role"] = "user", ["content"] = content },
            ["parent_tool_use_id"] = null,
        });

        public Task SendUserTextAsync(string text) =>
            SendUserMessageAsync(new JArray(new JObject { ["type"] = "text", ["text"] = text }));

        /// <summary>Devuelve los ficheros al estado anterior al mensaje indicado.</summary>
        public Task<JObject> RewindFilesAsync(string userMessageId, bool dryRun) =>
            ControlAsync(new JObject { ["subtype"] = "rewind_files", ["user_message_id"] = userMessageId, ["dry_run"] = dryRun });

        public Task<JObject> InitializeAsync()
        {
            var request = new JObject { ["subtype"] = "initialize" };
            if (BeforeEdit != null)
                request["hooks"] = new JObject
                {
                    ["PreToolUse"] = new JArray(new JObject
                    {
                        ["matcher"] = "Edit|Write|MultiEdit|NotebookEdit",
                        ["hookCallbackIds"] = new JArray(EditHook),
                    }),
                };
            return ControlAsync(request);
        }
        public Task<JObject> InterruptAsync() => ControlAsync(new JObject { ["subtype"] = "interrupt" });
        public Task<JObject> McpToggleAsync(string serverName, bool enabled) =>
            ControlAsync(new JObject { ["subtype"] = "mcp_toggle", ["serverName"] = serverName, ["enabled"] = enabled });
        public Task<JObject> McpStatusAsync() => ControlAsync(new JObject { ["subtype"] = "mcp_status" });
        public Task<JObject> SetPermissionModeAsync(string mode) =>
            ControlAsync(new JObject { ["subtype"] = "set_permission_mode", ["mode"] = mode });
        public Task<JObject> SetModelAsync(string model) =>
            ControlAsync(new JObject { ["subtype"] = "set_model", ["model"] = string.IsNullOrEmpty(model) ? "default" : model });

        /// <summary>Otra petición de control (side_question, get_usage, remote_control...).</summary>
        public Task<JObject> RequestAsync(string subtype, JObject arguments = null)
        {
            var request = arguments == null ? new JObject() : (JObject)arguments.DeepClone();
            request["subtype"] = subtype;
            // Una pregunta aparte llama al modelo y puede tardar.
            return ControlAsync(request, TimeSpan.FromMinutes(subtype == "side_question" ? 5 : 1));
        }

        private async Task<JObject> ControlAsync(JObject request, TimeSpan? timeout = null)
        {
            var id = "vs_" + Interlocked.Increment(ref _nextRequest);
            var completion = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            await WriteAsync(new JObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request }).ConfigureAwait(false);
            if (await Task.WhenAny(completion.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(60))).ConfigureAwait(false) != completion.Task)
            {
                _pending.TryRemove(id, out _);
                throw new TimeoutException("Claude Code did not answer " + (string)request["subtype"]);
            }
            return await completion.Task.ConfigureAwait(false);
        }

        private async Task WriteAsync(JObject message)
        {
            if (!IsRunning) throw new InvalidOperationException("The Claude Code process is not running.");
            var bytes = new UTF8Encoding(false).GetBytes(message.ToString(Formatting.None) + "\n");
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var stream = _process.StandardInput.BaseStream;
                await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }

        private async Task ReadLoopAsync()
        {
            var process = _process;
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                string line;
                while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    if (line.Length == 0 || line[0] != '{') continue;
                    try { Dispatch(Parse(line)); }
                    catch (Exception ex) { Trace.WriteLine("Ignored Claude Code message: " + ex.Message); }
                }
                process.WaitForExit();
                var stderr = await errors.ConfigureAwait(false);
                if (!_disposed) Exited?.Invoke(process.ExitCode, stderr);
            }
            catch (Exception ex)
            {
                if (!_disposed) Exited?.Invoke(-1, ex.Message);
            }
            finally
            {
                foreach (var pending in _pending.Values) pending.TrySetException(new IOException("Claude Code exited."));
                foreach (var incoming in _incoming.Values) incoming.Cancel();
            }
        }

        // Sin DateParseHandling.None, Json.NET reescribe las fechas que aparecen en las entradas de herramientas.
        private static JObject Parse(string line)
        {
            using (var reader = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None })
                return JObject.Load(reader);
        }

        private void Dispatch(JObject message)
        {
            switch ((string)message["type"])
            {
                case "control_response":
                {
                    var response = (JObject)message["response"];
                    if (!_pending.TryRemove((string)response["request_id"], out var completion)) return;
                    if ((string)response["subtype"] == "error")
                        completion.TrySetException(new InvalidOperationException((string)response["error"]));
                    else
                        completion.TrySetResult(response["response"] as JObject ?? new JObject());
                    return;
                }
                case "control_request":
                    _ = Task.Run(() => AnswerAsync((string)message["request_id"], (JObject)message["request"]));
                    return;
                case "control_cancel_request":
                    if (_incoming.TryGetValue((string)message["request_id"], out var source)) source.Cancel();
                    return;
                default:
                    MessageReceived?.Invoke(message);
                    return;
            }
        }

        private async Task AnswerAsync(string requestId, JObject request)
        {
            var cancel = new CancellationTokenSource();
            _incoming[requestId] = cancel;
            JObject response;
            try
            {
                if ((string)request["subtype"] == "hook_callback" && (string)request["callback_id"] == EditHook)
                {
                    var input = request["input"]?["tool_input"];
                    var path = (string)input?["file_path"] ?? (string)input?["notebook_path"];
                    if (path != null && BeforeEdit != null) await BeforeEdit(path).ConfigureAwait(false);
                    // Respuesta vacía: el hook no decide nada sobre el permiso.
                    response = new JObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = new JObject() };
                }
                else
                {
                    if ((string)request["subtype"] != "can_use_tool")
                        throw new NotSupportedException("Unsupported control request: " + (string)request["subtype"]);

                    var decision = PermissionHandler == null
                        ? new PermissionDecision { DenyMessage = "No permission handler" }
                        : await PermissionHandler(request, cancel.Token).ConfigureAwait(false);

                    var body = decision.Allow
                        ? new JObject { ["behavior"] = "allow", ["updatedInput"] = decision.UpdatedInput ?? request["input"] }
                        : new JObject { ["behavior"] = "deny", ["message"] = decision.DenyMessage ?? "The user rejected this action." };
                    if (decision.Allow && decision.UpdatedPermissions != null) body["updatedPermissions"] = decision.UpdatedPermissions;
                    response = new JObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = body };
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                response = new JObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = ex.Message };
            }
            finally { _incoming.TryRemove(requestId, out _); }

            if (cancel.IsCancellationRequested || !IsRunning) return;
            try { await WriteAsync(new JObject { ["type"] = "control_response", ["response"] = response }).ConfigureAwait(false); }
            catch (Exception ex) { Trace.WriteLine("Could not answer the permission request: " + ex.Message); }
        }

        /// <summary>Fichero temporal para --mcp-config; quien lo crea debe borrarlo.</summary>
        public static string WriteMcpConfig(int port, string authToken)
        {
            var path = Path.Combine(Path.GetTempPath(), "claude-vs-mcp-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, new JObject
            {
                ["mcpServers"] = new JObject
                {
                    // El CLI descarta el tipo interno "ws-ide" desde --mcp-config; se registra como
                    // servidor WebSocket normal y las herramientas de UI se excluyen con --disallowedTools.
                    [McpServerName] = new JObject
                    {
                        ["type"] = "ws",
                        ["url"] = "ws://127.0.0.1:" + port,
                        ["headers"] = new JObject { ["x-claude-code-ide-authorization"] = authToken },
                    },
                },
            }.ToString());
            return path;
        }

        /// <summary>Entrecomillado según las reglas de CommandLineToArgvW.</summary>
        public static string Quote(string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"', '&', '|', '<', '>', '^' }) < 0) return argument;
            var result = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\') { backslashes++; continue; }
                result.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
                backslashes = 0;
            }
            return result.Append('\\', backslashes * 2).Append('"').ToString();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            var process = _process;
            if (process != null)
            {
                try
                {
                    process.StandardInput.Close(); // fin de entrada: el CLI termina solo
                    if (!process.WaitForExit(2000)) process.Kill();
                }
                catch (Exception ex) { Trace.WriteLine("While closing Claude Code: " + ex.Message); }
            }
            if (_mcpConfigPath != null)
            {
                try { File.Delete(_mcpConfigPath); }
                catch (IOException) { }
            }
        }
    }
}
