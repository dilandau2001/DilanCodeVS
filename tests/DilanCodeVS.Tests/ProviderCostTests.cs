using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>Paid models are offered and used only when the user turns them on (ProviderCost.AllowPaid is off in the tests).</summary>
    public class ProviderCostTests
    {
        [Theory]
        [InlineData(ProviderKind.Claude, "", "opus", false)]                                                     // the subscription
        [InlineData(ProviderKind.OpenAICompatible, "http://localhost:1234", "qwen/qwen3.8-27b", false)]            // LM Studio
        [InlineData(ProviderKind.AnthropicCompatible, "http://127.0.0.1:11434", "gemma", false)]                   // Ollama
        [InlineData(ProviderKind.OpenAICompatible, "https://llm.mycompany.com/v1", "gemma-4-31b", false)]         // company server
        [InlineData(ProviderKind.OpenAICompatible, "https://openrouter.ai/api/v1", "google/gemma-4-31b-it:free", false)]
        [InlineData(ProviderKind.OpenAICompatible, "https://openrouter.ai/api/v1", "google/gemma-4-31b-it", true)]
        [InlineData(ProviderKind.OpenAICompatible, "https://openrouter.ai/api/v1", "qwen/qwen4-35b-a3b", true)]
        [InlineData(ProviderKind.OpenAICompatible, "https://generativelanguage.googleapis.com/v1beta/openai", "gemma-4-31b-it", false)]
        [InlineData(ProviderKind.OpenAICompatible, "https://generativelanguage.googleapis.com/v1beta/openai", "models/gemma-4-26b-a4b-it", false)]
        [InlineData(ProviderKind.OpenAICompatible, "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3-pro", true)]
        [InlineData(ProviderKind.AnthropicCompatible, "https://api.anthropic.com", "claude-sonnet-5", true)]
        [InlineData(ProviderKind.OpenAICompatible, "https://api.openai.com/v1", "gpt-5", true)]
        [InlineData(ProviderKind.OpenAICompatible, "https://myresource.openai.azure.com/openai", "gpt-5", true)]
        public void Each_model_is_free_or_paid(ProviderKind kind, string url, string model, bool paid)
        {
            Assert.Equal(paid, ProviderCost.IsPaid(kind, url, model));
            Assert.Equal(paid, ProviderCost.Blocked(kind, url, model, false));
            Assert.False(ProviderCost.Blocked(kind, url, model, true));
        }

        [Fact]
        public void Whoever_already_used_a_paid_model_keeps_it_and_new_configurations_start_free()
        {
            var paid = "{\"ActiveId\":\"o\",\"Providers\":[{\"Id\":\"o\",\"Name\":\"OpenAI\",\"Kind\":2,\"BaseUrl\":\"https://api.openai.com/v1\",\"Model\":\"gpt-5\"}]}";
            Assert.True(ProviderConfiguration.Load(paid).AllowPaid);

            var free = "{\"ActiveId\":\"l\",\"Providers\":[{\"Id\":\"l\",\"Name\":\"LM\",\"Kind\":2,\"BaseUrl\":\"http://localhost:1234\",\"Model\":\"q\"}," +
                       "{\"Id\":\"o\",\"Name\":\"OpenAI\",\"Kind\":2,\"BaseUrl\":\"https://api.openai.com/v1\",\"Model\":\"gpt-5\"}]}";
            Assert.False(ProviderConfiguration.Load(free).AllowPaid);
            Assert.False(ProviderConfiguration.Load("").AllowPaid);

            // Once saved, the choice of the user is kept as it is.
            var saved = ProviderConfiguration.Load(paid);
            saved.AllowPaid = false;
            Assert.False(ProviderConfiguration.Load(saved.Save()).AllowPaid);
        }

        [Fact]
        public async Task No_request_leaves_for_a_paid_model()
        {
            var server = new Counting();
            var request = new JObject { ["max_tokens"] = 10, ["messages"] = new JArray(new JObject { ["role"] = "user", ["content"] = "hi" }) };
            using (var client = new ModelClient(new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://api.openai.com/v1", Model = "gpt-5" }, server))
            {
                var error = await Assert.ThrowsAsync<PaidModelException>(() => client.StreamAsync(request, _ => { }, CancellationToken.None));
                Assert.Contains("Allow paid models", error.Message);
            }
            Assert.Equal(0, server.Calls);

            // Claude Code with the Anthropic API: it gets an address where nothing listens, never the paid server.
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ModelProvider.Apply(environment, false, new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "https://api.anthropic.com", ApiKey = "sk-ant-real", Model = "claude-sonnet-5" });
            Assert.Equal("http://127.0.0.1:9", environment["ANTHROPIC_BASE_URL"]);
            Assert.DoesNotContain("sk-ant-real", environment.Values);
        }

        private sealed class Counting : System.Net.Http.HttpMessageHandler
        {
            public int Calls;
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK));
            }
        }
    }
}
