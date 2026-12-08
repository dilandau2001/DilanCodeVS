using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using DilanCodeVS.Core.Cli;

namespace DilanCodeVS.Core.Providers
{
    public enum ProviderKind
    {
        /// <summary>Claude Code with the Claude account (subscription), as before.</summary>
        Claude,
        /// <summary>A server that speaks the Anthropic messages API (LM Studio, Ollama, gateways).</summary>
        AnthropicCompatible,
        /// <summary>A server with the OpenAI API (OpenAI, Azure, vLLM, LM Studio...), through the local bridge.</summary>
        OpenAICompatible,
    }

    public sealed class ProviderSettings
    {
        public ProviderKind Kind { get; set; }
        public string BaseUrl { get; set; } = "";
        public string Model { get; set; } = "";
        public string ApiKey { get; set; } = "";
        /// <summary>Name of the configured provider, for the interface.</summary>
        public string Name { get; set; } = "";
        /// <summary>Reach the server through the proxy (Network and proxy). By default it goes direct (internal network).</summary>
        public bool UseProxy { get; set; }
        /// <summary>The proxy for this connection; null: ProxySettings.Current.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public ProxySettings Proxy { get; set; }
        [Newtonsoft.Json.JsonIgnore]
        public ProxySettings EffectiveProxy => Proxy ?? ProxySettings.Current ?? new ProxySettings();
        /// <summary>Internal certificate authority (PEM or DER) if the server uses HTTPS with its own certificate.</summary>
        public string CaCertificateFile { get; set; } = "";
        /// <summary>Token limit of each reply; 0: what Claude Code asks for. Servers with a small context need it.</summary>
        public int MaxOutputTokens { get; set; }
        /// <summary>Tokens the model takes in a request (its context window); 0: asked of the server, or a default.</summary>
        public int ContextWindow { get; set; }

        /// <summary>Server name, to exclude it from the proxy.</summary>
        public string ServerHost => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : null;

        public bool IsClaude => Kind == ProviderKind.Claude;

        /// <summary>Short name for the interface.</summary>
        public string Label => IsClaude ? "Claude" : (string.IsNullOrEmpty(Model) ? DisplayName : Model + " · " + DisplayName);

        private string DisplayName => string.IsNullOrEmpty(Name) ? Host() : Name;

        private string Host() => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : BaseUrl;

        /// <summary>The CLI appends /v1/messages: the base address must not include /v1.</summary>
        public static string AnthropicBase(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            return url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? url.Substring(0, url.Length - 3) : url;
        }

        /// <summary>Address to which /chat/completions and /models are appended. Without a path, /v1 is assumed.</summary>
        public static string OpenAIBase(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.AbsolutePath == "/" || uri.AbsolutePath.Length == 0) ? url + "/v1" : url;
        }

