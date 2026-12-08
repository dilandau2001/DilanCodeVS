using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Calls the model directly, without the CLI. Requests and streamed events use the Anthropic messages
    /// format; servers with the OpenAI API are translated with <see cref="OpenAITranslator"/>.
    /// </summary>
    public sealed class ModelClient : IDisposable
    {
        private readonly ProviderSettings _settings;
        private readonly HttpClient _client;

        public ModelClient(ProviderSettings settings, HttpMessageHandler handler = null)
        {
            _settings = settings;
            _client = handler == null ? new HttpClient(ProviderHttp.CreateHandler(settings), true) : new HttpClient(handler, false);
            _client.Timeout = Timeout.InfiniteTimeSpan;
        }

        /// <summary>
        /// The context the server says the model has: LM Studio the one it loaded it with (/api/v0/models), other OpenAI-compatible
        /// servers in their list of models (vLLM max_model_len, OpenRouter context_length…); 0 when it does not say. Listing the
        /// models costs nothing: no tokens are sent to the model.
        /// </summary>
        public async Task<int> LoadedContextAsync(string model, CancellationToken ct)
        {
            if (_settings.Kind != ProviderKind.OpenAICompatible || string.IsNullOrEmpty(model)) return 0;
            if (!Uri.TryCreate(_settings.BaseUrl, UriKind.Absolute, out var url)) return 0;
            var lists = new List<string>();
            if (IsLocalServer) lists.Add(url.GetLeftPart(UriPartial.Authority) + "/api/v0/models");
            lists.Add(ProviderSettings.OpenAIBase(_settings.BaseUrl) + "/models");
            foreach (var list in lists)
            {
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (var request = new HttpRequestMessage(HttpMethod.Get, list))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        if (!string.IsNullOrEmpty(_settings.ApiKey))
                        {
                            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _settings.ApiKey);
                            request.Headers.TryAddWithoutValidation("api-key", _settings.ApiKey);
                        }
                        using (var response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false))
                        {
                            if (!response.IsSuccessStatusCode) continue;
                            var window = ContextOf(JToken.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)), model);
                            if (window > 0) return window;
                        }
                    }
                }
                catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is JsonException || e is FormatException || e is InvalidCastException)
                {
                    // Not said there: the next list, or the default.
                }
            }
            return 0;
        }

        /// <summary>The context of a model in a server's list of models, from the field that server uses for it; 0 if none.</summary>
        public static int ContextOf(JToken models, string model)
        {
            var entries = (models as JObject)?["data"] as JArray ?? models as JArray;
            var entry = entries?.OfType<JObject>().FirstOrDefault(m => string.Equals((string)m["id"], model, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return 0;
            foreach (var path in new[] { "loaded_context_length", "context_length", "max_model_len", "context_window", "max_context_length", "max_input_tokens", "top_provider.context_length" })
            {
                var value = entry.SelectToken(path);
                if (value != null && (value.Type == JTokenType.Integer || value.Type == JTokenType.Float) && (long)value > 0) return (int)Math.Min((long)value, int.MaxValue);
            }
            return 0;
        }

        /// <summary>
        /// Sends one request with streaming. Every Anthropic event goes to <paramref name="onEvent"/>; the result
        /// is the complete assistant message (content, stop_reason, usage).
        /// </summary>
        public Task<JObject> StreamAsync(JObject request, Action<JObject> onEvent, CancellationToken ct) => StreamAsync(request, onEvent, null, ct);

        /// <param name="stop">Checked after each event: true stops reading (closing the connection stops the generation) and the
        /// message is returned as it is, with stop_reason "loop".</param>
        public async Task<JObject> StreamAsync(JObject request, Action<JObject> onEvent, Func<bool> stop, CancellationToken ct)
        {
            request = (JObject)request.DeepClone();
            request["stream"] = true;
            if (string.IsNullOrEmpty((string)request["model"])) request["model"] = _settings.Model;
            if (_settings.MaxOutputTokens > 0 && ((int?)request["max_tokens"] ?? int.MaxValue) > _settings.MaxOutputTokens)
                request["max_tokens"] = _settings.MaxOutputTokens;
            var model = (string)request["model"];
            ProviderCost.Check(_settings.Kind, _settings.BaseUrl, model);
            var builder = new MessageBuilder(model);

            var dump = Dump(request);
            var response = await SendWithRetriesAsync(request, ct).ConfigureAwait(false);
            Stream body = null;
            StreamReader reader = null;
            // On .NET Framework closing a response that is still arriving first reads it to the end: Stop would wait
            // until the model finished. When the turn is stopped the read is abandoned at once and the connection is
            // closed in the background.
            void Close()
            {
                try { reader?.Dispose(); body?.Dispose(); response.Dispose(); }
                catch (Exception) { }
            }
            var closed = 0;
            void CloseInBackground() { if (Interlocked.Exchange(ref closed, 1) == 0) Task.Run(Close); }
            try
            {
                var openai = _settings.Kind == ProviderKind.OpenAICompatible ? new OpenAIStreamTranslator(model) : null;
                body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                reader = new StreamReader(body, Encoding.UTF8);
                using (ct.Register(CloseInBackground))
                {
                    string line;
                    while ((line = await ReadLineAsync(reader, ct).ConfigureAwait(false)) != null)
                    {
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        var data = line.Substring(5).Trim();
                        if (data == "[DONE]") break;
                        JObject payload;
                        try { payload = JObject.Parse(data); }
                        catch (JsonException) { continue; }
                        if (payload["error"] != null && (string)payload["type"] != "content_block_delta")
                            throw new ModelException(500, ErrorMessage(data) ?? payload["error"].ToString());
                        var events = openai != null ? openai.Feed(payload).Select(e => e.data) : new[] { payload };
                        foreach (var item in events) Handle(item, builder, onEvent);
                        if (stop != null && stop())
                        {
                            builder.Stopped("loop");
                            // The model is still writing: the connection is closed without waiting for it.
                            CloseInBackground();
                            return Dumped(dump, builder.Build());
                        }
                    }
                }
                if (openai != null) foreach (var item in openai.Finish()) Handle(item.data, builder, onEvent);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                CloseInBackground();
                throw new OperationCanceledException(ct);
            }
            finally
            {
                CloseInBackground();
            }
            return Dumped(dump, builder.Build());
        }

        /// <summary>
        /// For diagnosing models: with DILAN_DUMP set to a folder, each request and its answer are saved there
        /// (without the API key, which travels in the headers).
        /// </summary>
        private string Dump(JObject request)
        {
            var folder = Environment.GetEnvironmentVariable("DILAN_DUMP");
            if (string.IsNullOrEmpty(folder)) return null;
            try
            {
                Directory.CreateDirectory(folder);
                var name = Path.Combine(folder, DateTime.Now.ToString("HHmmss.fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                File.WriteAllText(name + ".request.json", request.ToString());
                if (_settings.Kind == ProviderKind.OpenAICompatible)
                    File.WriteAllText(name + ".openai.json", OpenAIBody(request).ToString());
                return name;
            }
            catch (Exception) { return null; }
        }

        private static JObject Dumped(string name, JObject message)
        {
            if (name != null)
                try { File.WriteAllText(name + ".response.json", message.ToString()); }
                catch (Exception) { }
            return message;
        }

        private static void Handle(JObject item, MessageBuilder builder, Action<JObject> onEvent)
        {
            builder.Add(item);
            onEvent?.Invoke(item);
        }

        /// <summary>One request without streaming events, for summaries, suggestions and side questions.</summary>
        public async Task<string> CompleteAsync(string system, JArray messages, int maxTokens, CancellationToken ct, Action<string> partial = null)
        {
            // One answer to show at once (suggestion, inline chat, quick fix): a thinking model must not think first.
            var request = new JObject { ["system"] = system ?? "", ["messages"] = messages, ["max_tokens"] = maxTokens, [NoThinking] = true };
            var text = new StringBuilder();
            var message = await StreamAsync(request, e =>
            {
                if ((string)e["type"] == "content_block_delta" && (string)e["delta"]?["type"] == "text_delta")
                {
                    text.Append((string)e["delta"]["text"]);
                    partial?.Invoke(text.ToString());
                }
            }, ct).ConfigureAwait(false);
            return string.Concat(message["content"].Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
        }

        /// <summary>
        /// The effort chosen in the panel (low, medium, high, xhigh, max; empty: the server's default), sent to OpenAI-compatible
        /// servers as reasoning_effort. Reasoning models (gpt-oss, o-series, Qwen, Gemma in LM Studio) take low, medium and high.
        /// </summary>
        public string Effort { get; set; }

        // The server said it does not know reasoning_effort (a model that does not reason): it is not sent again.
        private bool _effortRejected;

        /// <summary>The reasoning_effort for an effort of the panel: xhigh and max are high, the most the servers take; null: none.</summary>
        public static string ReasoningEffort(string effort)
        {
            switch ((effort ?? "").Trim().ToLowerInvariant())
            {
                case "low": return "low";
                case "medium": return "medium";
                case "high": case "xhigh": case "max": return "high";
                default: return null;
            }
        }

        /// <summary>Waits before each new attempt when the server is busy or limits the requests (429, 502, 503, 529).</summary>
        public TimeSpan[] RetryDelays { get; set; } = { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60) };

        /// <summary>Told before each wait, for the interface ("busy, retrying in 15 s").</summary>
        public Action<string> Retrying { get; set; }

        /// <summary>
        /// Sends the request; when the server answers that it is busy or limits the requests (free OpenRouter models,
        /// a shared company server) it waits and tries again, as long as it says (Retry-After, at most a minute).
        /// Nothing has been generated yet, so a new attempt costs nothing more.
        /// </summary>
        private async Task<HttpResponseMessage> SendWithRetriesAsync(JObject request, CancellationToken ct)
        {
            for (var attempt = 0; ; attempt++)
            {
                HttpResponseMessage response;
                using (var http = Build(request))
                    response = await _client.SendAsync(http, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return response;
                var status = (int)response.StatusCode;
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();
                // Not every model reasons: without reasoning_effort, the same request again.
                if (status == 400 && !_effortRejected && SendsEffort && (text ?? "").IndexOf("reasoning", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _effortRejected = true;
                    attempt--;
                    continue;
                }
                var busy = status == 429 || status == 502 || status == 503 || status == 529;
                if (!busy || attempt >= RetryDelays.Length) throw new ModelException(status, ErrorMessage(text) ?? response.ReasonPhrase);
                var wait = retryAfter is TimeSpan after && after > TimeSpan.Zero ? (after > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : after) : RetryDelays[attempt];
                Retrying?.Invoke($"The model server is busy ({status}: {ErrorMessage(text) ?? response.ReasonPhrase}). Trying again in {wait.TotalSeconds:0} s ({attempt + 1}/{RetryDelays.Length}).");
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }

        /// <summary>Marks a request whose answer must come without thinking first; it is not sent as such.</summary>
        private const string NoThinking = "dilan_no_thinking";

        /// <summary>LM Studio, Ollama… on this machine: they accept reasoning_effort "none" (remote APIs may reject an unknown value).</summary>
        private bool IsLocalServer =>
            Uri.TryCreate(_settings.BaseUrl ?? "", UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

        private bool SendsEffort => !_effortRejected && _settings.Kind == ProviderKind.OpenAICompatible && ReasoningEffort(Effort) != null;

        /// <summary>The body sent to an OpenAI-compatible server, also for the dump: what is written is what is sent.</summary>
        private JObject OpenAIBody(JObject request)
        {
            var noThinking = (bool?)request[NoThinking] == true;
            if (noThinking) { request = (JObject)request.DeepClone(); request.Remove(NoThinking); }
            var body = OpenAITranslator.ToOpenAI(request, ProviderSettings.OpenAIBase(_settings.BaseUrl).IndexOf("openai.com", StringComparison.OrdinalIgnoreCase) >= 0);
            // Gemma 4 thinks 80 s before a three-line suggestion; with this it answers in about 3 s.
            if (noThinking && IsLocalServer) body["reasoning_effort"] = "none";
            else if (!noThinking && SendsEffort) body["reasoning_effort"] = ReasoningEffort(Effort);
            return body;
        }

        private HttpRequestMessage Build(JObject request)
        {
            var original = request;
            HttpRequestMessage http;
            if ((bool?)request[NoThinking] == true) { request = (JObject)request.DeepClone(); request.Remove(NoThinking); }
            if (_settings.Kind == ProviderKind.OpenAICompatible)
            {
                var baseUrl = ProviderSettings.OpenAIBase(_settings.BaseUrl);
                var body = OpenAIBody(original);
                http = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions")
                {
                    Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrEmpty(_settings.ApiKey))
                {
                    http.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _settings.ApiKey);
                    http.Headers.TryAddWithoutValidation("api-key", _settings.ApiKey);
                }
            }
            else
            {
                http = new HttpRequestMessage(HttpMethod.Post, ProviderSettings.AnthropicBase(_settings.BaseUrl) + "/v1/messages")
                {
                    Content = new StringContent(request.ToString(Formatting.None), Encoding.UTF8, "application/json"),
                };
                http.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                if (!string.IsNullOrEmpty(_settings.ApiKey)) http.Headers.TryAddWithoutValidation("x-api-key", _settings.ApiKey);
            }
            return http;
        }

        /// <summary>The next line, or OperationCanceledException as soon as the turn is stopped (without waiting for the server).</summary>
        private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var read = reader.ReadLineAsync();
            if (!read.IsCompleted)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (ct.Register(() => cancelled.TrySetResult(true)))
                    if (await Task.WhenAny(read, cancelled.Task).ConfigureAwait(false) != read)
                    {
                        _ = read.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw new OperationCanceledException(ct);
                    }
            }
            try { return await read.ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }

        private static string ErrorMessage(string text)
        {
            try
            {
                var json = JObject.Parse(text);
                var error = json["error"];
                if (error?.Type == JTokenType.String) return (string)error;
                var message = (string)error?["message"] ?? text;
                // OpenRouter: "Provider returned error" and, in metadata, which provider and what it said (the real reason).
                var rawToken = error?["metadata"]?["raw"];
                var raw = rawToken?.Type == JTokenType.String ? (string)rawToken : rawToken?.ToString(Formatting.None);
                var provider = (string)error?["metadata"]?["provider_name"];
                if (!string.IsNullOrWhiteSpace(raw))
                    message += $" ({(provider != null ? provider + ": " : "")}{(raw.Length > 500 ? raw.Substring(0, 500) : raw)})";
                return message;
            }
            catch (JsonException) { return string.IsNullOrWhiteSpace(text) ? null : text.Length > 600 ? text.Substring(0, 600) : text; }
        }

        public void Dispose() => _client.Dispose();

        /// <summary>Rebuilds the assistant message from the streamed events.</summary>
        private sealed class MessageBuilder
        {
            private readonly string _model;
            private readonly SortedDictionary<int, JObject> _blocks = new SortedDictionary<int, JObject>();
            private readonly Dictionary<int, StringBuilder> _json = new Dictionary<int, StringBuilder>();
            private string _stop = "end_turn";
            private JObject _usage = new JObject { ["input_tokens"] = 0, ["output_tokens"] = 0 };
            private string _id = "msg_" + Guid.NewGuid().ToString("N");

            public MessageBuilder(string model) => _model = model;

            /// <summary>Cut before the end: tool calls not finished are dropped.</summary>
            public void Stopped(string reason)
            {
                _stop = reason;
                foreach (var index in _json.Keys.ToList())
                {
                    _json.Remove(index);
                    _blocks.Remove(index);
                }
            }

            public void Add(JObject e)
            {
                switch ((string)e["type"])
                {
                    case "message_start":
                        _id = (string)e["message"]?["id"] ?? _id;
                        if (e["message"]?["usage"] is JObject start) Merge(start);
                        break;
                    case "content_block_start":
                    {
                        var index = (int)e["index"];
                        var block = (JObject)e["content_block"].DeepClone();
                        if ((string)block["type"] == "tool_use") _json[index] = new StringBuilder();
                        _blocks[index] = block;
                        break;
                    }
                    case "content_block_delta":
                    {
                        var index = (int)e["index"];
                        if (!_blocks.TryGetValue(index, out var block)) break;
                        var delta = e["delta"];
                        switch ((string)delta["type"])
                        {
                            case "text_delta": block["text"] = (string)block["text"] + (string)delta["text"]; break;
                            case "thinking_delta": block["thinking"] = (string)block["thinking"] + (string)delta["thinking"]; break;
                            case "input_json_delta": _json[index].Append((string)delta["partial_json"]); break;
                        }
                        break;
                    }
                    case "message_delta":
                        _stop = (string)e["delta"]?["stop_reason"] ?? _stop;
                        if (e["usage"] is JObject usage) Merge(usage);
                        break;
                }
            }

            private void Merge(JObject usage)
            {
                foreach (var property in usage.Properties())
                    if (property.Value.Type == JTokenType.Integer && (int)property.Value > 0) _usage[property.Name] = property.Value;
            }

            public JObject Build()
            {
                foreach (var pair in _json)
                {
                    var text = pair.Value.ToString();
                    JToken input;
                    try { input = string.IsNullOrWhiteSpace(text) ? new JObject() : JToken.Parse(text); }
                    catch (JsonException) { input = new JObject { ["_invalid_json"] = text }; }
                    _blocks[pair.Key]["input"] = input;
                }
                return new JObject
                {
                    ["id"] = _id,
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["model"] = _model,
                    ["content"] = new JArray(_blocks.Values),
                    ["stop_reason"] = _stop,
                    ["usage"] = _usage,
                };
            }
        }
    }

    public sealed class ModelException : Exception
    {
        public ModelException(int status, string message) : base($"The model server answered {status}: {message}") => Status = status;
        public int Status { get; }
    }
}
