using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// A conversation with an agent engine: the Claude Code CLI (<see cref="ClaudeSession"/>) or the built-in
    /// agent (<see cref="Agent.NativeAgentSession"/>). Both emit the stream-json messages of the CLI, so the
    /// panel does not need to know which one is running.
    /// </summary>
    public interface IAgentSession : IDisposable
    {
        event Action<JObject> MessageReceived;
        event Action<int, string> Exited;

        Func<JObject, CancellationToken, Task<PermissionDecision>> PermissionHandler { get; set; }
        Func<string, Task> BeforeEdit { get; set; }
        bool IsRunning { get; }

        void Start();
        Task<JObject> InitializeAsync();
        Task SendUserMessageAsync(JArray content, string messageId = null);
        Task SendUserTextAsync(string text);
        Task<JObject> InterruptAsync();
        Task<JObject> SetPermissionModeAsync(string mode);
        Task<JObject> SetModelAsync(string model);
        Task<JObject> RewindFilesAsync(string userMessageId, bool dryRun);
        Task<JObject> RequestAsync(string subtype, JObject arguments = null);
        Task<JObject> McpStatusAsync();
        Task<JObject> McpToggleAsync(string serverName, bool enabled);
    }
}
