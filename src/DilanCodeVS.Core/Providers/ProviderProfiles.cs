using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace DilanCodeVS.Core.Providers
{
    /// <summary>
    /// A configured provider: where the models are, how to reach them and which of its models are offered.
    /// The Claude provider (your Claude account) always exists and cannot be removed.
    /// </summary>
    public sealed class ProviderProfile
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public ProviderKind Kind { get; set; }
        public string BaseUrl { get; set; } = "";

        /// <summary>The API key, encrypted by the Visual Studio side (DPAPI). Never the plain key.</summary>
        public string ProtectedKey { get; set; } = "";

        /// <summary>Models offered in the chat for this provider.</summary>
        public List<string> Models { get; set; } = new List<string>();

        /// <summary>Model in use. Empty for Claude: the model configured in Claude Code.</summary>
        public string Model { get; set; } = "";

        public bool UseProxy { get; set; }
        public string CaCertificateFile { get; set; } = "";
        public int MaxOutputTokens { get; set; }
        public int ContextWindow { get; set; }

        [JsonIgnore]
        public bool IsClaude => Kind == ProviderKind.Claude;

        /// <summary>What the CLI needs to use this provider with the chosen model.</summary>
        public ProviderSettings ToSettings(string apiKey, string model = null) => new ProviderSettings
        {
            Kind = Kind,
            Name = Name ?? "",
            BaseUrl = BaseUrl ?? "",
            Model = model ?? Model ?? "",
            ApiKey = apiKey ?? "",
            UseProxy = UseProxy,
            CaCertificateFile = CaCertificateFile ?? "",
            MaxOutputTokens = MaxOutputTokens,
            ContextWindow = ContextWindow,
        };

        public ProviderProfile Clone() => JsonConvert.DeserializeObject<ProviderProfile>(JsonConvert.SerializeObject(this));
    }

    /// <summary>A starting point for a new provider: its kind and usual address.</summary>
    public sealed class ProviderPreset
    {
        public ProviderPreset(string name, ProviderKind kind, string url, bool needsKey, string note)
        {
            Name = name;
            Kind = kind;
            Url = url;
            NeedsKey = needsKey;
            Note = note;
        }

        public string Name { get; }
        public ProviderKind Kind { get; }
        public string Url { get; }
        public bool NeedsKey { get; }
        public string Note { get; }
        public override string ToString() => Name;
    }

    /// <summary>The list of providers and the one in use, saved as JSON in the settings.</summary>
    public sealed class ProviderConfiguration
    {
        public const string ClaudeId = "claude";

        /// <summary>Models of the Claude provider: aliases understood by Claude Code.</summary>
        public static readonly string[] ClaudeModels = { "default", "opus", "sonnet", "haiku" };

        public static readonly ProviderPreset[] Presets =
        {
            new ProviderPreset("LM Studio (local)", ProviderKind.AnthropicCompatible, "http://localhost:1234", false,
                "Free, runs on this computer. Load the model with a context of 64k tokens or more."),
            new ProviderPreset("Ollama (local)", ProviderKind.AnthropicCompatible, "http://localhost:11434", false,
                "Free, runs on this computer. Use a model with tool support and num_ctx of 64k or more."),
            new ProviderPreset("Anthropic API (API key)", ProviderKind.AnthropicCompatible, "https://api.anthropic.com", true,
                "Claude models billed to your API key, instead of your Claude account."),
            new ProviderPreset("OpenAI", ProviderKind.OpenAICompatible, "https://api.openai.com/v1", true,
                "Billed to your OpenAI key."),
            new ProviderPreset("Google Gemini", ProviderKind.OpenAICompatible, "https://generativelanguage.googleapis.com/v1beta/openai", true,
                "Gemini through its OpenAI-compatible API. Billed to your Google AI key."),
            new ProviderPreset("Mistral", ProviderKind.OpenAICompatible, "https://api.mistral.ai/v1", true,
                "Billed to your Mistral key."),
            new ProviderPreset("DeepSeek", ProviderKind.OpenAICompatible, "https://api.deepseek.com/v1", true,
                "Billed to your DeepSeek key."),
            new ProviderPreset("Groq", ProviderKind.OpenAICompatible, "https://api.groq.com/openai/v1", true,
                "Billed to your Groq key."),
            new ProviderPreset("OpenRouter", ProviderKind.OpenAICompatible, "https://openrouter.ai/api/v1", true,
                "Many models with one key. Billed to your OpenRouter account."),
            new ProviderPreset("Other server with the OpenAI API", ProviderKind.OpenAICompatible, "", false,
                "vLLM, llama.cpp, LiteLLM, Azure OpenAI or a company server. Address ending in /v1."),
            new ProviderPreset("Other server with the Anthropic API", ProviderKind.AnthropicCompatible, "", false,
                "A server or gateway that offers /v1/messages."),
        };

        public List<ProviderProfile> Providers { get; set; } = new List<ProviderProfile>();

        /// <summary>The company proxy (password encrypted), shared by the providers that use it and the internet tools.</summary>
        public ProxySettings Proxy { get; set; } = new ProxySettings();

        public string ActiveId { get; set; } = ClaudeId;

        /// <summary>
        /// Models billed per use (OpenAI, Anthropic API, Gemini, paid OpenRouter models...) are offered and used only
        /// when this is on. Off: only free ones (see <see cref="ProviderCost"/>).
        /// </summary>
        public bool AllowPaid { get; set; }

        [JsonIgnore]
        public ProviderProfile Claude => Providers.First(p => p.IsClaude);

        /// <summary>The provider in use; Claude if the saved one no longer exists.</summary>
        [JsonIgnore]
        public ProviderProfile Active => Find(ActiveId) ?? Claude;

        public ProviderProfile Find(string id) => Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

        /// <summary>
        /// Reads the saved configuration. Without one, it starts with the Claude provider and, if the previous
        /// version had another provider configured, adds it (and keeps it in use).
        /// </summary>
        public static ProviderConfiguration Load(string json, ProviderProfile legacy = null, bool legacyActive = false)
        {
            ProviderConfiguration configuration = null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                try { configuration = JsonConvert.DeserializeObject<ProviderConfiguration>(json); }
                catch (JsonException) { configuration = null; }
                // Saved before paid models had to be turned on: whoever was already using a paid one chose it on purpose.
                if (configuration != null && json.IndexOf("\"AllowPaid\"", StringComparison.Ordinal) < 0)
                {
                    var active = configuration.Providers?.FirstOrDefault(p => p != null && p.Id == configuration.ActiveId);
                    configuration.AllowPaid = active != null && ProviderCost.IsPaid(active.Kind, active.BaseUrl, active.Model);
                }
            }

            if (configuration == null)
            {
                configuration = new ProviderConfiguration();
                if (legacy != null && !legacy.IsClaude && !string.IsNullOrWhiteSpace(legacy.BaseUrl))
                {
                    if (string.IsNullOrWhiteSpace(legacy.Name)) legacy.Name = NameFor(legacy.Kind, legacy.BaseUrl);
                    if (legacy.Models.Count == 0 && legacy.Model.Length > 0) legacy.Models.Add(legacy.Model);
                    configuration.Providers.Add(legacy);
                    if (legacyActive) configuration.ActiveId = legacy.Id;
                }
            }

            configuration.Normalize();
            return configuration;
        }

        public string Save() => JsonConvert.SerializeObject(this, Formatting.None);

        public ProviderConfiguration Clone() => Load(Save());

        /// <summary>Exactly one Claude provider, first, with its models; no empty names or duplicated ids.</summary>
        public void Normalize()
        {
            Providers = (Providers ?? new List<ProviderProfile>()).Where(p => p != null).ToList();
            Proxy = Proxy ?? new ProxySettings();
            Proxy.Url = Proxy.Url?.Trim() ?? "";
            Proxy.User = Proxy.User?.Trim() ?? "";
            Proxy.Bypass = Proxy.Bypass ?? "";
            Proxy.ProtectedPassword = Proxy.ProtectedPassword ?? "";
            var claude = Providers.FirstOrDefault(p => p.IsClaude);
            Providers.RemoveAll(p => p.IsClaude);
            claude = claude ?? new ProviderProfile();
            claude.Id = ClaudeId;
            claude.Name = "Claude";
            claude.BaseUrl = "";
            claude.ProtectedKey = "";
            claude.Models = ClaudeModels.ToList();
            if (string.IsNullOrEmpty(claude.Model)) claude.Model = "default";
            Providers.Insert(0, claude);

            var ids = new HashSet<string>(StringComparer.Ordinal) { ClaudeId };
            foreach (var provider in Providers.Skip(1))
            {
                if (string.IsNullOrEmpty(provider.Id) || !ids.Add(provider.Id))
                {
                    provider.Id = Guid.NewGuid().ToString("N");
                    ids.Add(provider.Id);
                }
                if (string.IsNullOrWhiteSpace(provider.Name)) provider.Name = NameFor(provider.Kind, provider.BaseUrl);
                provider.Models = (provider.Models ?? new List<string>())
                    .Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim())
                    .Distinct(StringComparer.Ordinal).ToList();
                provider.Model = provider.Model?.Trim() ?? "";
                if (provider.Model.Length == 0 && provider.Models.Count > 0) provider.Model = provider.Models[0];
                if (provider.Model.Length > 0 && !provider.Models.Contains(provider.Model)) provider.Models.Insert(0, provider.Model);
            }

            if (Find(ActiveId) == null) ActiveId = ClaudeId;
        }

        /// <summary>A readable name from the address, such as "localhost:1234".</summary>
        public static string NameFor(ProviderKind kind, string url)
        {
            if (kind == ProviderKind.Claude) return "Claude";
            var preset = Presets.FirstOrDefault(p => p.Url.Length > 0 && string.Equals(p.Url.TrimEnd('/'), (url ?? "").Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (preset != null) return preset.Name.Replace(" (local)", "").Replace(" (API key)", "");
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : "Provider";
        }
    }
}