        /// <summary>Address of the model list with the OpenAI API (almost every server offers it).</summary>
        public string ModelsUrl => (Kind == ProviderKind.AnthropicCompatible ? AnthropicBase(BaseUrl) + "/v1" : OpenAIBase(BaseUrl)) + "/models";
    }

    /// <summary>
    /// Which model the CLI uses. With a provider other than Claude it gets its own address and key,
    /// so it never sends the session of the Claude account to another server.
    /// </summary>
    public static class ModelProvider
    {
        private static readonly string[] ModelVariables =
        {
            "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL",
            "ANTHROPIC_DEFAULT_FABLE_MODEL", "ANTHROPIC_SMALL_FAST_MODEL", "CLAUDE_CODE_SUBAGENT_MODEL",
        };

        public static readonly string[] OfflineVariables =
        {
            "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "DISABLE_AUTOUPDATER", "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING",
            "DISABLE_BUG_COMMAND", "CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY",
        };

        public static ProviderSettings Current { get; set; } = new ProviderSettings();

        /// <summary>
        /// CLI configuration folder for the other providers. It does not contain the session of the Claude
        /// account: if the CLI finds it, it sends it to the server even when given another key.
        /// </summary>
        public static string ConfigDirectory { get; set; } =
            DilanCodeVS.Core.Product.DataPath("provider-config");

        /// <summary>CLI folder of the current provider (history, settings).</summary>
        public static string Home(string claudeHome) => Current == null || Current.IsClaude ? claudeHome : ConfigDirectory;

        /// <summary>
        /// Copies the user's settings, instructions, skills, agents, commands and rules to the folder of the
        /// other providers. Never the credentials nor ~/.claude.json, which keeps the account data.
        /// </summary>
        public static void PrepareConfigDirectory(string claudeHome)
        {
            var target = ConfigDirectory;
            System.IO.Directory.CreateDirectory(target);
            foreach (var file in new[] { "settings.json", "CLAUDE.md" })
            {
                var source = System.IO.Path.Combine(claudeHome, file);
                if (System.IO.File.Exists(source)) System.IO.File.Copy(source, System.IO.Path.Combine(target, file), true);
            }
            foreach (var folder in new[] { "skills", "agents", "commands", "rules", "output-styles" })
            {
                var source = System.IO.Path.Combine(claudeHome, folder);
                if (System.IO.Directory.Exists(source)) Mirror(source, System.IO.Path.Combine(target, folder));
            }
        }

        private static void Mirror(string source, string target)
        {
            System.IO.Directory.CreateDirectory(target);
            foreach (var file in System.IO.Directory.GetFiles(source))
                System.IO.File.Copy(file, System.IO.Path.Combine(target, System.IO.Path.GetFileName(file)), true);
            foreach (var child in System.IO.Directory.GetDirectories(source))
                if ((System.IO.File.GetAttributes(child) & System.IO.FileAttributes.ReparsePoint) == 0)
                    Mirror(child, System.IO.Path.Combine(target, System.IO.Path.GetFileName(child)));
        }

        /// <summary>Address and key of the local bridge when the provider uses the OpenAI API.</summary>
        public static Func<(string url, string token)> Bridge { get; set; }

        public static void Apply(IDictionary<string, string> environment, bool allowApiKey) =>
            Apply(environment, allowApiKey, Current);

        public static void Apply(IDictionary<string, string> environment, bool allowApiKey, ProviderSettings provider)
        {
            if (provider == null || provider.IsClaude)
            {
                if (!allowApiKey) foreach (var name in Billing.ApiKeyVariables) environment.Remove(name);
                // Off: Claude Code keeps the proxy of the environment, as when it runs in a terminal.
                if (provider != null && provider.UseProxy) ApplyProxy(environment, provider.EffectiveProxy, new Uri("https://api.anthropic.com"));
                return;
            }

            foreach (var name in Billing.ApiKeyVariables.Concat(ModelVariables).Concat(new[] { "ANTHROPIC_BASE_URL", "CLAUDE_CODE_OAUTH_TOKEN" })) environment.Remove(name);
            environment["CLAUDE_CONFIG_DIR"] = ConfigDirectory;
            string url, token;
            if (provider.Kind == ProviderKind.OpenAICompatible)
            {
                if (Bridge == null) throw new InvalidOperationException("The OpenAI bridge is not running.");
                (url, token) = Bridge();
            }
            else
            {
                url = ProviderSettings.AnthropicBase(provider.BaseUrl);
                // A value is set even without a key: that way the CLI does not use the Claude account.
                token = string.IsNullOrEmpty(provider.ApiKey) ? "no-key" : provider.ApiKey;
            }
            if (provider.Kind == ProviderKind.AnthropicCompatible && ProviderCost.Blocked(provider.Kind, provider.BaseUrl, provider.Model))
            {
                // Paid model and paid models are off: the CLI (or the terminal) never reaches it. The chat explains why before sending.
                url = "http://127.0.0.1:9";
                token = "paid-models-are-off";
            }
            environment["ANTHROPIC_BASE_URL"] = url;
            if (provider.UseProxy && provider.EffectiveProxy.Mode != ProxyMode.None && provider.Kind == ProviderKind.AnthropicCompatible)
            {
                // Claude Code reaches the server itself: it gets the proxy in HTTPS_PROXY.
                Uri.TryCreate(url, UriKind.Absolute, out var server);
                ApplyProxy(environment, provider.EffectiveProxy, server);
            }
            else if (provider.UseProxy && provider.Kind == ProviderKind.OpenAICompatible)
            {
                // Claude Code talks to the local bridge, which uses the proxy: the bridge must be reached directly.
                AddNoProxy(environment, new[] { "localhost", "127.0.0.1" });
            }
            else
            {
                // The model server (or the local bridge) is reached directly, even if the computer has a proxy.
                var hosts = new[] { "localhost", "127.0.0.1", provider.Kind == ProviderKind.AnthropicCompatible ? provider.ServerHost : null };
                foreach (var name in new[] { "NO_PROXY", "no_proxy" })
                {
                    var current = environment.TryGetValue(name, out var value) ? value : "";
                    var list = current.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(h => h.Trim()).ToList();
                    list.AddRange(hosts.Where(h => !string.IsNullOrEmpty(h) && !list.Contains(h, StringComparer.OrdinalIgnoreCase)));
                    environment[name] = string.Join(",", list);
                }
            }
            if (!string.IsNullOrWhiteSpace(provider.CaCertificateFile)) environment["NODE_EXTRA_CA_CERTS"] = provider.CaCertificateFile;
            if (provider.MaxOutputTokens > 0) environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = provider.MaxOutputTokens.ToString();
            // An API key has priority over the account session (ANTHROPIC_AUTH_TOKEN does not: the CLI sent the session).
            environment["ANTHROPIC_API_KEY"] = token;
            if (!string.IsNullOrEmpty(provider.Model))
                foreach (var name in ModelVariables) environment[name] = provider.Model;
            // No internet: no telemetry, error reports, updates or external checks.
            // (OfflineTests checks that with a local model the CLI attempts no outbound connection.)
            foreach (var name in OfflineVariables) environment[name] = "1";
            // Claude Code hides MCP tools behind ToolSearch. Other models seldom look them up: a local model called
            // listTests 80 times because it never loaded runTests. They get every tool directly.
            environment["ENABLE_TOOL_SEARCH"] = "false";
        }

        private static readonly string[] ProxyVariables = { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy" };

        /// <summary>
        /// Gives Claude Code (Node) the proxy: the manual one always; the Windows one when the environment has none
        /// (Node does not read the Windows settings). The user and password go in the address with Explicit.
        /// </summary>
        public static void ApplyProxy(IDictionary<string, string> environment, ProxySettings proxy, Uri target)
        {
            if (proxy == null) return;
            if (proxy.Mode == ProxyMode.None)
            {
                foreach (var name in ProxyVariables) environment.Remove(name);
                return;
            }
            var hasProxy = ProxyVariables.Any(n => environment.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v));
            var replace = proxy.Mode == ProxyMode.Manual || !hasProxy || proxy.Authentication == ProxyAuthentication.Explicit;
            if (replace)
            {
                var url = proxy.EnvironmentUrl(target);
                if (url != null)
                    foreach (var name in ProxyVariables) environment[name] = url;
                else if (proxy.Mode == ProxyMode.Manual)
                    foreach (var name in ProxyVariables) environment.Remove(name);
            }
            var direct = new List<string> { "localhost", "127.0.0.1" };
            if (proxy.Mode == ProxyMode.Manual) direct.AddRange(proxy.BypassHosts());
            AddNoProxy(environment, direct);
        }

        private static void AddNoProxy(IDictionary<string, string> environment, IEnumerable<string> hosts)
        {
            foreach (var name in new[] { "NO_PROXY", "no_proxy" })
            {
                var current = environment.TryGetValue(name, out var value) ? value : "";
                var list = current.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(h => h.Trim()).ToList();
                list.AddRange(hosts.Where(h => !string.IsNullOrEmpty(h) && !list.Contains(h, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase));
                environment[name] = string.Join(",", list);
            }
        }

        /// <summary>For ProcessStartInfo.EnvironmentVariables.</summary>
        public static void Apply(StringDictionary environment, bool allowApiKey)
        {
            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in environment.Keys) copy[key] = environment[key];
            Apply(copy, allowApiKey);
            foreach (var key in environment.Keys.Cast<string>().ToList())
                if (!copy.ContainsKey(key)) environment.Remove(key);
            foreach (var pair in copy) environment[pair.Key] = pair.Value;
        }
    }
}
