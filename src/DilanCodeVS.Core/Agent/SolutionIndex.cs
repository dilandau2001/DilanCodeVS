using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// The files of the solution as Solution Explorer knows them: read from the project files, so they are found
    /// also when the code is outside the solution folder (CMake and makefiles generate the solution in a build
    /// folder such as buildDebug and the projects point to the sources next to it).
    /// </summary>
    public sealed class SolutionIndex
    {
        private static readonly HashSet<string> ItemTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ClCompile", "ClInclude", "None", "Text", "CustomBuild", "ResourceCompile", "Midl", "Image", "Natvis", "MASM",
            "Compile", "Content", "EmbeddedResource", "Page", "ApplicationDefinition", "Resource", "TypeScriptCompile",
        };

        /// <summary>C and C++ files: Roslyn knows nothing of them, so their declarations are found by their text.</summary>
        public static readonly HashSet<string> NativeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".h", ".hh", ".hpp", ".hxx", ".h++", ".inl", ".ipp", ".c", ".cc", ".cpp", ".cxx", ".c++", ".ixx", ".cppm",
        };

        public SolutionIndex(string solutionFolder, IEnumerable<string> projects, IEnumerable<string> extraFiles = null)
        {
            SolutionFolder = solutionFolder?.TrimEnd('\\');
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projectFolders = new List<string>();
            foreach (var project in (projects ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(project)) continue;
                Projects.Add(project);
                files.Add(project);
                var folder = Path.GetDirectoryName(project);
                projectFolders.Add(folder);
                foreach (var file in ItemsOf(project)) files.Add(file);
            }
            foreach (var file in extraFiles ?? Enumerable.Empty<string>())
                if (!string.IsNullOrEmpty(file) && File.Exists(file)) files.Add(Path.GetFullPath(file));
            Files = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            // SDK-style projects list no files: their folder holds them.
            Roots = SourceRoots(Files.Select(Path.GetDirectoryName).Concat(projectFolders), SolutionFolder);
        }

        public string SolutionFolder { get; }
        public List<string> Projects { get; } = new List<string>();
        /// <summary>Every file of the solution that exists, full paths.</summary>
        public IReadOnlyList<string> Files { get; }
        /// <summary>Folders with the solution's files outside the solution folder (the solution folder itself is not included).</summary>
        public IReadOnlyList<string> Roots { get; }

        /// <summary>The items with a file of an MSBuild project (vcxproj, csproj...), resolved to full paths; wildcards are left out.</summary>
        public static IEnumerable<string> ItemsOf(string project)
        {
            XDocument document;
            try { document = XDocument.Load(project); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException) { yield break; }
            var folder = Path.GetDirectoryName(project);
            foreach (var item in document.Descendants().Where(e => ItemTypes.Contains(e.Name.LocalName)))
            {
                var include = (string)item.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include)) continue;
                foreach (var part in include.Split(';'))
                {
                    var value = part.Trim();
                    if (value.Length == 0 || value.IndexOfAny(new[] { '*', '?', '$', '%', '@' }) >= 0) continue;
                    string full;
                    try { full = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(folder, value)); }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { continue; }
                    if (File.Exists(full)) yield return full;
                }
            }
        }

        /// <summary>
        /// The fewest folders that hold the given folders, outside the solution folder: a folder inside another is left
        /// out, and when there are many they are grouped under their parents (never a drive root).
        /// </summary>
        public static IReadOnlyList<string> SourceRoots(IEnumerable<string> folders, string solutionFolder, int max = 12)
        {
            var inside = string.IsNullOrEmpty(solutionFolder) ? null : solutionFolder.TrimEnd('\\') + "\\";
            var set = folders.Where(f => !string.IsNullOrEmpty(f)).Select(f => f.TrimEnd('\\'))
                .Where(f => inside == null || !(f + "\\").StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                .Where(f => !f.Split('\\').Any(CodeSearch.SkippedFolders.Contains))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            List<string> Minimal(IEnumerable<string> list)
            {
                var kept = new List<string>();
                foreach (var folder in list.OrderBy(f => f.Length))
                    if (!kept.Any(k => (folder + "\\").StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase))) kept.Add(folder);
                return kept;
            }
            var roots = Minimal(set);
            while (roots.Count > max)
            {
                var parents = roots.Select(r => Path.GetDirectoryName(r) is string p && Path.GetPathRoot(p)?.TrimEnd('\\') != p.TrimEnd('\\') ? p : r).ToList();
                var next = Minimal(parents);
                if (next.Count == roots.Count) break;
                roots = next;
            }
            return roots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Files of the solution with this file name (or ending with this relative path), the most similar path first.</summary>
        public List<string> ByName(string requested)
        {
            var wanted = (requested ?? "").Trim().Trim('"').Replace('/', '\\');
            var name = Path.GetFileName(wanted);
            if (string.IsNullOrEmpty(name)) return new List<string>();
            return Files.Where(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => CommonSuffix(f.ToLowerInvariant(), wanted.ToLowerInvariant())).ThenBy(f => f.Length).ToList();
        }

        /// <summary>Files of the solution whose path matches a glob (relative to the folder of the file's root, or by name).</summary>
        public List<string> Matching(Regex glob, IEnumerable<string> roots)
        {
            var all = roots.Where(r => !string.IsNullOrEmpty(r)).Select(r => r.TrimEnd('\\') + "\\").ToList();
            return Files.Where(f =>
            {
                if (glob.IsMatch(Path.GetFileName(f))) return true;
                var root = all.FirstOrDefault(r => f.StartsWith(r, StringComparison.OrdinalIgnoreCase));
                return root != null && glob.IsMatch(f.Substring(root.Length).Replace('\\', '/'));
            }).ToList();
        }

        /// <summary>Files of the solution whose name matches like Ctrl+T (exact, prefix, CamelCase, fragment), best first.</summary>
        public List<(string Path, int Score)> FilesLike(string query, int max = 30) =>
            Files.Select(f => (f, CodeSearch.Score(Path.GetFileNameWithoutExtension(f), query) is var s && s > 0 ? s : CodeSearch.Score(Path.GetFileName(f), query)))
                .Where(x => x.Item2 > 0).OrderByDescending(x => x.Item2).ThenBy(x => x.f.Length).Take(max).ToList();

        // A declaration of a C/C++ name: a type, a namespace, a macro, a function or method (with its class), or a Google Test.
        private static readonly Regex TypeDeclaration = new Regex(@"^\s*(?:template\s*<[^>]*>\s*)?(?:typedef\s+)?(class|struct|union|enum(?:\s+class)?|namespace)\s+(?:\w+\s+)*?(?<name>[A-Za-z_]\w*)\s*(?:final\s*)?(?:[:{;]|$)", RegexOptions.Compiled);
        private static readonly Regex Macro = new Regex(@"^\s*#\s*define\s+(?<name>[A-Za-z_]\w*)", RegexOptions.Compiled);
        private static readonly Regex Function = new Regex(@"^\s*(?!return\b|if\b|while\b|for\b|switch\b|else\b|delete\b|new\b)(?:[\w:<>,\*&~\s]+?\s+[\*&]*)?(?<name>(?:[A-Za-z_]\w*::)*~?[A-Za-z_]\w*)\s*\([^;]*$", RegexOptions.Compiled);
        private static readonly Regex GoogleTest = new Regex(@"^\s*(?:TYPED_)?TEST(?:_F|_P)?\s*\(\s*(?<suite>\w+)\s*,\s*(?<name>\w+)\s*\)", RegexOptions.Compiled);

        /// <summary>
        /// Declarations in the C/C++ files of the solution whose name matches the query (Roslyn does not see them):
        /// kind, name and file:line, best first.
        /// </summary>
        public List<(int Score, string Kind, string Name, string File, int Line)> NativeSymbols(string query, int max = 30, System.Threading.CancellationToken ct = default)
        {
            var found = new List<(int, string, string, string, int)>();
            var name = query.Contains("::") ? query.Substring(query.LastIndexOf("::", StringComparison.Ordinal) + 2) : query.Contains('.') ? query.Substring(query.LastIndexOf('.') + 1) : query;
            // CamelCase initials ("CuSe") are not in the text: every declaration is then checked.
            var camel = name.Count(char.IsUpper) >= 2 && name.Length <= 6;
            foreach (var file in Files.Where(f => NativeExtensions.Contains(Path.GetExtension(f))))
            {
                ct.ThrowIfCancellationRequested();
                string[] lines;
                try
                {
                    if (new FileInfo(file).Length > 3_000_000) continue;
                    lines = File.ReadAllLines(file);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { continue; }
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (!camel && line.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string kind = null, symbol = null;
                    Match m;
                    if ((m = GoogleTest.Match(line)).Success) { kind = "test"; symbol = m.Groups["suite"].Value + "." + m.Groups["name"].Value; }
                    else if ((m = TypeDeclaration.Match(line)).Success) { kind = m.Groups[1].Value.Split(' ')[0]; symbol = m.Groups["name"].Value; }
                    else if ((m = Macro.Match(line)).Success) { kind = "macro"; symbol = m.Groups["name"].Value; }
                    else if ((m = Function.Match(line)).Success && !line.TrimStart().StartsWith("//", StringComparison.Ordinal)) { kind = "function"; symbol = m.Groups["name"].Value; }
                    if (symbol == null) continue;
                    var shortName = symbol.Contains("::") ? symbol.Substring(symbol.LastIndexOf("::", StringComparison.Ordinal) + 2) : symbol.Contains('.') ? symbol.Substring(symbol.LastIndexOf('.') + 1) : symbol;
                    var score = Math.Max(CodeSearch.Score(shortName, name), kind == "test" ? CodeSearch.Score(symbol, query) : 0);
                    if (score == 0) continue;
                    if (query.Contains("::") && symbol.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 && !kind.Equals("test")) continue;
                    // A declaration in a header and its definition: the definition (with a body) a little first.
                    found.Add((score + (kind == "function" && file.EndsWith("h", StringComparison.OrdinalIgnoreCase) ? 0 : 1), kind, symbol, file, i + 1));
                }
            }
            return found.OrderByDescending(f => f.Item1).ThenBy(f => f.Item3.Length).Take(max).ToList();
        }

        private static int CommonSuffix(string a, string b)
        {
            var n = 0;
            while (n < a.Length && n < b.Length && a[a.Length - 1 - n] == b[b.Length - 1 - n]) n++;
            return n;
        }
    }
}
