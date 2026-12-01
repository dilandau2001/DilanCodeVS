using System;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>One-shot requests (suggestions, inline chat, quick fixes): the CLI or a direct call to the model.</summary>
    public interface ICompleter : IDisposable
    {
        void Warm();
        Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken, bool keepWarm = true, bool raw = false, Action<string> partial = null);
    }

    /// <summary>Calls the model directly, without tools or conversation, with the system prompt of the feature.</summary>
    public sealed class NativeCompleter : ICompleter
    {
        private const string DefaultPrompt =
            "You are a code completion engine. The user sends a file split at <CURSOR/>. " +
            "Reply with ONLY the text to insert at the cursor: no explanations, no markdown fences, no repetition of existing code. " +
            "Keep it short (at most a few lines). Reply with nothing if no completion makes sense.";

        private readonly ModelClient _client;
        private readonly string _systemPrompt;

        public NativeCompleter(ProviderSettings provider, string systemPrompt = null, System.Net.Http.HttpMessageHandler handler = null)
        {
            _client = new ModelClient(provider, handler);
            _systemPrompt = systemPrompt ?? DefaultPrompt;
        }

        /// <summary>Nothing to start: there is no process.</summary>
        public void Warm() { }

        public async Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken, bool keepWarm = true, bool raw = false, Action<string> partial = null)
        {
            var messages = new JArray(new JObject { ["role"] = "user", ["content"] = prompt });
            var text = await _client.CompleteAsync(_systemPrompt, messages, 4096, cancellationToken,
                partial == null ? (Action<string>)null : soFar => partial(Completer.Clean(soFar))).ConfigureAwait(false);
            return raw ? text : Completer.Clean(text);
        }

        public void Dispose() => _client.Dispose();
    }
}
