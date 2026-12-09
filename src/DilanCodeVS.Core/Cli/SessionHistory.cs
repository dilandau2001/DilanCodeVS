using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DilanCodeVS.Core.Ide;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    public sealed class SessionSummary
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>Reads the conversations the CLI keeps in ~/.claude/projects.</summary>
    public static class SessionHistory
    {
        public static string ProjectDirectory(string workingDirectory, string claudeHome = null)
        {
            var name = new StringBuilder();
            foreach (var c in workingDirectory.TrimEnd('\\', '/'))
                name.Append(c < 128 && char.IsLetterOrDigit(c) ? c : '-');
            // The other providers keep their conversations in their own folder.
            return Path.Combine(claudeHome ?? Providers.ModelProvider.Home(IdeServer.ClaudeHome), "projects", name.ToString());
        }

        public static IReadOnlyList<SessionSummary> List(string workingDirectory, int max = 30, string claudeHome = null)
        {
            var directory = ProjectDirectory(workingDirectory, claudeHome);
            if (!Directory.Exists(directory)) return new SessionSummary[0];
            return new DirectoryInfo(directory).GetFiles("*.jsonl")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new SessionSummary
                {
                    Id = Path.GetFileNameWithoutExtension(f.Name),
                    Title = Title(f.FullName),
                    LastWriteUtc = f.LastWriteTimeUtc,
                })
                .Where(s => s.Title != null)
                .Take(max)
                .ToList();
        }

        /// <summary>
        /// The files of a saved conversation (its .jsonl and the folder of its subagents and tool results, if any), to delete
        /// it; empty when the id is not a conversation of this folder. Only ids that are GUIDs: never a path from outside.
        /// </summary>
        public static IReadOnlyList<string> Files(string workingDirectory, string sessionId, string claudeHome = null)
        {
            if (!Guid.TryParse(sessionId, out var id)) return new string[0];
            var directory = ProjectDirectory(workingDirectory, claudeHome);
            var file = Path.Combine(directory, id.ToString("D") + ".jsonl");
            var folder = Path.Combine(directory, id.ToString("D"));
            var files = new List<string>();
            if (File.Exists(file)) files.Add(file);
            if (Directory.Exists(folder)) files.Add(folder);
            return files;
        }

        /// <summary>User and assistant messages of the main conversation, to redraw it when resuming.</summary>
        public static IReadOnlyList<JObject> Load(string workingDirectory, string sessionId, string claudeHome = null)
        {
            if (!Guid.TryParse(sessionId, out _)) return new JObject[0];
            var path = Path.Combine(ProjectDirectory(workingDirectory, claudeHome), sessionId + ".jsonl");
            if (!File.Exists(path)) return new JObject[0];
            return Entries(path).Where(IsConversation).ToList();
        }

        private static bool IsConversation(JObject entry)
        {
            var type = (string)entry["type"];
            return (type == "user" || type == "assistant")
                && (bool?)entry["isSidechain"] != true
                && (bool?)entry["isMeta"] != true;
        }

        private static string Title(string path)
        {
            string firstPrompt = null;
            foreach (var entry in Entries(path).Take(200))
            {
                var type = (string)entry["type"];
                if (type == "summary") return (string)entry["summary"];
                if (type == "ai-title") return (string)entry["aiTitle"];
                if (firstPrompt != null || type != "user" || !IsConversation(entry)) continue;

                var content = entry["message"]?["content"];
                var text = content?.Type == JTokenType.String
                    ? (string)content
                    : (string)(content as JArray)?.FirstOrDefault(b => (string)b["type"] == "text")?["text"];
                if (!string.IsNullOrWhiteSpace(text) && text[0] != '<') firstPrompt = text.Trim();
            }
            if (firstPrompt == null) return null;
            firstPrompt = firstPrompt.Replace('\r', ' ').Replace('\n', ' ');
            return firstPrompt.Length > 80 ? firstPrompt.Substring(0, 80) + "…" : firstPrompt;
        }

        private static IEnumerable<JObject> Entries(string path)
        {
            // The CLI may have the file open for writing.
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    JObject entry = null;
                    try { entry = JObject.Parse(line); }
                    catch (JsonException) { /* línea a medio escribir */ }
                    if (entry != null) yield return entry;
                }
            }
        }
    }
}
