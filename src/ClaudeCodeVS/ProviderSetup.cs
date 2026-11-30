using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ClaudeCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;

namespace ClaudeCodeVS
{
    /// <summary>Proveedor del modelo elegido en las opciones y puente local para la API de OpenAI.</summary>
    public sealed partial class ClaudeCodePackage
    {
        private OpenAIBridge _bridge;

        /// <summary>Cambió el proveedor: las conversaciones abiertas se reinician con el nuevo.</summary>
        internal event Action ProviderChanged;

        internal void ApplyProvider()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var options = Options;
            var settings = new ProviderSettings
            {
                Kind = options.Provider,
                BaseUrl = options.ProviderUrl ?? "",
                Model = options.ProviderModel ?? "",
                ApiKey = options.ProviderKey,
                UseProxy = options.ProviderUseProxy,
                CaCertificateFile = options.ProviderCaCertificate ?? "",
                MaxOutputTokens = options.ProviderMaxOutputTokens,
            };
            ModelProvider.Current = settings;
            PrepareProviderConfig();
            if (settings.Kind == ProviderKind.OpenAICompatible)
            {
                if (_bridge == null)
                {
                    _bridge = new OpenAIBridge(() => ModelProvider.Current) { Log = m => System.Diagnostics.Debug.WriteLine("[Claude Code] " + m) };
                    _bridge.Start();
                }
                var bridge = _bridge;
                ModelProvider.Bridge = () => (bridge.Url, bridge.Token);
            }
            else
            {
                _bridge?.Dispose();
                _bridge = null;
                ModelProvider.Bridge = null;
            }
            ProviderChanged?.Invoke();
        }
    }

    public sealed partial class ClaudeCodePackage
    {
        /// <summary>Copia los ajustes, skills y demás del usuario a la carpeta de los otros proveedores.</summary>
        internal static void PrepareProviderConfig()
        {
            if (ModelProvider.Current.IsClaude) return;
            try { ModelProvider.PrepareConfigDirectory(ClaudeCodeVS.Core.Ide.IdeServer.ClaudeHome); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine("[Claude Code] provider config: " + ex.Message);
            }
        }
    }

    /// <summary>La clave se guarda cifrada para el usuario de Windows (DPAPI).</summary>
    internal static class SecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ClaudeCodeVS provider key");

        public static string Protect(string secret) => string.IsNullOrEmpty(secret)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException || ex is FormatException) { return ""; }
        }
    }
}
