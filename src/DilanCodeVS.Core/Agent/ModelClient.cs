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
        /// Sends one request with streaming. Every Anthropic event goes to <paramref name="onEvent"/>; the result
        /// is the complete assistant message (content, stop_reason, usage).
        /// </summary>
        public async Task<JObject> StreamAsync(JObject request, Action<JObject> onEvent, CancellationToken ct)
        {
            request = (JObject)request.DeepClone();
            request["stream"] = true;
            if (string.IsNullOrEmpty((string)request["model"])) request["model"] = _settings.Model;
            if (_settings.MaxOutputTokens > 0 && ((int?)request["max_tokens"] ?? int.MaxValue) > _settings.MaxOutputTokens)
                request["max_tokens"] = _settings.MaxOutputTokens;
            var model = (string)request["model"];
            var builder = new MessageBuilder(model);

            using (var http = Build(request))
            using (var response = await _client.SendAsync(http, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    throw new ModelException((int)response.StatusCode, ErrorMessage(text) ?? response.ReasonPhrase);
                }
                var openai = _settings.Kind == ProviderKind.OpenAICompatible ? new OpenAIStreamTranslator(model) : null;
                using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (ct.Register(() => body.Dispose()))
                using (var reader = new StreamReader(body, Encoding.UTF8))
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
                    }
                }
                if (openai != null) foreach (var item in openai.Finish()) Handle(item.data, builder, onEvent);
            }
            return builder.Build();
        }

        private static void Handle(JObject item, MessageBuilder builder, Action<JObject> onEvent)
        {
            builder.Add(item);
            onEvent?.Invoke(item);
        }

        /// <summary>One request without streaming events, for summaries, suggestions and side questions.</summary>
        public async Task<string> CompleteAsync(string system, JArray messages, int maxTokens, CancellationToken ct, Action<string> partial = null)
        {
            var request = new JObject { ["system"] = system ?? "", ["messages"] = messages, ["max_tokens"] = maxTokens };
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

        private HttpRequestMessage Build(JObject request)
        {
            HttpRequestMessage http;
            if (_settings.Kind == ProviderKind.OpenAICompatible)
            {
                var baseUrl = ProviderSettings.OpenAIBase(_settings.BaseUrl);
                var body = OpenAITranslator.ToOpenAI(request, baseUrl.IndexOf("openai.com", StringComparison.OrdinalIgnoreCase) >= 0);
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

        private static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken ct)
        {
            try { return await reader.ReadLineAsync().ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }

        private static string ErrorMessage(string text)
        {
            try
            {
                var json = JObject.Parse(text);
                var error = json["error"];
                return error?.Type == JTokenType.String ? (string)error : (string)error?["message"] ?? text;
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
