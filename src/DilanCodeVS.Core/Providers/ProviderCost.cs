using System;
using System.Linq;

namespace DilanCodeVS.Core.Providers
{
    /// <summary>
    /// Whether a model is billed per use to the user's key. Until the user turns on paid models on purpose
    /// (Providers and models > Allow paid models), Dilan offers and uses only what is free:
    /// the Claude account (a subscription, never billed per use: an ANTHROPIC_API_KEY is hidden), models on this
    /// machine (LM Studio, Ollama), servers that are not a public paid API (a company server), ":free" models of
    /// OpenRouter and the Gemma models of the Gemini API.
    /// </summary>
    public static class ProviderCost
    {
        /// <summary>The user turned on paid models. Off by default.</summary>
        public static bool AllowPaid { get; set; }

        /// <summary>Public APIs that bill each request to the key.</summary>
        private static readonly string[] PaidHosts =
        {
            "api.anthropic.com", "api.openai.com", "generativelanguage.googleapis.com", "aiplatform.googleapis.com",
            "api.mistral.ai", "api.deepseek.com", "api.groq.com", "openrouter.ai", "api.together.xyz", "api.together.ai",
            "api.fireworks.ai", "api.x.ai", "api.cohere.com", "api.cohere.ai", "api.perplexity.ai", "api.cerebras.ai",
            "api.deepinfra.com", "api.novita.ai", "api.moonshot.ai", "dashscope.aliyuncs.com", "dashscope-intl.aliyuncs.com",
            "openai.azure.com", "cognitiveservices.azure.com", "services.ai.azure.com", "bedrock-runtime.amazonaws.com",
        };

        public static bool IsPaid(ProviderSettings provider) =>
            provider != null && IsPaid(provider.Kind, provider.BaseUrl, provider.Model);

        public static bool IsPaid(ProviderKind kind, string baseUrl, string model)
        {
            if (kind == ProviderKind.Claude) return false;
            if (!Uri.TryCreate((baseUrl ?? "").Trim(), UriKind.Absolute, out var uri)) return false;
            var host = uri.Host.ToLowerInvariant();
            if (uri.IsLoopback || host == "localhost") return false;
            if (!PaidHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal))) return false;
            model = (model ?? "").Trim();
            if (host == "openrouter.ai") return !model.EndsWith(":free", StringComparison.Ordinal);
            if (host == "generativelanguage.googleapis.com")
            {
                var name = model.StartsWith("models/", StringComparison.Ordinal) ? model.Substring(7) : model;
                return !name.StartsWith("gemma-", StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        /// <summary>Paid and not allowed: it must not be offered nor used.</summary>
        public static bool Blocked(ProviderKind kind, string baseUrl, string model) => Blocked(kind, baseUrl, model, AllowPaid);

        public static bool Blocked(ProviderKind kind, string baseUrl, string model, bool allowPaid) => !allowPaid && IsPaid(kind, baseUrl, model);

        public static bool Blocked(ProviderSettings provider) => provider != null && Blocked(provider.Kind, provider.BaseUrl, provider.Model);

        public static string BlockedMessage(string model) =>
            $"{(string.IsNullOrEmpty(model) ? "This model" : model)} is billed per use to your key, and paid models are off. " +
            "Choose a free model (this machine, a :free model of OpenRouter, Gemma in the Gemini API, your company server) " +
            "or turn on Extensions > Dilan > Settings > Providers and models > Allow paid models.";

        /// <summary>Throws when the model is paid and paid models are off (last check before a request leaves).</summary>
        public static void Check(ProviderKind kind, string baseUrl, string model)
        {
            if (Blocked(kind, baseUrl, model)) throw new PaidModelException(BlockedMessage(model));
        }
    }

    public sealed class PaidModelException : InvalidOperationException
    {
        public PaidModelException(string message) : base(message) { }
    }
}
