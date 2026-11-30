using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClaudeCodeVS.Core.Ide;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCodeVS.Core.Cli
{
    public sealed class SessionSummary
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>Lee las conversaciones que el CLI guarda en ~/.claude/projects.</summary>
    public static class SessionHistory
    {
        public static string ProjectDirectory(string workingDirectory, string claudeHome = null)
        {
            var name = new StringBuilder();
            foreach (var c in workingDirectory.TrimEnd('\\', '/'))
                name.Append(c < 128 && char.IsLetterOrDigit(c) ? c : '-');
            // Los otros proveedores guardan sus conversaciones en su propia carpeta.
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

        /// <summary>Mensajes de usuario y asistente de la conversación principal, para repintarla al reanudar.</summary>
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
            // El CLI puede tener el fichero abierto para escritura.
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
