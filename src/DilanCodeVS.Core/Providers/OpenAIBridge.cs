using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Providers
{
    /// <summary>
    /// Local server that receives Anthropic API requests (from the CLI) and forwards them to a server with the
    /// OpenAI API. It only listens on 127.0.0.1 and requires its own token, so other programs on the computer
    /// cannot use the user's key.
    /// </summary>
    public sealed class OpenAIBridge : IDisposable
    {
        private readonly Func<ProviderSettings> _settings;
        private readonly HttpMessageHandler _handler;
        private HttpClient _client;
        private string _clientKey;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private TcpListener _listener;

        public OpenAIBridge(Func<ProviderSettings> settings, HttpMessageHandler handler = null)
        {
            _settings = settings;
            _handler = handler;
            var bytes = new byte[24];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            Token = "bridge-" + BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        public string Token { get; }
        public int Port { get; private set; }
        public string Url => "http://127.0.0.1:" + Port;
        public Action<string> Log { get; set; }

        public void Start()
        {
            if (_listener != null) return;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Log?.Invoke("bridge accept: " + ex.Message);
                    continue;
                }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                try
                {
                    var request = await ReadRequestAsync(stream).ConfigureAwait(false);
                    if (request == null) return;
                    await HandleAsync(request, stream).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log?.Invoke("bridge: " + ex.Message);
                    try { await WriteJsonAsync(stream, 500, Error("api_error", ex.Message)).ConfigureAwait(false); }
                    catch (IOException) { }
                }
            }
        }

        private sealed class Request
        {
            public string Method;
            public string Path;
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body;
        }

        private static async Task<Request> ReadRequestAsync(Stream stream)
        {
            var head = new MemoryStream();
            var one = new byte[1];
            // Headers up to the empty line.
            while (true)
            {
                if (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 0) return null;
                head.WriteByte(one[0]);
                var length = head.Length;
                if (length >= 4)
                {
                    var buffer = head.GetBuffer();
                    if (buffer[length - 4] == '\r' && buffer[length - 3] == '\n' && buffer[length - 2] == '\r' && buffer[length - 1] == '\n') break;
                }
                if (length > 65536) throw new InvalidDataException("Headers too long.");
            }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            var request = new Request { Method = first[0], Path = first.Length > 1 ? first[1] : "/" };
            foreach (var line in lines)
            {
                var colon = line.IndexOf(':');
                if (colon > 0) request.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }

            var body = new MemoryStream();
            if (request.Headers.TryGetValue("Content-Length", out var lengthText) && long.TryParse(lengthText, out var contentLength))
            {
                var buffer = new byte[8192];
                while (body.Length < contentLength)
                {
                    var read = await stream.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, contentLength - body.Length)).ConfigureAwait(false);
                    if (read == 0) break;
                    body.Write(buffer, 0, read);
                }
            }
            else if (request.Headers.TryGetValue("Transfer-Encoding", out var encoding) && encoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                while (true)
                {
                    var size = Convert.ToInt32((await ReadLineAsync(stream).ConfigureAwait(false)).Split(';')[0].Trim(), 16);
                    if (size == 0)
                    {
                        await ReadLineAsync(stream).ConfigureAwait(false);
                        break;
                    }
                    var chunk = new byte[size];
                    var offset = 0;
                    while (offset < size)
                    {
                        var read = await stream.ReadAsync(chunk, offset, size - offset).ConfigureAwait(false);
                        if (read == 0) throw new EndOfStreamException();
                        offset += read;
                    }
                    body.Write(chunk, 0, size);
                    await ReadLineAsync(stream).ConfigureAwait(false);
                }
            }
            request.Body = Encoding.UTF8.GetString(body.ToArray());
            return request;
        }

        private static async Task<string> ReadLineAsync(Stream stream)
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) > 0)
            {
                if (one[0] == '\n') break;
                if (one[0] != '\r') line.Append((char)one[0]);
            }
            return line.ToString();
        }

        private bool Authorized(Request request)
        {
            var bearer = request.Headers.TryGetValue("Authorization", out var authorization) ? authorization : "";
            var key = request.Headers.TryGetValue("x-api-key", out var apiKey) ? apiKey : "";
            return bearer == "Bearer " + Token || key == Token;
        }

        private async Task HandleAsync(Request request, Stream stream)
        {
            if (!Authorized(request))
            {
                await WriteJsonAsync(stream, 401, Error("authentication_error", "Invalid bridge token.")).ConfigureAwait(false);
                return;
            }
            var path = request.Path.Split('?')[0];
            if (request.Method == "POST" && path == "/v1/messages/count_tokens")
            {
                var body = JObject.Parse(request.Body);
                await WriteJsonAsync(stream, 200, new JObject { ["input_tokens"] = OpenAITranslator.EstimateTokens(body) }).ConfigureAwait(false);
                return;
            }
            if (request.Method != "POST" || path != "/v1/messages")
            {
                await WriteJsonAsync(stream, 404, Error("not_found_error", "Not supported by the OpenAI bridge: " + request.Method + " " + path)).ConfigureAwait(false);
                return;
            }

            var settings = _settings();
            var anthropic = JObject.Parse(request.Body);
            var model = string.IsNullOrEmpty(settings.Model) ? (string)anthropic["model"] : settings.Model;
            anthropic["model"] = model;
            if (ProviderCost.Blocked(settings.Kind, settings.BaseUrl, model))
            {
                await WriteJsonAsync(stream, 403, Error("permission_error", ProviderCost.BlockedMessage(model))).ConfigureAwait(false);
                return;
            }
            var baseUrl = ProviderSettings.OpenAIBase(settings.BaseUrl);
            if (settings.MaxOutputTokens > 0 && ((int?)anthropic["max_tokens"] ?? int.MaxValue) > settings.MaxOutputTokens)
                anthropic["max_tokens"] = settings.MaxOutputTokens;
            var openai = OpenAITranslator.ToOpenAI(anthropic, baseUrl.IndexOf("openai.com", StringComparison.OrdinalIgnoreCase) >= 0);
            var streaming = (bool?)anthropic["stream"] == true;

            var upstream = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions")
            {
                Content = new StringContent(openai.ToString(Formatting.None), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(settings.ApiKey))
            {
                upstream.Headers.TryAddWithoutValidation("Authorization", "Bearer " + settings.ApiKey);
                upstream.Headers.TryAddWithoutValidation("api-key", settings.ApiKey); // Azure OpenAI
            }

            using (var response = await Client(settings).SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, _stop.Token).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    await WriteJsonAsync(stream, status, Error(status == 401 ? "authentication_error" : status == 429 ? "rate_limit_error" : "api_error",
                        $"{baseUrl}: {status} {Shorten(text)}")).ConfigureAwait(false);
                    return;
                }
                if (!streaming)
                {
                    var json = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    await WriteJsonAsync(stream, 200, OpenAITranslator.FromOpenAI(json, model)).ConfigureAwait(false);
                    return;
                }

                await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                var translator = new OpenAIStreamTranslator(model);
                using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var reader = new StreamReader(body, Encoding.UTF8))
                {
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        var data = line.Substring(5).Trim();
                        if (data == "[DONE]") break;
                        JObject chunk;
                        try { chunk = JObject.Parse(data); }
                        catch (JsonException) { continue; }
                        if (chunk["error"] != null)
                        {
                            await WriteEventAsync(stream, "error", Error("api_error", Shorten(chunk["error"].ToString()))).ConfigureAwait(false);
                            return;
                        }
                        foreach (var (name, payload) in translator.Feed(chunk)) await WriteEventAsync(stream, name, payload).ConfigureAwait(false);
                    }
                }
                foreach (var (name, payload) in translator.Finish()) await WriteEventAsync(stream, name, payload).ConfigureAwait(false);
            }
        }

        private static string Shorten(string text) => text != null && text.Length > 1500 ? text.Substring(0, 1500) + "…" : text;

        private static JObject Error(string type, string message) =>
            new JObject { ["type"] = "error", ["error"] = new JObject { ["type"] = type, ["message"] = message } };

        private static Task WriteEventAsync(Stream stream, string name, JObject data) =>
            WriteAsync(stream, "event: " + name + "\ndata: " + data.ToString(Formatting.None) + "\n\n");

        private static async Task WriteJsonAsync(Stream stream, int status, JObject body)
        {
            var bytes = Encoding.UTF8.GetBytes(body.ToString(Formatting.None));
            await WriteAsync(stream, $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
        }

        private static async Task WriteAsync(Stream stream, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener?.Stop(); }
            catch (SocketException) { }
            _client?.Dispose();
        }

        /// <summary>The client depends on the configured proxy and certificate; it is rebuilt if they change.</summary>
        private HttpClient Client(ProviderSettings settings)
        {
            var proxy = settings.EffectiveProxy;
            var key = settings.UseProxy + "|" + settings.CaCertificateFile + "|" + Newtonsoft.Json.JsonConvert.SerializeObject(proxy) + "|" + (proxy.Password ?? "").GetHashCode();
            lock (_stop)
            {
                if (_client != null && _clientKey == key) return _client;
                var client = _handler != null ? new HttpClient(_handler, false) : new HttpClient(ProviderHttp.CreateHandler(settings), true);
                client.Timeout = Timeout.InfiniteTimeSpan;
                _client = client;
                _clientKey = key;
                return client;
            }
        }
    }

    /// <summary>Asks a provider for its available models (generates no text).</summary>
    public static class ProviderModels
    {
        /// <summary>"anthropic/qwen/qwen4-35b-a3b[1m]" → "qwen/qwen4-35b-a3b": how OpenRouter names its models in Anthropic's format.</summary>
        public static string WithoutAnthropicFormat(string id)
        {
            if (id.StartsWith("anthropic/", StringComparison.Ordinal) && id.IndexOf('/', "anthropic/".Length) > 0) id = id.Substring("anthropic/".Length);
            return id.EndsWith("[1m]", StringComparison.Ordinal) ? id.Substring(0, id.Length - 4) : id;
        }

        /// <summary>The id is one of the server's models written in Anthropic's format (and is not itself on the server).</summary>
        public static bool IsAnthropicFormatOf(string id, ICollection<string> serverModels) =>
            !serverModels.Contains(id) && WithoutAnthropicFormat(id) is var plain && plain != id && serverModels.Contains(plain);

        public static async Task<List<string>> ListAsync(ProviderSettings settings, CancellationToken ct, HttpMessageHandler handler = null)
        {
            using (var client = handler == null ? new HttpClient(ProviderHttp.CreateHandler(settings), true) : new HttpClient(handler, false))
            using (var request = new HttpRequestMessage(HttpMethod.Get, settings.ModelsUrl))
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                if (!string.IsNullOrEmpty(settings.ApiKey))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + settings.ApiKey);
                    request.Headers.TryAddWithoutValidation("x-api-key", settings.ApiKey);
                    request.Headers.TryAddWithoutValidation("api-key", settings.ApiKey);
                }
                // Only for the Anthropic API: with this header OpenRouter answers in Anthropic's format, 20 models
                // whose ids ("anthropic/qwen/qwen4-35b-a3b[1m]") do not work with /chat/completions.
                if (settings.Kind == ProviderKind.AnthropicCompatible)
                    request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                using (var response = await client.SendAsync(request, ct).ConfigureAwait(false))
                {
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException($"{settings.ModelsUrl}: {(int)response.StatusCode} {(text.Length > 300 ? text.Substring(0, 300) : text)}");
                    var list = new List<string>();
                    foreach (var item in JObject.Parse(text)["data"] as JArray ?? new JArray())
                        if ((string)item["id"] is string id) list.Add(id);
                    list.Sort(StringComparer.OrdinalIgnoreCase);
                    return list;
                }
            }
        }
    }
}

