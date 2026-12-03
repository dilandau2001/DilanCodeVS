using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DilanCodeVS.Core.Providers
{
    /// <summary>
    /// Connection to the model server inside a company network: no proxy unless asked, and with the
    /// internal certificate authority if the server uses HTTPS with its own certificate.
    /// </summary>
    public static class ProviderHttp
    {
        public static HttpClientHandler CreateHandler(ProviderSettings settings)
        {
            var handler = new HttpClientHandler();
            settings.EffectiveProxy.Configure(handler, settings.UseProxy);
            var authority = LoadCertificate(settings.CaCertificateFile);
            if (authority != null)
                handler.ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
                    Trusts(authority, certificate, errors);
            return handler;
        }

        /// <summary>Accepts what Windows already accepts, or a chain that ends in the given authority.</summary>
        public static bool Trusts(X509Certificate2 authority, X509Certificate2 certificate, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            // A name that does not match is never accepted.
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0 || certificate == null) return false;
            using (var chain = new X509Chain())
            {
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // without internet there are no revocation lists
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                chain.ChainPolicy.ExtraStore.Add(authority);
                if (!chain.Build(certificate)) return false;
                var root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
                return root.Thumbprint == authority.Thumbprint;
            }
        }

        /// <summary>Certificate in PEM or DER; null if none was given.</summary>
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
