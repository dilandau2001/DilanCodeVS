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


