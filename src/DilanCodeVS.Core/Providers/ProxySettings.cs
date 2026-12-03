using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace DilanCodeVS.Core.Providers
{
    /// <summary>Which proxy is used for the connections that go through a proxy.</summary>
    public enum ProxyMode
    {
        /// <summary>The proxy of Windows (Internet options, automatic configuration script) or of HTTPS_PROXY.</summary>
        System,
        /// <summary>The proxy address written in the settings.</summary>
        Manual,
        /// <summary>No proxy: always direct.</summary>
        None,
    }

    /// <summary>How Dilan authenticates with the proxy.</summary>
    public enum ProxyAuthentication
    {
        /// <summary>No credentials (enough for proxies that do not ask, or that accept the machine).</summary>
        None,
        /// <summary>The Windows user signed in (NTLM or Kerberos), without typing anything.</summary>
        Windows,
        /// <summary>A user and password written in the settings (Basic, NTLM or Negotiate).</summary>
        Explicit,
    }

    /// <summary>
    /// The company proxy: used by the model providers that are set to use it, and by the connections to the
    /// internet (WebFetch, HTTP MCP servers, voice model download).
    /// </summary>
    public sealed class ProxySettings
    {
        public ProxyMode Mode { get; set; } = ProxyMode.System;

        /// <summary>For Manual: http://proxy.company.com:8080.</summary>
        public string Url { get; set; } = "";

        public ProxyAuthentication Authentication { get; set; } = ProxyAuthentication.None;

        /// <summary>For Explicit: user, or DOMAIN\user.</summary>
        public string User { get; set; } = "";

        /// <summary>The password, encrypted by the Visual Studio side (DPAPI). Never the plain password.</summary>
        public string ProtectedPassword { get; set; } = "";

        /// <summary>The plain password, only in memory.</summary>
        [JsonIgnore]
        public string Password { get; set; } = "";

        /// <summary>For Manual: addresses reached directly, separated by commas or semicolons (*.corp.local, 10.*).</summary>
        public string Bypass { get; set; } = "";

        /// <summary>For Manual: local addresses (without a dot, localhost, 127.0.0.1) are reached directly.</summary>
        public bool BypassLocal { get; set; } = true;

        /// <summary>The proxy settings in use; the Visual Studio side sets them, with the password decrypted.</summary>
        public static ProxySettings Current { get; set; } = new ProxySettings();

        public ProxySettings Clone()
        {
            var copy = JsonConvert.DeserializeObject<ProxySettings>(JsonConvert.SerializeObject(this));
            copy.Password = Password;
            return copy;
        }

        /// <summary>One line for the interface, such as "Windows proxy, Windows user".</summary>
        public string Describe()
        {
            var where = Mode == ProxyMode.None ? "direct (no proxy)" : Mode == ProxyMode.System ? "Windows proxy" : "proxy " + Url;
            if (Mode == ProxyMode.None) return where;
            return where + ", " + (Authentication == ProxyAuthentication.None ? "no credentials"
                : Authentication == ProxyAuthentication.Windows ? "Windows user" : "user " + User);
        }

        /// <summary>A problem that prevents using these settings, or null.</summary>
        public string Problem()
        {
            if (Mode == ProxyMode.Manual && !TryParseUrl(Url, out _)) return "Enter the proxy address, for example http://proxy.company.com:8080.";
            if (Mode != ProxyMode.None && Authentication == ProxyAuthentication.Explicit && string.IsNullOrWhiteSpace(User)) return "Enter the proxy user.";
            return null;
        }

        public static bool TryParseUrl(string text, out Uri uri)
        {
            uri = null;
            text = (text ?? "").Trim();
            if (text.Length == 0) return false;
            if (!text.Contains("://")) text = "http://" + text;
            return Uri.TryCreate(text, UriKind.Absolute, out uri) && (uri.Scheme == "http" || uri.Scheme == "https") && uri.Host.Length > 0;
        }

        /// <summary>The credentials for the proxy, or null.</summary>
        public ICredentials Credentials()
        {
            switch (Authentication)
            {
                case ProxyAuthentication.Windows: return CredentialCache.DefaultNetworkCredentials;
                case ProxyAuthentication.Explicit:
                    var user = (User ?? "").Trim();
                    var slash = user.IndexOf('\\');
                    return slash > 0
                        ? new NetworkCredential(user.Substring(slash + 1), Password ?? "", user.Substring(0, slash))
                        : new NetworkCredential(user, Password ?? "");
                default: return null;
            }
        }

        /// <summary>The proxy for the Manual mode, with its exceptions and credentials.</summary>
        public WebProxy ManualProxy()
        {
            TryParseUrl(Url, out var uri);
            return new WebProxy(new Uri(uri.GetLeftPart(UriPartial.Authority)), BypassLocal, BypassPatterns().ToArray()) { Credentials = Credentials() };
        }

        /// <summary>The exceptions as regular expressions for WebProxy: "*.corp.local" -> "^.*\.corp\.local$".</summary>
        public IEnumerable<string> BypassPatterns() => BypassHosts()
            .Select(h => "^(https?://)?" + Regex.Escape(h).Replace(@"\*", ".*") + "(:\\d+)?/?$");

        public IEnumerable<string> BypassHosts() => (Bypass ?? "")
            .Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(h => h.Trim()).Where(h => h.Length > 0 && h != "<local>");

        /// <summary>
        /// Sets up a handler: with these settings when useProxy, otherwise always direct.
        /// </summary>
        public void Configure(HttpClientHandler handler, bool useProxy = true)
        {
            if (!useProxy || Mode == ProxyMode.None)
            {
                handler.UseProxy = false;
                return;
            }
            handler.UseProxy = true;
            if (Mode == ProxyMode.Manual && TryParseUrl(Url, out _))
            {
                handler.Proxy = ManualProxy();
            }
            else
            {
                // The default proxy of .NET: Windows settings (also the automatic script) or HTTPS_PROXY.
                handler.Proxy = null;
                var credentials = Credentials();
                if (credentials != null) handler.DefaultProxyCredentials = credentials;
            }
            // Basic sends the credentials from the first request instead of waiting for the 407.
            if (Authentication == ProxyAuthentication.Explicit) handler.PreAuthenticate = true;
        }

        /// <summary>A handler for connections to the internet (WebFetch, MCP over HTTP, voice models).</summary>
        public static HttpClientHandler InternetHandler()
        {
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            (Current ?? new ProxySettings()).Configure(handler);
            return handler;
        }

        /// <summary>
        /// The proxy address for programs that read HTTPS_PROXY (Claude Code, Node), for a connection to target.
        /// With Explicit, the user and password go in the address (the only way Node takes them). Null: direct.
        /// Node cannot use the Windows user (NTLM): with Windows authentication the address goes without credentials.
        /// </summary>
        public string EnvironmentUrl(Uri target)
        {
            Uri proxy;
            if (Mode == ProxyMode.None) return null;
            if (Mode == ProxyMode.Manual)
            {
                if (!TryParseUrl(Url, out proxy)) return null;
                if (target != null && ManualProxy().IsBypassed(target)) return null;
            }
            else
            {
                if (target == null) return null;
                try
                {
                    var system = WebRequest.GetSystemWebProxy();
                    if (system.IsBypassed(target)) return null;
                    proxy = system.GetProxy(target);
                }
                catch (Exception ex) when (ex is PlatformNotSupportedException || ex is InvalidOperationException || ex is System.Security.SecurityException) { return null; }
                if (proxy == null || proxy == target || proxy.Host == target.Host) return null;
            }
            var builder = new UriBuilder(proxy.Scheme, proxy.Host, proxy.Port);
            if (Authentication == ProxyAuthentication.Explicit && !string.IsNullOrEmpty(User))
            {
                builder.UserName = Uri.EscapeDataString(User.Trim());
                builder.Password = Uri.EscapeDataString(Password ?? "");
            }
            return builder.Uri.GetLeftPart(UriPartial.Authority);
        }

        /// <summary>The proxy address with the password hidden, for messages.</summary>
        public static string Masked(string url) =>
            string.IsNullOrEmpty(url) ? url : Regex.Replace(url, @"(://[^:/@]+):[^@/]*@", "$1:***@");

        // ---------- Connection test ----------

        /// <summary>
        /// Tries to reach target with these settings (and the CA certificate, if any) and explains the result:
        /// whether the proxy asked for credentials, rejected them, or the certificate failed.
        /// </summary>
        public async Task<ProxyTestResult> TestAsync(Uri target, string caCertificateFile, TimeSpan timeout, CancellationToken ct, HttpMessageHandler handlerForTests = null)
        {
            var result = new ProxyTestResult { Settings = this, Target = target };
            var started = DateTime.UtcNow;
            try
            {
                HttpMessageHandler handler = handlerForTests;
                if (handler == null)
                {
                    var created = ProviderHttp.CreateHandler(new ProviderSettings { UseProxy = true, Proxy = this, CaCertificateFile = caCertificateFile ?? "" });
                    handler = created;
                }
                using (var client = new HttpClient(handler, handlerForTests == null) { Timeout = timeout })
                using (var request = new HttpRequestMessage(HttpMethod.Get, target))
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    result.Status = (int)response.StatusCode;
                    if (result.Status == 407)
                    {
                        var schemes = response.Headers.ProxyAuthenticate.Select(h => h.Scheme).Distinct().ToList();
                        result.Message = "The proxy asks for authentication (407)" + (schemes.Count > 0 ? " with " + string.Join(", ", schemes) : "") + ". " +
                                         (Authentication == ProxyAuthentication.None ? "Try the Windows user or a user and password."
                                             : Authentication == ProxyAuthentication.Windows ? "It did not accept the Windows user: try a user and password (DOMAIN\\user)."
                                             : "It did not accept the user and password.");
                    }
                    else
                    {
                        // Any answer of the server (also 401 or 404) means the network path works.
                        result.Success = true;
                        result.Message = $"Connected: the server answered {result.Status} {response.ReasonPhrase}.";
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                result.Message = $"No answer in {timeout.TotalSeconds:0} seconds: the proxy or the server is not reachable this way.";
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is WebException || ex is System.IO.IOException || ex is System.Security.Authentication.AuthenticationException
                                       || ex is InvalidOperationException || ex is UnauthorizedAccessException || ex is System.Security.Cryptography.CryptographicException)
            {
                result.Message = Explain(ex);
            }
            result.Elapsed = DateTime.UtcNow - started;
            return result;
        }

        /// <summary>The cause of a connection error in one line.</summary>
        public static string Explain(Exception ex)
        {
            var messages = new List<string>();
            for (var e = ex; e != null; e = e.InnerException) if (!string.IsNullOrWhiteSpace(e.Message) && !messages.Contains(e.Message)) messages.Add(e.Message.Trim());
            var all = string.Join(" ", messages);
            string hint = null;
            if (Regex.IsMatch(all, "407|proxy authentication", RegexOptions.IgnoreCase)) hint = "The proxy asks for authentication: try the Windows user or a user and password.";
            else if (Regex.IsMatch(all, "certificate|SSL|TLS|trust relationship|remote certificate", RegexOptions.IgnoreCase)) hint = "The certificate is not trusted: the proxy may inspect HTTPS with the company certificate. Set the internal CA certificate of the provider, or install it in Windows.";
            else if (Regex.IsMatch(all, "No such host|name.*not.*resolved|could not be resolved|nombre", RegexOptions.IgnoreCase)) hint = "The name could not be resolved: outside the company network the internet may only work through the proxy.";
            else if (Regex.IsMatch(all, "refused|actively refused|denegó", RegexOptions.IgnoreCase)) hint = "The connection was refused: check the address and port.";
            return (hint == null ? "" : hint + " ") + "(" + all + ")";
        }

        /// <summary>
        /// The combinations worth trying, from the simplest: direct, Windows proxy without and with the Windows
        /// user, and the manual proxy (if there is an address) without credentials, with the Windows user and
        /// with the user and password (if there is a user).
        /// </summary>
        public IEnumerable<ProxySettings> Candidates()
        {
            ProxySettings With(ProxyMode mode, ProxyAuthentication auth)
            {
                var copy = Clone();
                copy.Mode = mode;
                copy.Authentication = auth;
                return copy;
            }
            yield return With(ProxyMode.None, ProxyAuthentication.None);
            yield return With(ProxyMode.System, ProxyAuthentication.None);
            yield return With(ProxyMode.System, ProxyAuthentication.Windows);
            var hasUser = !string.IsNullOrWhiteSpace(User);
            if (hasUser) yield return With(ProxyMode.System, ProxyAuthentication.Explicit);
            if (TryParseUrl(Url, out _))
            {
                yield return With(ProxyMode.Manual, ProxyAuthentication.None);
                yield return With(ProxyMode.Manual, ProxyAuthentication.Windows);
                if (hasUser) yield return With(ProxyMode.Manual, ProxyAuthentication.Explicit);
            }
        }
    }

    public sealed class ProxyTestResult
    {
        public ProxySettings Settings { get; set; }
        public Uri Target { get; set; }
        public bool Success { get; set; }
        public int Status { get; set; }
        public string Message { get; set; } = "";
        public TimeSpan Elapsed { get; set; }
    }
}
