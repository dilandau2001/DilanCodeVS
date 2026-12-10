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
        /// <summary>The files of the solution as Solution Explorer knows them (null: no solution); read again when the solution changes.</summary>
        public Func<SolutionIndex> Solution { get; set; }

        /// <summary>
        /// Where to look for files: the working directory, the folders added to the session and the folders of the
        /// solution's files outside it (the sources of a solution generated in a build folder), without nesting.
        /// </summary>
        public List<string> SearchRoots()
        {
            SolutionIndex index = null;
            try { index = Solution?.Invoke(); }
            catch (Exception) { /* without the index, the folders alone */ }
            var all = new[] { WorkingDirectory }.Concat(AdditionalDirectories ?? new List<string>()).Concat(index?.Roots ?? new string[0])
                .Where(f => !string.IsNullOrEmpty(f) && System.IO.Directory.Exists(f)).Select(f => f.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var kept = new List<string>();
            foreach (var folder in all.OrderBy(f => f.Length))
                if (!kept.Any(k => (folder + "\\").StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase))) kept.Add(folder);
            // The working directory first: relative paths and results read from there.
            return kept.OrderBy(f => string.Equals(f, WorkingDirectory?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        }

        public SolutionIndex SolutionOrNull()
        {
            try { return Solution?.Invoke(); }
            catch (Exception) { return null; }
        }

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
        /// <summary>
        /// How many characters a Read may return (the share of the model's context one tool result may take); 0: no
        /// limit known. A file that fits is returned whole, as a developer has it open, instead of in small windows.
        /// </summary>
        public Func<int> ReadBudget { get; set; }
        /// <summary>Files a Read returned whole, with their time of last change then: read again unchanged, only the lines asked for.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> WholeFiles { get; } =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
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
