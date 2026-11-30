using System;
using System.Threading;
using ClaudeCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Elegir el proveedor del modelo desde el panel.</summary>
    internal sealed partial class ChatControl
    {
        private void OnProviderChanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Cada proceso del CLI se arrancó con el proveedor anterior: se cierran y se reabren al enviar.
            foreach (var conversation in _conversations.Values) conversation.Dispose();
            PostSettings();
        }

        private ProviderSettings ProviderFrom(JObject message)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Enum.TryParse((string)message["kind"], out ProviderKind kind);
            var key = (string)message["key"];
            return new ProviderSettings
            {
                Kind = kind,
                BaseUrl = ((string)message["url"] ?? "").Trim(),
                Model = ((string)message["model"] ?? "").Trim(),
                // Vacío: se mantiene la clave guardada.
                ApiKey = string.IsNullOrEmpty(key) ? _package.Options.ProviderKey : key,
                UseProxy = (bool?)message["useProxy"] == true,
                CaCertificateFile = ((string)message["caFile"] ?? "").Trim(),
                MaxOutputTokens = (int?)message["maxTokens"] ?? 0,
            };
        }

        private async Task HandleProviderAsync(string type, string tab, JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = _package.Options;
            switch (type)
            {
                case "providerGet":
                    PostTo(tab, "provider", new
                    {
                        kind = options.Provider.ToString(),
                        url = options.ProviderUrl,
                        model = options.ProviderModel,
                        hasKey = options.ProviderKeyProtected.Length > 0,
                        useProxy = options.ProviderUseProxy,
                        caFile = options.ProviderCaCertificate,
                        maxTokens = options.ProviderMaxOutputTokens,
                    });
                    break;
                case "providerModels":
                {
                    var settings = ProviderFrom(message);
                    try
                    {
                        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                        {
                            var models = await ProviderModels.ListAsync(settings, timeout.Token);
                            PostTo(tab, "providerModels", new { models });
                        }
                    }
                    catch (Exception ex) { PostTo(tab, "providerModels", new { error = ex.Message }); }
                    break;
                }
                case "providerSave":
                {
                    var settings = ProviderFrom(message);
                    if (!settings.IsClaude && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
                    {
                        PostTo(tab, "error", new { text = "Enter the server address, for example http://localhost:1234." });
                        break;
                    }
                    if (settings.CaCertificateFile.Length > 0)
                    {
                        try { ProviderHttp.LoadCertificate(settings.CaCertificateFile).Dispose(); }
                        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is FormatException
                                                   || ex is System.Security.Cryptography.CryptographicException)
                        {
                            PostTo(tab, "error", new { text = "Could not read the certificate: " + ex.Message });
                            break;
                        }
                    }
                    options.Provider = settings.Kind;
                    options.ProviderUrl = settings.BaseUrl;
                    options.ProviderModel = settings.Model;
                    options.ProviderUseProxy = settings.UseProxy;
                    options.ProviderCaCertificate = settings.CaCertificateFile;
                    options.ProviderMaxOutputTokens = settings.MaxOutputTokens;
                    if ((bool?)message["clearKey"] == true) options.ProviderKey = "";
                    else if (!string.IsNullOrEmpty((string)message["key"])) options.ProviderKey = (string)message["key"];
                    options.SaveSettingsToStorage();
                    _package.ApplyProvider();
                    PostTo(tab, "info", new { text = "Model provider: " + ModelProvider.Current.Label + ". Conversations continue with it from the next message." });
                    break;
                }
            }
        }
    }
}
