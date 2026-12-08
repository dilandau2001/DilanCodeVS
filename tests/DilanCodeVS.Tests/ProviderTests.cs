using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class ProviderTests
    {
        [Fact]
        public void Claude_keeps_the_subscription_and_hides_api_keys()
        {
            var environment = new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "sk", ["PATH"] = "x" };
            ModelProvider.Apply(environment, false, new ProviderSettings());
            Assert.Equal(new[] { "PATH" }, environment.Keys);
        }

        [Fact]
        public void Anthropic_compatible_server_gets_its_own_url_token_and_model()
        {
            var environment = new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "sk-real" };
            ModelProvider.Apply(environment, false, new ProviderSettings
            {
                Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234/v1/", Model = "google/gemma-4-12b-qat",
            });
            Assert.Equal("http://localhost:1234", environment["ANTHROPIC_BASE_URL"]);
            Assert.Equal("no-key", environment["ANTHROPIC_API_KEY"]);
            Assert.False(environment.ContainsKey("ANTHROPIC_AUTH_TOKEN"));
            Assert.Equal("google/gemma-4-12b-qat", environment["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
            Assert.All(ModelProvider.OfflineVariables, name => Assert.Equal("1", environment[name]));
            Assert.Equal(ModelProvider.ConfigDirectory, environment["CLAUDE_CONFIG_DIR"]);
        }

        [Fact]
        public void Company_server_is_reached_directly_with_its_certificate_and_token_limit()
        {
            var environment = new Dictionary<string, string> { ["NO_PROXY"] = "intranet", ["HTTPS_PROXY"] = "http://proxy:8080" };
            ModelProvider.Apply(environment, false, new ProviderSettings
            {
                Kind = ProviderKind.AnthropicCompatible, BaseUrl = "https://llm.corp.local:8443", Model = "m",
                CaCertificateFile = @"C:\certs\ca.pem", MaxOutputTokens = 8192,
            });
            Assert.Equal("intranet,localhost,127.0.0.1,llm.corp.local", environment["NO_PROXY"]);
            Assert.Equal("localhost,127.0.0.1,llm.corp.local", environment["no_proxy"]);
            Assert.Equal(@"C:\certs\ca.pem", environment["NODE_EXTRA_CA_CERTS"]);
            Assert.Equal("8192", environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"]);

            var proxied = new Dictionary<string, string>();
            ModelProvider.Apply(proxied, false, new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "https://llm.corp.local", UseProxy = true });
            Assert.DoesNotContain("llm.corp.local", proxied.TryGetValue("NO_PROXY", out var noProxy) ? noProxy : "");
        }

        [Fact]
        public void Only_chains_ending_in_the_internal_authority_are_trusted()
        {
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            using (var leafKey = System.Security.Cryptography.RSA.Create(2048))
            using (var otherKey = System.Security.Cryptography.RSA.Create(2048))
            {
                var name = new System.Security.Cryptography.X509Certificates.X500DistinguishedName("CN=Test Corp CA");
                var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(name, rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
                using (var authority = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30)))
                {
                    var leafRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=llm.corp.local", leafKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                    using (var leaf = leafRequest.Create(authority, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(10), new byte[] { 1, 2, 3, 4 }))
                    using (var other = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Other CA", otherKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30)))
                    {
                        var file = System.IO.Path.GetTempFileName();
                        try
                        {
                            System.IO.File.WriteAllText(file, "-----BEGIN CERTIFICATE-----\n" + Convert.ToBase64String(authority.RawData, Base64FormattingOptions.InsertLineBreaks) + "\n-----END CERTIFICATE-----\n");
                            var loaded = ProviderHttp.LoadCertificate(file);
                            var untrusted = System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors;
                            Assert.True(ProviderHttp.Trusts(loaded, leaf, untrusted));
                            Assert.False(ProviderHttp.Trusts(other, leaf, untrusted), "other CA trusted");
                            Assert.False(ProviderHttp.Trusts(loaded, leaf, untrusted | System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch), "name mismatch trusted");
                        }
                        finally { System.IO.File.Delete(file); }
                    }
                }
            }
        }

        [Fact]
        public void Urls_are_normalized_per_api()
        {
            Assert.Equal("http://localhost:1234/v1", ProviderSettings.OpenAIBase("http://localhost:1234"));
            Assert.Equal("https://x.openai.azure.com/openai/v1", ProviderSettings.OpenAIBase("https://x.openai.azure.com/openai/v1/"));
            Assert.Equal("http://localhost:11434", ProviderSettings.AnthropicBase("http://localhost:11434/v1"));
            Assert.Equal("http://localhost:1234/v1/models",
                new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234" }.ModelsUrl);
        }

        [Fact]
        public void Request_with_tools_and_results_is_translated()
        {
            var request = JObject.Parse(@"{
              'model': 'm', 'max_tokens': 100, 'stream': true,
              'system': [{ 'type': 'text', 'text': 'Be brief.' }],
              'tools': [{ 'name': 'Read', 'description': 'Read a file', 'input_schema': { 'type': 'object' } }, { 'type': 'web_search_20250305', 'name': 'web_search' }],
              'messages': [
                { 'role': 'user', 'content': 'Open a.cs' },
                { 'role': 'assistant', 'content': [{ 'type': 'text', 'text': 'Reading.' }, { 'type': 'tool_use', 'id': 't1', 'name': 'Read', 'input': { 'path': 'a.cs' } }] },
                { 'role': 'user', 'content': [{ 'type': 'tool_result', 'tool_use_id': 't1', 'content': [{ 'type': 'text', 'text': 'class A {}' }] }, { 'type': 'text', 'text': 'Now explain' }] }
              ]}");

            var openai = OpenAITranslator.ToOpenAI(request);
            var messages = (JArray)openai["messages"];

            Assert.Equal(new[] { "system", "user", "assistant", "tool", "user" }, messages.Select(m => (string)m["role"]));
            Assert.Equal("Be brief.", (string)messages[0]["content"]);
            Assert.Equal("{\"path\":\"a.cs\"}", (string)messages[2]["tool_calls"][0]["function"]["arguments"]);
            Assert.Equal("t1", (string)messages[3]["tool_call_id"]);
            Assert.Equal("class A {}", (string)messages[3]["content"]);
            Assert.Single((JArray)openai["tools"]);
            Assert.Equal(100, (int)openai["max_tokens"]);
            Assert.True((bool)openai["stream_options"]["include_usage"]);
        }

        [Fact]
        public void Stream_chunks_become_anthropic_events()
        {
            var translator = new OpenAIStreamTranslator("m");
            var events = new List<(string name, JObject data)>();
            foreach (var chunk in new[]
            {
                "{'choices':[{'delta':{'content':'Hi'}}]}",
                "{'choices':[{'delta':{'tool_calls':[{'index':0,'id':'c1','function':{'name':'Read','arguments':'{\"pa'}}]}}]}",
                "{'choices':[{'delta':{'tool_calls':[{'index':0,'function':{'arguments':'th\":1}'}}]}}]}",
                "{'choices':[{'delta':{},'finish_reason':'tool_calls'}]}",
                "{'choices':[],'usage':{'prompt_tokens':10,'completion_tokens':7}}",
            }) events.AddRange(translator.Feed(JObject.Parse(chunk)));
            events.AddRange(translator.Finish());

            Assert.Equal(new[]
            {
                "message_start", "content_block_start", "content_block_delta", "content_block_stop",
                "content_block_start", "content_block_delta", "content_block_delta", "content_block_stop", "message_delta", "message_stop",
            }, events.Select(e => e.name));
            Assert.Equal("tool_use", (string)events[4].data["content_block"]["type"]);
            Assert.Equal(1, (int)events[4].data["index"]);
            Assert.Equal("tool_use", (string)events[8].data["delta"]["stop_reason"]);
            Assert.Equal(7, (int)events[8].data["usage"]["output_tokens"]);
            // The request's size, which the context meter and the summary need.
            Assert.Equal(10, (int)events[8].data["usage"]["input_tokens"]);
        }

        [Fact]
        public async Task Bridge_requires_its_token_and_streams_the_translation()
        {
            var upstream = new FakeOpenAI();
            var settings = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://fake", Model = "gpt-test", ApiKey = "sk-user" };
            using (var bridge = new OpenAIBridge(() => settings, upstream))
            using (var client = new HttpClient())
            {
                bridge.Start();
                var body = "{\"model\":\"claude\",\"max_tokens\":50,\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}";

                var denied = await client.PostAsync(bridge.Url + "/v1/messages", new StringContent(body, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

                var request = new HttpRequestMessage(HttpMethod.Post, bridge.Url + "/v1/messages") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bridge.Token);
                var response = await client.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains("event: message_start", text);
                Assert.Contains("\"text\":\"Hello there\"", text);
                Assert.Contains("event: message_stop", text);
                Assert.Equal("http://fake/v1/chat/completions", upstream.Url);
                Assert.Equal("Bearer sk-user", upstream.Authorization);
                Assert.Equal("gpt-test", (string)upstream.Body["model"]);
            }
        }

        [Fact]
        public async Task OpenRouter_models_are_listed_with_ids_that_chat_completions_accepts()
        {
            // OpenRouter answers in Anthropic's format when it sees anthropic-version: "anthropic/qwen/qwen4-35b-a3b[1m]".
            var server = new FakeModels();
            var openAI = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://openrouter.ai/api/v1", ApiKey = "sk-or-test" };
            Assert.Equal(new[] { "google/gemma-4-31b-it:free", "qwen/qwen4-35b-a3b" }, await ProviderModels.ListAsync(openAI, CancellationToken.None, server));
            Assert.False(server.AnthropicVersion);

            var anthropic = new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", ApiKey = "x" };
            await ProviderModels.ListAsync(anthropic, CancellationToken.None, server);
            Assert.True(server.AnthropicVersion);

            // Ids saved by earlier versions are recognised (and real Anthropic models on OpenRouter are not touched).
            var listed = new[] { "qwen/qwen4-35b-a3b", "~recursive/flint-latest:free", "anthropic/claude-sonnet-5" };
            Assert.True(ProviderModels.IsAnthropicFormatOf("anthropic/qwen/qwen4-35b-a3b[1m]", listed));
            Assert.True(ProviderModels.IsAnthropicFormatOf("anthropic/~recursive/flint-latest:free", listed));
            Assert.False(ProviderModels.IsAnthropicFormatOf("anthropic/claude-sonnet-5", listed));
            Assert.False(ProviderModels.IsAnthropicFormatOf("my-own-model", listed));
            Assert.Equal("qwen/qwen4-35b-a3b", ProviderModels.WithoutAnthropicFormat("anthropic/qwen/qwen4-35b-a3b[1m]"));
        }

        [Fact]
        public async Task A_busy_server_is_asked_again_and_other_errors_are_not()
        {
            var settings = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://openrouter.ai/api/v1", Model = "google/gemma-4-31b-it:free" };
            var request = new JObject { ["max_tokens"] = 100, ["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "hi" }) };

            var busy = new Busy(429, 2);
            var notices = new List<string>();
            using (var client = new DilanCodeVS.Core.Agent.ModelClient(settings, busy) { RetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero }, Retrying = notices.Add })
            {
                var message = await client.StreamAsync(request, _ => { }, CancellationToken.None);
                Assert.Equal("Hello there", (string)message["content"][0]["text"]);
            }
            Assert.Equal(3, busy.Calls);
            Assert.Equal(2, notices.Count);
            Assert.Contains("429", notices[0]);

            var refused = new Busy(400, 5);
            using (var client = new DilanCodeVS.Core.Agent.ModelClient(settings, refused) { RetryDelays = new[] { TimeSpan.Zero } })
            {
                var error = await Assert.ThrowsAsync<DilanCodeVS.Core.Agent.ModelException>(() => client.StreamAsync(request, _ => { }, CancellationToken.None));
                Assert.Contains("Google AI Studio: gemma is temporarily rate-limited upstream", error.Message);   // OpenRouter's real reason
            }
            Assert.Equal(1, refused.Calls);

            var always = new Busy(503, 10);
            using (var client = new DilanCodeVS.Core.Agent.ModelClient(settings, always) { RetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero } })
                await Assert.ThrowsAsync<DilanCodeVS.Core.Agent.ModelException>(() => client.StreamAsync(request, _ => { }, CancellationToken.None));
            Assert.Equal(3, always.Calls);
        }

        [Fact]
        public async Task Stop_ends_the_call_at_once_even_while_the_server_is_still_writing()
        {
            // A model that sends one word and then keeps the connection open, and whose stream, like .NET Framework's,
            // only closes when the server finishes: Stop must not wait for it.
            var server = new Hanging();
            var settings = new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://localhost:1234", Model = "m" };
            var request = new JObject { ["max_tokens"] = 100, ["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "hi" }) };
            using (var client = new DilanCodeVS.Core.Agent.ModelClient(settings, server))
            using (var stop = new CancellationTokenSource())
            {
                var words = new List<string>();
                var call = client.StreamAsync(request, e => { if ((string)e["delta"]?["text"] is string w) words.Add(w); }, stop.Token);
                await server.FirstWordSent.Task;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                stop.Cancel();
                Assert.True(timer.ElapsedMilliseconds < 500, "Cancel waited " + timer.ElapsedMilliseconds + " ms");
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call).WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(timer.ElapsedMilliseconds < 2000, "Stop took " + timer.ElapsedMilliseconds + " ms");
            }
            server.Finish.TrySetResult(true);
        }

        private sealed class Hanging : HttpMessageHandler
        {
            public readonly TaskCompletionSource<bool> FirstWordSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> Finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(this)) });

            private sealed class SlowStream : System.IO.Stream
            {
                private readonly Hanging _owner;
                private bool _sent;
                public SlowStream(Hanging owner) { _owner = owner; }

                public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                {
                    if (!_sent)
                    {
                        _sent = true;
                        var data = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n");
                        Array.Copy(data, 0, buffer, offset, data.Length);
                        _owner.FirstWordSent.TrySetResult(true);
                        return data.Length;
                    }
                    await _owner.Finish.Task;   // the server is still generating (ignores the token, like a ConnectStream)
                    return 0;
                }

                public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
                protected override void Dispose(bool disposing) { if (disposing) _owner.Finish.Task.Wait(); base.Dispose(disposing); }   // closing drains
                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }

        [Fact]
        public async Task Suggestions_ask_a_local_model_not_to_think_first()
        {
            // Gemma 4 thought 80 s before a three-line suggestion, and the suggestion was cancelled without a word.
            async Task<JObject> Sent(string url, bool oneShot)
            {
                var server = new FakeOpenAI();
                using (var client = new DilanCodeVS.Core.Agent.ModelClient(new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = url, Model = "google/gemma-4-26b-a4b-qat", ApiKey = "k" }, server))
                {
                    var messages = new JArray(new JObject { ["role"] = "user", ["content"] = "File: a.cs\nint Add(int a, int b) { <CURSOR/> }" });
                    if (oneShot) await client.CompleteAsync("You are a code completion engine.", messages, 100, CancellationToken.None);
                    else await client.StreamAsync(new JObject { ["max_tokens"] = 100, ["messages"] = messages }, _ => { }, CancellationToken.None);
                }
                return server.Body;
            }

            var local = await Sent("http://localhost:1234", true);
            Assert.Equal("none", (string)local["reasoning_effort"]);
            Assert.Null(local["dilan_no_thinking"]);
            Assert.Null((await Sent("https://llm.mycompany.com/v1", true))["reasoning_effort"]);   // remote: may not know the value
            Assert.Null((await Sent("http://localhost:1234", false))["reasoning_effort"]);         // the agent's turns may think
        }

        [Theory]
        [InlineData("low", "low")]
        [InlineData("medium", "medium")]
        [InlineData("high", "high")]
        [InlineData("xhigh", "high")]
        [InlineData("max", "high")]
        [InlineData("", null)]
        [InlineData(null, null)]
        public async Task The_effort_of_the_panel_is_sent_as_reasoning_effort(string effort, string expected)
        {
            var server = new FakeOpenAI();
            using (var client = new DilanCodeVS.Core.Agent.ModelClient(new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://llm.mycompany.com/v1", Model = "gpt-oss-120b", ApiKey = "k" }, server) { Effort = effort })
            {
                await client.StreamAsync(new JObject { ["max_tokens"] = 100, ["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "hi" }) }, _ => { }, CancellationToken.None);
                Assert.Equal(expected, (string)server.Body["reasoning_effort"]);
            }
        }

        [Fact]
        public async Task A_model_that_does_not_reason_gets_the_request_again_without_the_effort()
        {
            var server = new RejectsEffort();
            using (var client = new DilanCodeVS.Core.Agent.ModelClient(new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://api.example.com/v1", Model = "gpt-4o", ApiKey = "k" }, server) { Effort = "high" })
            {
                var request = new JObject { ["max_tokens"] = 100, ["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "hi" }) };
                await client.StreamAsync(request, _ => { }, CancellationToken.None);
                await client.StreamAsync(request, _ => { }, CancellationToken.None);
            }
            Assert.Equal(new[] { true, false, false }, server.WithEffort.ToArray());
        }

        private sealed class RejectsEffort : HttpMessageHandler
        {
            public readonly List<bool> WithEffort = new List<bool>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                WithEffort.Add(body["reasoning_effort"] != null);
                if (body["reasoning_effort"] != null)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"Unrecognized request argument supplied: reasoning_effort\"}}") };
                var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\n" +
                          "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
        }

        /// <summary>Answers <c>status</c> the first <c>times</c> requests, then a normal streamed answer.</summary>
        private sealed class Busy : HttpMessageHandler
        {
            private readonly int _status, _times;
            public int Calls;
            public Busy(int status, int times) { _status = status; _times = times; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (++Calls <= _times)
                    return Task.FromResult(new HttpResponseMessage((HttpStatusCode)_status) { Content = new StringContent("{\"error\":{\"message\":\"Provider returned error\",\"code\":" + _status + ",\"metadata\":{\"raw\":\"gemma is temporarily rate-limited upstream\",\"provider_name\":\"Google AI Studio\"}}}") });
                var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hello there\"}}]}\n\n" +
                          "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") });
            }
        }

        private sealed class FakeModels : HttpMessageHandler
        {
            public bool AnthropicVersion;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                AnthropicVersion = request.Headers.Contains("anthropic-version");
                var json = AnthropicVersion
                    ? "{\"data\":[{\"id\":\"anthropic/qwen/qwen4-35b-a3b[1m]\"}],\"has_more\":true}"
                    : "{\"data\":[{\"id\":\"qwen/qwen4-35b-a3b\"},{\"id\":\"google/gemma-4-31b-it:free\"}]}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
        }

        private sealed class FakeOpenAI : HttpMessageHandler
        {
            public string Url, Authorization;
            public JObject Body;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Url = request.RequestUri.ToString();
                Authorization = request.Headers.GetValues("Authorization").First();
                Body = JObject.Parse(await request.Content.ReadAsStringAsync());
                var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hello there\"}}]}\n\n" +
                          "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
        }
    }
}


