using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// What does not need Visual Studio in "Go to All" (Ctrl+T) and in the solution map: matching names like
    /// Visual Studio does (CamelCase initials, prefixes, fragments) and the tree of source folders.
    /// </summary>
    public static class CodeSearch
    {
        /// <summary>Folders that hold build output or tools, never source.</summary>
        public static readonly HashSet<string> SkippedFolders = new HashSet<string>(
            new[] { ".git", ".vs", "bin", "obj", "node_modules", "packages", ".idea", "TestResults", "artifacts", ".claude", "CMakeFiles" }, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> SourceExtensions = new HashSet<string>(
            new[] { ".cs", ".vb", ".fs", ".xaml", ".razor", ".cshtml", ".vbhtml", ".aspx", ".ascx", ".cpp", ".c", ".h", ".hpp", ".ts", ".tsx", ".js", ".jsx",
                    ".css", ".scss", ".html", ".sql", ".json", ".xml", ".config", ".resx", ".py", ".ps1", ".proto", ".md", ".csproj", ".vbproj", ".props", ".targets", ".sln", ".slnx" },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// How well a name matches a query, as Ctrl+T does: 0 is no match. Exact name, then prefix, CamelCase
        /// initials (CuSe matches CustomerService), and fragment anywhere.
        /// </summary>
        public static int Score(string name, string query)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrWhiteSpace(query)) return 0;
            query = query.Trim();
            var bare = Path.GetFileNameWithoutExtension(name);
            if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase) || string.Equals(bare, query, StringComparison.OrdinalIgnoreCase)) return 100;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 80;
            if (CamelCase(bare, query)) return 70;
            if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return 50;
            // Several words in any order: "customer service" finds CustomerService.cs
            var words = query.Split(new[] { ' ', '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 1 && words.All(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) return 40;
            return 0;
        }

        /// <summary>Each humped part of the query starts a word of the name in order: "CuSe" or "CS" for CustomerService.</summary>
        public static bool CamelCase(string name, string query)
        {
            var parts = Humps(query);
            if (parts.Count == 0) return false;
            var words = Humps(name);
            var w = 0;
            foreach (var part in parts)
            {
                while (w < words.Count && !words[w].StartsWith(part, StringComparison.OrdinalIgnoreCase)) w++;
                if (w == words.Count) return false;
                w++;
            }
            return true;
        }

        private static List<string> Humps(string text)
        {
            var result = new List<string>();
            var current = new StringBuilder();
            foreach (var c in text)
            {
                if (!char.IsLetterOrDigit(c))
                {
                    if (current.Length > 0) result.Add(current.ToString());
                    current.Clear();
                    continue;
                }
                if (char.IsUpper(c) && current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                current.Append(c);
            }
            if (current.Length > 0) result.Add(current.ToString());
            return result;
        }

        /// <summary>Files under root whose name matches the query, best first, skipping build folders.</summary>
        public static List<(string Path, int Score)> Files(string root, string query, int max = 30)
        {
            var found = new List<(string, int)>();
            if (string.IsNullOrWhiteSpace(query) || !Directory.Exists(root)) return found;
            var pending = new Stack<string>();
            pending.Push(root);
            var visited = 0;
            while (pending.Count > 0 && visited++ < 30000)
            {
                var folder = pending.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder))
                    {
                        var score = Score(Path.GetFileName(file), query);
                        if (score > 0) found.Add((file, score));
                    }
                    foreach (var child in Directory.EnumerateDirectories(folder))
                        if (!SkippedFolders.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { }
            }
            return found.OrderByDescending(f => f.Item2).ThenBy(f => f.Item1.Length).Take(max).ToList();
        }

        /// <summary>
        /// The source folders under root as an indented tree with the number of source files of each, skipping
        /// build folders: what the model needs to know where things are without exploring.
        /// </summary>
        public static string Tree(string root, int maxDepth = 4, int maxLines = 250)
        {
            if (!Directory.Exists(root)) return "";
            var lines = new List<string>();
            var truncated = false;

            int Count(string folder)
            {
                try { return Directory.EnumerateFiles(folder).Count(f => SourceExtensions.Contains(Path.GetExtension(f))); }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { return 0; }
            }

            bool HasSource(string folder, int depth)
            {
                if (Count(folder) > 0) return true;
                if (depth <= 0) return false;
                try
                {
                    return Directory.EnumerateDirectories(folder).Where(c => !SkippedFolders.Contains(Path.GetFileName(c)))
                        .Any(c => HasSource(c, depth - 1));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { return false; }
            }

            void Walk(string folder, int depth)
            {
                string[] children;
                try { children = Directory.GetDirectories(folder).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToArray(); }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { return; }
                foreach (var child in children)
                {
                    var name = Path.GetFileName(child);
                    if (SkippedFolders.Contains(name) || name.StartsWith(".", StringComparison.Ordinal)) continue;
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0 || !HasSource(child, 3)) continue;
                    if (lines.Count >= maxLines) { truncated = true; return; }
                    var count = Count(child);
                    var project = SafeFiles(child, "*.*proj").Select(Path.GetFileName).FirstOrDefault();
                    lines.Add(new string(' ', depth * 2) + name + "\\" + (count > 0 ? $" ({count} files)" : "") + (project != null ? " [project " + project + "]" : ""));
                    if (depth + 1 < maxDepth) Walk(child, depth + 1);
                }
            }

            var rootCount = Count(root);
            lines.Add(".\\" + (rootCount > 0 ? $" ({rootCount} files)" : ""));
            Walk(root, 1);
            if (truncated) lines.Add("  … (more folders: use LS or Glob)");
            return string.Join("\n", lines);
        }

        private static IEnumerable<string> SafeFiles(string folder, string pattern)
        {
            try { return Directory.EnumerateFiles(folder, pattern).ToList(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { return Enumerable.Empty<string>(); }
        }
    }
}
