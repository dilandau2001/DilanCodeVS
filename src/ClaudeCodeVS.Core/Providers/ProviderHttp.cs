using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ClaudeCodeVS.Core.Providers
{
    /// <summary>
    /// Conexión con el servidor del modelo dentro de una red de empresa: sin proxy salvo que se pida, y con la
    /// autoridad de certificación interna si el servidor usa HTTPS con un certificado propio.
    /// </summary>
    public static class ProviderHttp
    {
        public static HttpClientHandler CreateHandler(ProviderSettings settings)
        {
            var handler = new HttpClientHandler { UseProxy = settings.UseProxy };
            var authority = LoadCertificate(settings.CaCertificateFile);
            if (authority != null)
                handler.ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
                    Trusts(authority, certificate, errors);
            return handler;
        }

        /// <summary>Acepta lo que Windows ya acepta, o una cadena que termina en la autoridad indicada.</summary>
        public static bool Trusts(X509Certificate2 authority, X509Certificate2 certificate, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            // Un nombre que no coincide nunca se acepta.
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0 || certificate == null) return false;
            using (var chain = new X509Chain())
            {
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // sin internet no hay listas de revocación
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                chain.ChainPolicy.ExtraStore.Add(authority);
                if (!chain.Build(certificate)) return false;
                var root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
                return root.Thumbprint == authority.Thumbprint;
            }
        }

        /// <summary>Certificado en PEM o DER; null si no se indicó ninguno.</summary>
        public static X509Certificate2 LoadCertificate(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var bytes = File.ReadAllBytes(path);
            var text = Encoding.ASCII.GetString(bytes);
            const string begin = "-----BEGIN CERTIFICATE-----", end = "-----END CERTIFICATE-----";
            var start = text.IndexOf(begin, StringComparison.Ordinal);
            if (start >= 0)
            {
                var stop = text.IndexOf(end, start, StringComparison.Ordinal);
                var base64 = new string(text.Substring(start + begin.Length, stop - start - begin.Length).Where(c => !char.IsWhiteSpace(c)).ToArray());
                bytes = Convert.FromBase64String(base64);
            }
            return new X509Certificate2(bytes);
        }
    }
}
