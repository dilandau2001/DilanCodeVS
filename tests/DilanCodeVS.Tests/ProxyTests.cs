using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Providers;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class ProxyTests
    {
        /// <summary>
        /// A minimal HTTP proxy that asks for Basic authentication (407) and, with the right credentials,
        /// answers itself for any address (it never connects anywhere).
        /// </summary>
        private sealed class FakeProxy : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly string _expected;
            public readonly List<string> Requests = new List<string>();

            public FakeProxy(string user, string password)
            {
                _expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));
                _listener.Start();
                _ = Task.Run(AcceptAsync);
            }

            public string Url => "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;

            private async Task AcceptAsync()
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(); }
                    catch (Exception) { return; }
                    _ = Task.Run(() => Serve(client));
                }
            }

            private async Task Serve(TcpClient client)
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    while (true)
                    {
                        var first = await reader.ReadLineAsync();
                        if (string.IsNullOrEmpty(first)) return;
                        string auth = null, line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                            if (line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)) auth = line.Substring(20).Trim();
                        lock (Requests) Requests.Add(first + (auth == null ? "" : " [auth]"));
                        string response;
                        if (auth == _expected)
                            response = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\nok";
                        else
                            response = "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"corp\"\r\nContent-Length: 0\r\n\r\n";
                        var bytes = Encoding.ASCII.GetBytes(response);
                        await stream.WriteAsync(bytes, 0, bytes.Length);
                    }
                }
            }

            public void Dispose() => _listener.Stop();
        }

        private static ProxySettings Manual(string url, ProxyAuthentication auth = ProxyAuthentication.None, string user = "", string password = "") =>
            new ProxySettings { Mode = ProxyMode.Manual, Url = url, Authentication = auth, User = user, Password = password };

        [Fact]
        public async Task A_proxy_that_asks_for_credentials_is_explained_and_works_with_user_and_password()
        {
            using (var proxy = new FakeProxy("corp\\ana", "p@ss:word"))
            {
                var target = new Uri("http://models.example.invalid/v1/models");

                var none = await Manual(proxy.Url).TestAsync(target, null, TimeSpan.FromSeconds(10), CancellationToken.None);
                Assert.False(none.Success);
                Assert.Equal(407, none.Status);
                Assert.Contains("asks for authentication", none.Message);
                Assert.Contains("Basic", none.Message);

                var wrong = await Manual(proxy.Url, ProxyAuthentication.Explicit, "corp\\ana", "bad").TestAsync(target, null, TimeSpan.FromSeconds(10), CancellationToken.None);
                Assert.False(wrong.Success);
                Assert.Contains("did not accept the user and password", wrong.Message);

                var right = await Manual(proxy.Url, ProxyAuthentication.Explicit, "corp\\ana", "p@ss:word").TestAsync(target, null, TimeSpan.FromSeconds(10), CancellationToken.None);
                Assert.True(right.Success, right.Message);
                Assert.Equal(200, right.Status);
                Assert.Contains(proxy.Requests, r => r.StartsWith("GET http://models.example.invalid/v1/models") && r.EndsWith("[auth]"));
            }
        }

        [Fact]
        public async Task The_provider_connection_uses_the_proxy_only_when_asked()
        {
            using (var proxy = new FakeProxy("ana", "secret"))
            {
                var settings = new ProviderSettings
                {
                    Kind = ProviderKind.OpenAICompatible, BaseUrl = "http://llm.example.invalid/v1", UseProxy = true,
                    Proxy = Manual(proxy.Url, ProxyAuthentication.Explicit, "ana", "secret"),
                };
                using (var client = new HttpClient(ProviderHttp.CreateHandler(settings), true) { Timeout = TimeSpan.FromSeconds(10) })
                    Assert.Equal("ok", await client.GetStringAsync("http://llm.example.invalid/v1/models"));

                settings.UseProxy = false;
                using (var client = new HttpClient(ProviderHttp.CreateHandler(settings), true) { Timeout = TimeSpan.FromSeconds(10) })
                    await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetStringAsync("http://llm.example.invalid/v1/models"));
                Assert.Single(proxy.Requests, r => r.EndsWith("[auth]"));
            }
        }

        [Fact]
        public void Manual_proxy_skips_the_listed_and_local_addresses()
        {
            var proxy = Manual("proxy.corp:8080");
            proxy.Bypass = "*.corp.local, intranet;10.*";
            var web = proxy.ManualProxy();
            Assert.Equal(new Uri("http://proxy.corp:8080/"), web.Address);
            Assert.True(web.IsBypassed(new Uri("https://llm.corp.local:8443/v1")));
            Assert.True(web.IsBypassed(new Uri("http://10.1.2.3/")));
            Assert.True(web.IsBypassed(new Uri("http://localhost:1234/")));
            Assert.False(web.IsBypassed(new Uri("https://api.openai.com/v1")));

            var handler = new HttpClientHandler();
            proxy.Configure(handler);
            Assert.True(handler.UseProxy);
            Assert.IsType<WebProxy>(handler.Proxy);
            proxy.Configure(handler, useProxy: false);
            Assert.False(handler.UseProxy);
        }

        [Fact]
        public void Credentials_follow_the_chosen_authentication()
        {
            Assert.Null(new ProxySettings().Credentials());
            Assert.Same(CredentialCache.DefaultNetworkCredentials, new ProxySettings { Authentication = ProxyAuthentication.Windows }.Credentials());
            var domain = (NetworkCredential)Manual("p:1", ProxyAuthentication.Explicit, "CORP\\ana", "x").Credentials();
            Assert.Equal(("CORP", "ana", "x"), (domain.Domain, domain.UserName, domain.Password));

            var handler = new HttpClientHandler();
            new ProxySettings { Mode = ProxyMode.System, Authentication = ProxyAuthentication.Windows }.Configure(handler);
            Assert.True(handler.UseProxy);
            Assert.Null(handler.Proxy);
            Assert.Same(CredentialCache.DefaultNetworkCredentials, handler.DefaultProxyCredentials);
        }

        [Fact]
        public void Claude_code_gets_the_proxy_with_its_credentials_in_HTTPS_PROXY()
        {
            var proxy = Manual("http://proxy.corp:8080", ProxyAuthentication.Explicit, "CORP\\ana", "p@ss word");
            proxy.Bypass = "*.corp.local";

            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HTTPS_PROXY"] = "http://old:1" };
            ModelProvider.Apply(environment, false, new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "https://api.anthropic.com", Model = "m", UseProxy = true, Proxy = proxy });
            Assert.Equal("http://CORP%5Cana:p%40ss%20word@proxy.corp:8080", environment["HTTPS_PROXY"]);
            Assert.Equal(environment["HTTPS_PROXY"], environment["HTTP_PROXY"]);
            Assert.Contains("*.corp.local", environment["NO_PROXY"]);
            Assert.Contains("localhost", environment["NO_PROXY"]);
            Assert.Equal("http://CORP%5Cana:***@proxy.corp:8080", ProxySettings.Masked(environment["HTTPS_PROXY"]));

            // A server in the bypass list goes direct.
            var bypassed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HTTPS_PROXY"] = "http://old:1" };
            ModelProvider.Apply(bypassed, false, new ProviderSettings { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "https://llm.corp.local", Model = "m", UseProxy = true, Proxy = proxy });
            Assert.False(bypassed.ContainsKey("HTTPS_PROXY"));

            // OpenAI API: Claude Code talks to the local bridge (which uses the proxy), always directly.
            var bridged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ModelProvider.Bridge = () => ("http://127.0.0.1:5555", "t");
            try { ModelProvider.Apply(bridged, false, new ProviderSettings { Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://api.openai.com/v1", Model = "m", UseProxy = true, Proxy = proxy }); }
            finally { ModelProvider.Bridge = null; }
            Assert.False(bridged.ContainsKey("HTTPS_PROXY"));
            Assert.Contains("127.0.0.1", bridged["NO_PROXY"]);

            // Claude provider: untouched unless it is set to use the proxy.
            var claude = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HTTPS_PROXY"] = "http://env:3128" };
            ModelProvider.Apply(claude, true, new ProviderSettings { Kind = ProviderKind.Claude, Proxy = proxy });
            Assert.Equal("http://env:3128", claude["HTTPS_PROXY"]);
            ModelProvider.Apply(claude, true, new ProviderSettings { Kind = ProviderKind.Claude, UseProxy = true, Proxy = proxy });
            Assert.StartsWith("http://CORP%5Cana:", claude["HTTPS_PROXY"]);

            // No proxy: the proxy of the environment is removed.
            ModelProvider.Apply(claude, true, new ProviderSettings { Kind = ProviderKind.Claude, UseProxy = true, Proxy = new ProxySettings { Mode = ProxyMode.None } });
            Assert.False(claude.ContainsKey("HTTPS_PROXY"));
        }

        [Fact]
        public void Every_combination_worth_trying_is_offered_from_the_simplest()
        {
            var basic = new ProxySettings().Candidates().Select(c => c.Describe()).ToList();
            Assert.Equal(new[] { "direct (no proxy)", "Windows proxy, no credentials", "Windows proxy, Windows user" }, basic);

            var full = Manual("proxy:8080", ProxyAuthentication.None, "ana", "x").Candidates().Select(c => (c.Mode, c.Authentication)).ToList();
            Assert.Equal(7, full.Count);
            Assert.Equal((ProxyMode.Manual, ProxyAuthentication.Explicit), full.Last());
            Assert.All(Manual("proxy:8080", ProxyAuthentication.None, "ana", "x").Candidates(), c => Assert.Equal("x", c.Password));
        }

        [Fact]
        public void Settings_problems_are_reported_and_the_password_is_never_saved_in_clear()
        {
            Assert.NotNull(Manual("").Problem());
            Assert.NotNull(Manual("proxy:8080", ProxyAuthentication.Explicit).Problem());
            Assert.Null(Manual("proxy:8080").Problem());
            Assert.Null(new ProxySettings().Problem());

            var configuration = ProviderConfiguration.Load("");
            configuration.Proxy = Manual("proxy:8080", ProxyAuthentication.Explicit, "ana", "plain-secret");
            configuration.Proxy.ProtectedPassword = "encrypted";
            var json = configuration.Save();
            Assert.DoesNotContain("plain-secret", json);
            var loaded = ProviderConfiguration.Load(json);
            Assert.Equal(ProxyMode.Manual, loaded.Proxy.Mode);
            Assert.Equal("encrypted", loaded.Proxy.ProtectedPassword);
            Assert.Equal("", loaded.Proxy.Password);
            Assert.Equal(ProxyMode.System, ProviderConfiguration.Load("{\"Providers\":[]}").Proxy.Mode);
        }

        [Fact]
        public void Connection_errors_are_explained()
        {
            Assert.Contains("certificate is not trusted", ProxySettings.Explain(new HttpRequestException("x", new System.Security.Authentication.AuthenticationException("The remote certificate is invalid"))));
            Assert.Contains("asks for authentication", ProxySettings.Explain(new HttpRequestException("Response status code does not indicate success: 407 (Proxy Authentication Required).")));
            Assert.Contains("refused", ProxySettings.Explain(new HttpRequestException("No connection could be made because the target machine actively refused it.")));
        }
    }
}
