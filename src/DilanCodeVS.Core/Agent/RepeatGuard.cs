using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Stops a model that calls the same tool with the same input again and again (small models do): the third
    /// identical read gets the earlier result back with a nudge instead of running, and the sixth ends the turn.
    /// Anything that changes state (an edit, a command, an action of the IDE) starts the count again.
    /// </summary>
    internal sealed class RepeatGuard
    {
        public const int NudgeAt = 3;
        public const int StopAt = 6;

        /// <summary>Reads in a row of things already read, without an edit, a command or an answer: the model is going round in circles.</summary>
        public const int WanderNudgeAt = 10;
        public const int WanderStopAt = 20;

        private int _readsInRow;

        private readonly Dictionary<string, (int Count, string Result)> _calls = new Dictionary<string, (int, string)>(StringComparer.Ordinal);

        /// <summary>
        /// Actions (run the tests, build, a command) repeated with the same input and the same result, with no edit
        /// in between: running them again cannot give anything new (the same test run again and again).
        /// </summary>
        private readonly Dictionary<string, (int Count, string Result)> _actions = new Dictionary<string, (int, string)>(StringComparer.Ordinal);

        /// <summary>Read tools whose answer changes by itself (state, output of something running): asking again is waiting, not repeating.</summary>
        private static readonly string[] Polled = { "TaskOutput", "getIdeState", "debugState", "readOutput", "debugThreads", "debugProcesses" };

        private static string Key(JObject call) =>
            (string)call["name"] + " " + ((call["input"] as JObject)?.ToString(Formatting.None) ?? "{}");

        /// <summary>The reply to give instead of running the call, and the text to end the turn with, if the model is repeating itself.</summary>
        public (JObject Reply, string StopWith) Check(JObject call, IReadOnlyList<AgentTool> tools)
        {
            var key = Key(call);
            if (_readsInRow + 1 >= WanderStopAt && IsRead(call, tools))
                return (null, $"Stopped: the model read {_readsInRow} times in a row things it had already read, without changing anything or answering. " +
                              "Try a more concrete request (for example naming the tool to use), or a bigger model.");
            if (_actions.TryGetValue(key, out var action) && action.Count + 1 >= NudgeAt) return Repeated(call, key, action, _actions);
            if (!_calls.TryGetValue(key, out var seen) || seen.Count + 1 < NudgeAt) return (null, null);
            return Repeated(call, key, seen, _calls);
        }

        private (JObject Reply, string StopWith) Repeated(JObject call, string key, (int Count, string Result) seen, Dictionary<string, (int Count, string Result)> calls)
        {
            var count = seen.Count + 1;
            calls[key] = (count, seen.Result);
            _readsInRow++;   // a read that is not run is still a step without progress
            var name = (string)call["name"];
            var shortName = name.StartsWith("mcp__", StringComparison.Ordinal) ? name.Substring(name.LastIndexOf("__", StringComparison.Ordinal) + 2) : name;
            var earlier = seen.Result ?? "";
            if (earlier.Length > 4000) earlier = earlier.Substring(0, 4000) + "\n[…]";
            var reply = new JObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = (string)call["id"],
                ["content"] = $"Not run: you already called {shortName} with this same input {count - 1} times and the result does not change. " +
                              "Do not call it again. Use the result below and take the next step towards what the user asked " +
                              "(another tool, an edit, or your answer).\n\nThe result:\n" + earlier,
                ["is_error"] = true,
            };
            var stop = count >= StopAt
                ? $"Stopped: the model kept calling {shortName} with the same input without making progress. Try rephrasing the request, or a bigger model."
                : null;
            return (reply, stop);
        }

        private static bool IsRead(JObject call, IReadOnlyList<AgentTool> tools) =>
            tools.FirstOrDefault(t => t.Name == (string)call["name"])?.Kind == ToolKind.Read;

        public void Record(JObject call, IReadOnlyList<AgentTool> tools, JObject result)
        {
            var key = Key(call);
            // A change of state: what was read before may read differently now.
            // Commands and actions (step over, run tests) may rightly be repeated; reading the same thing may not.
            if (!IsRead(call, tools))
            {
                _calls.Clear();
                _readsInRow = 0;
                var kind = tools.FirstOrDefault(t => t.Name == (string)call["name"])?.Kind;
                // An edit may change what an action gives: running it again is then progress.
                if (kind == ToolKind.Edit) { _actions.Clear(); return; }
                var text = result["content"]?.Type == JTokenType.String ? (string)result["content"] : result["content"]?.ToString(Formatting.None);
                _actions[key] = _actions.TryGetValue(key, out var before) && before.Result == text ? (before.Count + 1, text) : (1, text);
                return;
            }
            // Waiting for something that runs (its state, its output) is not going round in circles.
            if (Polled.Any(p => ((string)call["name"]).EndsWith(p, StringComparison.Ordinal))) return;
            // Only a read of something already read counts: another part of a long file, another expression in the
            // debugger or another search is new information, and investigating takes many of them in a row.
            var again = _calls.TryGetValue(key, out var seen);
            if (again && ++_readsInRow == WanderNudgeAt && result["content"]?.Type == JTokenType.String)
                result["content"] = (string)result["content"] +
                    $"\n\n[Note: this is your {WanderNudgeAt}th read in a row of something you had already read, without changing anything. You have enough information: " +
                    "take the step the user asked for now (run the tool that does it, edit the code, or answer).]";
            _calls[key] = (again ? seen.Count + 1 : 1, (string)result["content"]);
        }
    }
}
