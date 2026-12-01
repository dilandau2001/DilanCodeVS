using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Inline code suggestions. Each request uses a clean process without tools (it carries no
    /// context) and leaves the next one started to reduce the wait.
    /// </summary>
    public sealed class Completer : Agent.ICompleter
    {
        private const string SystemPrompt =
            "You are a code completion engine. The user sends a file split at <CURSOR/>. " +
            "Reply with ONLY the text to insert at the cursor: no explanations, no markdown fences, no repetition of existing code. " +
            "Keep it short (at most a few lines). Reply with nothing if no completion makes sense.";

        private readonly string _executable;
        private readonly string _model;
        private readonly string _workingDirectory;
        private readonly object _gate = new object();
        private ClaudeSession _spare;
        private bool _disposed;

        private readonly string _systemPrompt;

        public Completer(string executable, string workingDirectory, string model = "haiku", string systemPrompt = null)
        {
            _systemPrompt = systemPrompt ?? SystemPrompt;
            _executable = executable;
            _workingDirectory = workingDirectory;
            _model = model;
        }

        public static string BuildPrompt(string fileName, string before, string after)
        {
            const int maxBefore = 6000, maxAfter = 2000;
            if (before.Length > maxBefore) before = before.Substring(before.Length - maxBefore);
            if (after.Length > maxAfter) after = after.Substring(0, maxAfter);
            return $"File: {fileName}\n{before}<CURSOR/>{after}";
        }

        /// <summary>Removes the code fences the model adds despite the instructions.</summary>
        public static string Clean(string answer)
        {
            if (string.IsNullOrEmpty(answer)) return "";
            var text = answer.Replace("\r\n", "\n").Replace("<CURSOR/>", "");
            if (text.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                text = text.TrimStart();
                var first = text.IndexOf('\n');
                var last = text.LastIndexOf("```", StringComparison.Ordinal);
                text = first >= 0 && last > first ? text.Substring(first + 1, last - first - 1) : "";
            }
            return text.TrimEnd();
        }

        internal ClaudeSessionOptions Options() => new ClaudeSessionOptions
        {
            ExecutablePath = _executable,
            WorkingDirectory = _workingDirectory,
            Model = _model,
            SystemPrompt = _systemPrompt,
            Isolated = true,
        };

        private ClaudeSession StartSession()
        {
            var session = new ClaudeSession(Options());
            session.Start();
            return session;
        }

        /// <summary>Starts a spare process. It uses no quota until a request is sent to it.</summary>
        public void Warm()
        {
            lock (_gate)
            {
                if (!_disposed && (_spare == null || !_spare.IsRunning)) _spare = StartSession();
            }
        }

        public async Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken, bool keepWarm = true, bool raw = false, Action<string> partial = null)
        {
            ClaudeSession session;
            lock (_gate)
            {
                session = _spare?.IsRunning == true ? _spare : StartSession();
                _spare = null;
            }
            using (session)
            {
                var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var received = new System.Text.StringBuilder();
                session.MessageReceived += message =>
                {
                    // Partial text to show the suggestion while it arrives.
                    if (partial != null && (string)message["type"] == "stream_event"
                        && (string)message["event"]?["delta"]?["text"] is string piece)
                    {
                        received.Append(piece);
                        partial(Clean(received.ToString()));
                    }
                    if ((string)message["type"] != "result") return;
                    if ((bool?)message["is_error"] == true) done.TrySetException(new InvalidOperationException((string)message["result"] ?? "Claude returned an error."));
                    else done.TrySetResult(raw ? (string)message["result"] ?? "" : Clean((string)message["result"]));
                };
                session.Exited += (code, error) => done.TrySetException(new InvalidOperationException($"Claude Code exited ({code}). {error}"));
                using (cancellationToken.Register(() => done.TrySetCanceled()))
                {
                    await session.SendUserTextAsync(prompt).ConfigureAwait(false);
                    var result = await done.Task.ConfigureAwait(false);
                    if (keepWarm) _ = Task.Run(Warm);
                    return result;
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _spare?.Dispose();
                _spare = null;
            }
        }
    }
}
