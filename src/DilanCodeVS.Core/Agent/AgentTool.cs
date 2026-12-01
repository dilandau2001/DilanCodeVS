using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>What a tool may do, which decides whether the user is asked before it runs.</summary>
    public enum ToolKind
    {
        /// <summary>Only reads: never asks.</summary>
        Read,
        /// <summary>Changes files: asks unless the mode lets edits through.</summary>
        Edit,
        /// <summary>Runs commands or changes the IDE state: asks unless the mode lets everything through.</summary>
        Execute,
    }

    public sealed class ToolResult
    {
        public ToolResult(string text, bool isError = false)
        {
            Text = text ?? "";
            IsError = isError;
        }

        public string Text { get; }
        public bool IsError { get; }
        public static ToolResult Error(string text) => new ToolResult(text, true);
    }

    /// <summary>What the tools of a session share: where they work and what they must not read.</summary>
    public sealed class ToolContext
    {
        public string WorkingDirectory { get; set; }
        public List<string> AdditionalDirectories { get; set; } = new List<string>();
        public bool ProtectSecrets { get; set; } = true;
        /// <summary>Called before a file changes (review marks, checkpoints, source control checkout).</summary>
        public Func<string, Task> BeforeWrite { get; set; }
        /// <summary>Files the model has read in this session; Edit and Write refuse to change one it has not seen.</summary>
        public HashSet<string> ReadFiles { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The latest to-do list written by the model.</summary>
        public JArray Todos { get; set; } = new JArray();
        /// <summary>Commands and subagents running in the background, by ID.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, BackgroundTask> Background { get; } =
            new System.Collections.Concurrent.ConcurrentDictionary<string, BackgroundTask>(StringComparer.Ordinal);
        /// <summary>A background task started, progressed or ended (task_started, task_progress, task_notification).</summary>
        public Action<BackgroundTask, string> TaskChanged { get; set; }
        /// <summary>Asks the model (system prompt, text) without tools, for WebFetch.</summary>
        public Func<string, string, CancellationToken, Task<string>> Summarize { get; set; }
    }

    /// <summary>A tool the built-in agent offers to the model, with the same name and input as in Claude Code.</summary>
    public sealed class AgentTool
    {
        private readonly Func<JObject, ToolContext, CancellationToken, Task<ToolResult>> _run;

        public AgentTool(string name, string description, ToolKind kind, JObject schema,
            Func<JObject, ToolContext, CancellationToken, Task<ToolResult>> run)
        {
            Name = name;
            Description = description;
            Kind = kind;
            Schema = schema;
            _run = run;
        }

        public string Name { get; }
        public string Description { get; }
        public ToolKind Kind { get; }
        public JObject Schema { get; }

        public Task<ToolResult> RunAsync(JObject input, ToolContext context, CancellationToken ct) => _run(input, context, ct);

        public JObject Definition() => new JObject { ["name"] = Name, ["description"] = Description, ["input_schema"] = Schema };

        /// <summary>Builds a JSON schema from "name:type" or "name:type!" (required), as IdeTool does.</summary>
        public static JObject SchemaOf(params string[] parameters)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (var parameter in parameters)
            {
                var parts = parameter.TrimEnd('!').Split(new[] { ':' }, 3);
                var property = new JObject { ["type"] = parts[1] };
                if (parts.Length > 2) property["description"] = parts[2];
                if (parts[1] == "array") property["items"] = new JObject { ["type"] = "object" };
                properties[parts[0]] = property;
                if (parameter.EndsWith("!")) required.Add(parts[0]);
            }
            var schema = new JObject { ["type"] = "object", ["properties"] = properties };
            if (required.Count > 0) schema["required"] = required;
            return schema;
        }
    }
}
