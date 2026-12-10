using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Why the agent made each change, to show it next to the change while the user decides to keep or undo it.
    /// The reason is what the model said just before the edit (it is asked to explain each fix), or the
    /// "reason" of the edit's input when it gives one.
    /// </summary>
    public sealed class EditReasons
    {
        public static readonly string[] EditTools = { "Edit", "Write", "MultiEdit", "NotebookEdit" };
        public const int MaxLength = 600;

        private readonly Dictionary<string, List<(string NewText, string Reason)>> _byFile =
            new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        private string _lastText;

        /// <summary>Records the reasons of the edits in an agent message (stream-json "assistant" message).</summary>
        /// <param name="resolve">Turns the edit's file_path into a full path.</param>
        private readonly object _gate = new object();

        public void Track(JObject message, Func<string, string> resolve)
        {
            lock (_gate) TrackCore(message, resolve);
        }

        private void TrackCore(JObject message, Func<string, string> resolve)
        {
            var type = (string)message?["type"];
            // Only what the agent said after the last tool result explains the next edit ("I will run the tests" does not).
            if (type == "result" || type == "user") { _lastText = null; return; }
            if (type != "assistant" || !(message["message"]?["content"] is JArray content)) return;
            var said = string.Concat(content.Where(b => (string)b["type"] == "text").Select(b => (string)b["text"])).Trim();
            if (said.Length > 0) _lastText = said;
            foreach (var call in content.OfType<JObject>().Where(b => (string)b["type"] == "tool_use" && EditTools.Contains((string)b["name"])))
            {
                var input = call["input"] as JObject;
                var path = (string)input?["file_path"] ?? (string)input?["notebook_path"];
                if (string.IsNullOrEmpty(path)) continue;
                var reason = Clean((string)input["reason"]) ?? Clean(_lastText);
                if (reason == null) continue;
                var full = resolve(path);
                var texts = new List<string>();
                if (input["new_string"] != null) texts.Add((string)input["new_string"]);
                if (input["content"] != null) texts.Add((string)input["content"]);
                if (input["new_source"] != null) texts.Add((string)input["new_source"]);
                if (input["edits"] is JArray edits) texts.AddRange(edits.Select(e => (string)e["new_string"]).Where(t => t != null));
                if (texts.Count == 0) texts.Add(null);
                foreach (var text in texts) AddCore(full, text, reason);
            }
        }

        /// <summary>What the agent said since the last tool result, cleaned: the explanation of the edit it asks to make now.</summary>
        public string LastSaid
        {
            get { lock (_gate) return Clean(_lastText); }
        }

        public void Add(string path, string newText, string reason)
        {
            lock (_gate) AddCore(path, newText, reason);
        }

        private void AddCore(string path, string newText, string reason)
        {
            reason = Clean(reason);
            if (path == null || reason == null) return;
            path = Path.GetFullPath(path);
            if (!_byFile.TryGetValue(path, out var list)) _byFile[path] = list = new List<(string, string)>();
            list.Add((newText, reason));
        }

        /// <summary>The reason of the change whose new text contains these added lines; else the latest one of the file.</summary>
        public string For(string path, IEnumerable<string> addedLines)
        {
            lock (_gate) return ForCore(path, addedLines);
        }

        private string ForCore(string path, IEnumerable<string> addedLines)
        {
            if (path == null || !_byFile.TryGetValue(Path.GetFullPath(path), out var list) || list.Count == 0) return null;
            var lines = (addedLines ?? Enumerable.Empty<string>()).Select(l => l.Trim()).Where(l => l.Length > 2).ToList();
            if (lines.Count > 0)
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    var text = list[i].NewText;
                    if (text != null && lines.Any(l => text.IndexOf(l, StringComparison.Ordinal) >= 0)) return list[i].Reason;
                }
            return list[list.Count - 1].Reason;
        }

        public void Forget(string path)
        {
            if (path != null) lock (_gate) _byFile.Remove(Path.GetFullPath(path));
        }

        public void Clear()
        {
            lock (_gate) _byFile.Clear();
        }

        /// <summary>Forgets the files that are no longer pending review.</summary>
        public void Retain(Func<string, bool> pending)
        {
            lock (_gate)
                foreach (var path in _byFile.Keys.Where(p => !pending(p)).ToList()) _byFile.Remove(path);
        }

        /// <summary>Plain text without markdown, in a few sentences.</summary>
        public static string Clean(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = Regex.Replace(text, "```[\\s\\S]*?```", " ");
            text = Regex.Replace(text, @"<ide_state[^>]*>[\s\S]*?</ide_state>", " ");
            text = Regex.Replace(text, @"^\s*(#+|[-*>]|\d+\.)\s+", "", RegexOptions.Multiline);
            text = text.Replace("**", "").Replace("__", "").Replace("`", "");
            text = Regex.Replace(text, @"^\s*(Why|Por qué|Porque)\s*:\s*", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\s+", " ").Trim();
            text = Agent.LoopDetector.BeforeSecondThoughts(text);
            if (text.Length == 0) return null;
            if (text.Length > MaxLength)
            {
                var cut = text.LastIndexOf(". ", MaxLength, StringComparison.Ordinal);
                text = cut > MaxLength / 3 ? text.Substring(0, cut + 1) : text.Substring(0, MaxLength) + "…";
            }
            return text;
        }
    }
}
