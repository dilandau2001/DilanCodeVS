using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using ClaudeCodeVS.Core.Cli;

namespace ClaudeCodeVS.Core.Providers
{
    public enum ProviderKind
    {
        /// <summary>Claude Code con la cuenta de Claude (suscripción), como hasta ahora.</summary>
        Claude,
        /// <summary>Un servidor que habla la API de mensajes de Anthropic (LM Studio, Ollama, pasarelas).</summary>
        AnthropicCompatible,
        /// <summary>Un servidor con la API de OpenAI (OpenAI, Azure, vLLM, LM Studio...), a través del puente local.</summary>
        OpenAICompatible,
    }

    public sealed class ProviderSettings
    {
        public ProviderKind Kind { get; set; }
        public string BaseUrl { get; set; } = "";
        public string Model { get; set; } = "";
        public string ApiKey { get; set; } = "";
        /// <summary>Usar el proxy del sistema para llegar al servidor. Por defecto se va directo (red interna).</summary>
        public bool UseProxy { get; set; }
        /// <summary>Autoridad de certificación interna (PEM o DER) si el servidor usa HTTPS con certificado propio.</summary>
        public string CaCertificateFile { get; set; } = "";
        /// <summary>Límite de tokens de cada respuesta; 0: el que pida Claude Code. Los servidores con poco contexto lo necesitan.</summary>
        public int MaxOutputTokens { get; set; }

        /// <summary>Nombre del servidor, para excluirlo del proxy.</summary>
        public string ServerHost => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Host : null;

        public bool IsClaude => Kind == ProviderKind.Claude;

        /// <summary>Nombre corto para la interfaz.</summary>
        public string Label => IsClaude ? "Claude" : (string.IsNullOrEmpty(Model) ? Host() : Model + " · " + Host());

        private string Host() => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : BaseUrl;

        /// <summary>El CLI añade /v1/messages: la dirección base no debe llevar /v1.</summary>
        public static string AnthropicBase(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            return url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? url.Substring(0, url.Length - 3) : url;
        }

        /// <summary>Dirección a la que se añade /chat/completions y /models. Sin ruta, se supone /v1.</summary>
        public static string OpenAIBase(string url)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.AbsolutePath == "/" || uri.AbsolutePath.Length == 0) ? url + "/v1" : url;
        }

        /// <summary>Dirección de la lista de modelos con la API de OpenAI (la ofrecen casi todos los servidores).</summary>
        public string ModelsUrl => (Kind == ProviderKind.AnthropicCompatible ? AnthropicBase(BaseUrl) + "/v1" : OpenAIBase(BaseUrl)) + "/models";
    }

    /// <summary>
    /// Qué modelo usa el CLI. Con un proveedor distinto de Claude se le da una dirección y una clave propias,
    /// así nunca envía la sesión de la cuenta de Claude a otro servidor.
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
        /// Carpeta de configuración del CLI para los otros proveedores. No contiene la sesión de la cuenta de
        /// Claude: si el CLI la encuentra, la envía al servidor aunque se le dé otra clave.
        /// </summary>
        public static string ConfigDirectory { get; set; } =
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeCodeVS", "provider-config");

        /// <summary>Carpeta del CLI que corresponde al proveedor actual (historial, ajustes).</summary>
        public static string Home(string claudeHome) => Current == null || Current.IsClaude ? claudeHome : ConfigDirectory;

        /// <summary>
        /// Copia en la carpeta de los otros proveedores los ajustes, instrucciones, skills, agentes, comandos y
        /// reglas del usuario. Nunca las credenciales ni ~/.claude.json, que guarda los datos de la cuenta.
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

        /// <summary>Dirección y clave del puente local cuando el proveedor usa la API de OpenAI.</summary>
        public static Func<(string url, string token)> Bridge { get; set; }

        public static void Apply(IDictionary<string, string> environment, bool allowApiKey) =>
            Apply(environment, allowApiKey, Current);

        public static void Apply(IDictionary<string, string> environment, bool allowApiKey, ProviderSettings provider)
        {
            if (provider == null || provider.IsClaude)
            {
                if (!allowApiKey) foreach (var name in Billing.ApiKeyVariables) environment.Remove(name);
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
                // Sin clave también se pone un valor: así el CLI no usa la cuenta de Claude.
                token = string.IsNullOrEmpty(provider.ApiKey) ? "no-key" : provider.ApiKey;
            }
            environment["ANTHROPIC_BASE_URL"] = url;
            if (!provider.UseProxy)
            {
                // El servidor del modelo (o el puente local) se alcanza directamente, aunque el equipo tenga proxy.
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
            // Una clave de API tiene prioridad sobre la sesión de la cuenta (ANTHROPIC_AUTH_TOKEN no: el CLI enviaba la sesión).
            environment["ANTHROPIC_API_KEY"] = token;
            if (!string.IsNullOrEmpty(provider.Model))
                foreach (var name in ModelVariables) environment[name] = provider.Model;
            // Sin internet: nada de telemetría, informes de errores, actualizaciones ni comprobaciones externas.
            // (OfflineTests comprueba que con un modelo local el CLI no intenta ninguna conexión hacia fuera.)
            foreach (var name in OfflineVariables) environment[name] = "1";
        }

        /// <summary>Para ProcessStartInfo.EnvironmentVariables.</summary>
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
