using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace DilanCodeVS.Core.Cli
{
    public sealed class SavedTab
    {
        public string SessionId { get; set; }
        public string Title { get; set; }
        public string Mode { get; set; }
        public string Model { get; set; }
        public string Effort { get; set; }
        public string WorkingDirectory { get; set; }
    }

    /// <summary>
    /// What the panel remembers of a solution: open tabs and names or hiding of conversations.
    /// It does not modify the files of the CLI.
    /// </summary>
    public sealed class PanelState
    {
        public List<SavedTab> Tabs { get; set; } = new List<SavedTab>();
        public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>();
        public HashSet<string> Archived { get; set; } = new HashSet<string>();
        public Dictionary<string, string> Groups { get; set; } = new Dictionary<string, string>();
        public bool KeepOld { get; set; }

        /// <summary>Archives what has not been touched for <paramref name="days"/> days; grouped ones are kept.</summary>
        public bool ArchiveOld(IEnumerable<SessionSummary> sessions, int days, DateTime nowUtc)
        {
            if (days <= 0 || KeepOld) return false;
            var changed = false;
            foreach (var session in sessions)
                if (nowUtc - session.LastWriteUtc > TimeSpan.FromDays(days) && !Groups.ContainsKey(session.Id))
                    changed |= Archived.Add(session.Id);
            return changed;
        }

        private static string PathFor(string folder, string root)
        {
            using (var hash = SHA256.Create())
            {
                var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(folder.TrimEnd('\\', '/').ToLowerInvariant()));
                return Path.Combine(root, BitConverter.ToString(bytes, 0, 8).Replace("-", "") + ".json");
            }
        }

        private static string DefaultRoot =>
            DilanCodeVS.Core.Product.DataPath("state");

        public static PanelState Load(string folder, string root = null)
        {
            try
            {
                var path = PathFor(folder, root ?? DefaultRoot);
                if (File.Exists(path)) return JsonConvert.DeserializeObject<PanelState>(File.ReadAllText(path)) ?? new PanelState();
            }
            catch (JsonException) { }
            catch (IOException) { }
            return new PanelState();
        }

        public void Save(string folder, string root = null)
        {
            var path = PathFor(folder, root ?? DefaultRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonConvert.SerializeObject(this));
        }

        /// <summary>Applies custom names and hides archived conversations.</summary>
        public IEnumerable<SessionSummary> Decorate(IEnumerable<SessionSummary> sessions) =>
            sessions.Where(s => !Archived.Contains(s.Id)).Select(s => new SessionSummary
            {
                Id = s.Id,
                Title = Names.TryGetValue(s.Id, out var name) ? name : s.Title,
                LastWriteUtc = s.LastWriteUtc,
            });
    }
}
