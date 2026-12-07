using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DilanCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>Model provider chosen in the settings and local bridge for the OpenAI API.</summary>
    public sealed partial class DilanCodePackage
    {
        private OpenAIBridge _bridge;

        /// <summary>The provider changed: open conversations restart with the new one.</summary>
        internal event Action ProviderChanged;

        /// <summary>The configured providers and the one in use.</summary>
        internal ProviderConfiguration ProviderConfiguration => Options.Providers;

        /// <summary>Saves the providers and starts using the active one.</summary>
        internal void SaveProviders(ProviderConfiguration configuration)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            configuration.Normalize();
            Options.Providers = configuration;
            Options.SaveSettingsToStorage();
            ApplyProvider();
        }

        /// <summary>Switches to a configured provider and, for providers other than Claude, to one of its models.</summary>
        internal void UseProvider(string id, string model)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var configuration = ProviderConfiguration;
            var provider = configuration.Find(id);
            if (provider == null) return;
            var changed = configuration.ActiveId != provider.Id;
            configuration.ActiveId = provider.Id;
            if (!provider.IsClaude && !string.IsNullOrWhiteSpace(model) && provider.Model != model.Trim())
            {
                provider.Model = model.Trim();
                changed = true;
            }
            if (changed) SaveProviders(configuration);
        }

        internal void ApplyProvider()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var configuration = ProviderConfiguration;
            var proxy = configuration.Proxy.Clone();
            proxy.Password = SecretStore.Unprotect(proxy.ProtectedPassword);
            ProxySettings.Current = proxy;
            ProviderCost.AllowPaid = configuration.AllowPaid;
            var active = configuration.Active;
            var settings = active.ToSettings(SecretStore.Unprotect(active.ProtectedKey));
            ModelProvider.Current = settings;
            PrepareProviderConfig();
            if (settings.Kind == ProviderKind.OpenAICompatible)
            {
                if (_bridge == null)
                {
                    _bridge = new OpenAIBridge(() => ModelProvider.Current) { Log = m => System.Diagnostics.Debug.WriteLine("[Dilan] " + m) };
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

    public sealed partial class DilanCodePackage
    {
        /// <summary>Copies the user's settings, skills and the rest to the folder of the other providers.</summary>
        internal static void PrepareProviderConfig()
        {
            if (ModelProvider.Current.IsClaude) return;
            try { ModelProvider.PrepareConfigDirectory(DilanCodeVS.Core.Ide.IdeServer.ClaudeHome); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine("[Dilan] provider config: " + ex.Message);
            }
        }
    }

    /// <summary>The key is stored encrypted for the Windows user (DPAPI).</summary>
    internal static class SecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DilanCodeVS provider key");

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
