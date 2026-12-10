using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Tools of the built-in agent, with the names and inputs of Claude Code so the panel (permission cards,
    /// diffs, review marks, change summary) treats them the same way.
    /// </summary>
    public static class BuiltinTools
    {
        private const int MaxOutput = 30000;
        private static readonly HashSet<string> SkippedFolders = new HashSet<string>(
            new[] { ".git", ".vs", "bin", "obj", "node_modules", "packages", ".idea", "TestResults", "CMakeFiles" }, StringComparer.OrdinalIgnoreCase);

        /// <summary>Shown to the user next to the change (💡), to decide whether to keep it or undo it.</summary>
        private const string ReasonParameter =
            "reason:string:For the user, one or two sentences: what causes the problem and why this change fixes it (for example, whether the code or the test was wrong and how you know), or what the change is for!";

        public static IReadOnlyList<AgentTool> All() => new[]
        {
            new AgentTool("Read",
                "Read a text file. Returns its lines numbered from 1 (cat -n format). A file that fits is returned whole (offset and limit then only say where to look), a bigger one as many lines around offset as fit: read a file once, not in small parts. Read a file before editing it.",
                ToolKind.Read, AgentTool.SchemaOf("file_path:string:Absolute or solution-relative path!", "offset:integer", "limit:integer"), ReadAsync),
            new AgentTool("LS",
                "List a folder: its subfolders (ending in \\) and files with their size. Skips bin, obj, .git, .vs and similar build folders. path: absolute or solution-relative (default: the solution folder). Use it instead of PowerShell dir/Get-ChildItem.",
                ToolKind.Read, AgentTool.SchemaOf("path:string"), ListAsync),
            new AgentTool("Glob",
                "Find files by name pattern, such as **/*.cs or src/**/Program.cs. Returns paths, newest first. Skips bin, obj, .git and similar folders.",
                ToolKind.Read, AgentTool.SchemaOf("pattern:string!", "path:string:Folder to search (default: the solution folder)"), GlobAsync),
            new AgentTool("Grep",
                "Search file contents with a .NET regular expression. output_mode: files_with_matches (default), content (matching lines with numbers) or count. glob filters files (for example *.cs). -i ignores case.",
                ToolKind.Read, AgentTool.SchemaOf("pattern:string!", "path:string", "glob:string", "output_mode:string", "-i:boolean", "head_limit:integer"), GrepAsync),
            new AgentTool("Edit",
                "Replace old_string with new_string in a file. old_string must appear exactly once (include enough surrounding lines) unless replace_all is true. Read the file first.",
                ToolKind.Edit, AgentTool.SchemaOf("file_path:string!", "old_string:string!", "new_string:string!", "replace_all:boolean", ReasonParameter), EditAsync),
            new AgentTool("MultiEdit",
                "Several Edit replacements in one file, applied in order. edits is a list of {old_string, new_string, replace_all}.",
                ToolKind.Edit, AgentTool.SchemaOf("file_path:string!", "edits:array!", ReasonParameter), EditAsync),
            new AgentTool("Write",
                "Create a file or replace all its contents. For an existing file, Read it first and prefer Edit for small changes.",
                ToolKind.Edit, AgentTool.SchemaOf("file_path:string!", "content:string!", ReasonParameter), WriteAsync),
            new AgentTool("PowerShell",
                "Run a Windows PowerShell command in the solution folder and return its output and exit code. Use it for git, dotnet, file operations and scripts. timeout in milliseconds (default 120000, at most 600000). " +
                "run_in_background starts a long command (a server, a watcher) and returns at once; read its output with TaskOutput and stop it with TaskStop.",
                ToolKind.Execute, AgentTool.SchemaOf("command:string!", "description:string", "timeout:integer", "run_in_background:boolean"), PowerShellAsync),
            new AgentTool("TodoWrite",
                "Keep a to-do list for multi-step work. todos is the whole list: {content, status (pending, in_progress, completed)}.",
                ToolKind.Read, AgentTool.SchemaOf("todos:array!"), (input, context, ct) =>
                {
                    context.Todos = input["todos"] as JArray ?? new JArray();
                    return Task.FromResult(new ToolResult("To-do list updated."));
                }),
        };

        /// <summary>The Visual Studio tools (build, tests, debugger, Roslyn...) as tools of the built-in agent.</summary>
        public static IEnumerable<AgentTool> FromIde(IdeServer server)
        {
            foreach (var definition in server.AgentToolDefinitions())
            {
                var name = (string)definition["name"];
                var readOnly = (bool?)definition["readOnly"] == true;
                yield return new AgentTool($"mcp__{ClaudeSession.McpServerName}__{name}", (string)definition["description"],
                    readOnly ? ToolKind.Read : ToolKind.Execute, (JObject)definition["inputSchema"],
                    async (input, context, ct) =>
                    {
                        // A file given relative or in the wrong folder: the file of the solution with that name, as Read does.
                        var note = RepairFilePath(input, context);
                        var result = await server.CallAsync(name, input, ct).ConfigureAwait(false);
                        var text = string.Join("\n", (result["content"] as JArray ?? new JArray()).Select(c => (string)c["text"]));
                        return new ToolResult(note + Shorten(text), (bool?)result["isError"] == true);
                    });
            }
        }

        /// <summary>
        /// The filePath of a Visual Studio tool that does not exist as given (relative to the solution folder, or in
        /// another folder): replaced by the one file of the solution it means, with a note; left as it is otherwise.
        /// </summary>
        public static string RepairFilePath(JObject input, ToolContext context)
        {
            if (input == null || context == null) return "";
            foreach (var key in new[] { "filePath", "file_path" })
            {
                var value = (string)input[key];
                if (string.IsNullOrWhiteSpace(value)) continue;
                string full;
                try { full = Resolve(context, value); }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { continue; }
                if (File.Exists(full))
                {
                    var source = SolutionFileFor(context, value, full);
                    input[key] = source ?? full;
                    if (source != null) return CopyNote(full, source);
                    continue;
                }
                var candidates = context.SolutionOrNull()?.ByName(value) ?? new List<string>();
                if (candidates.Count == 0) candidates = FindByName(context, value);
                var chosen = Unique(candidates, value);
                if (chosen == null) continue;
                input[key] = chosen;
                return $"(Not found where asked; used {chosen})\n";
            }
            return "";
        }

        // ---------- paths ----------

        /// <summary>
        /// A relative path that exists in the working folder (a CMake build folder, say) as a file that is not part of the
        /// solution, while the solution has a file with that same relative path elsewhere: the solution's file is meant. A copy
        /// in a build folder is not the source, and reading or editing it misleads. Null when the file found is the right one.
        /// </summary>
        public static string SolutionFileFor(ToolContext context, string requested, string existing)
        {
            var wanted = (requested ?? "").Trim().Trim('"').Replace('/', '\\');
            if (wanted.Length == 0 || Path.IsPathRooted(wanted)) return null;
            var solution = context?.SolutionOrNull();
            if (solution == null || solution.Files.Any(f => string.Equals(f, existing, StringComparison.OrdinalIgnoreCase))) return null;
            var tail = "\\" + wanted.TrimStart('.', '\\');
            var matches = solution.ByName(wanted).Where(f => f.EndsWith(tail, StringComparison.OrdinalIgnoreCase)
                                                             && !string.Equals(f, existing, StringComparison.OrdinalIgnoreCase)).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static string CopyNote(string copy, string source) =>
            $"({copy} is not a file of the solution (a copy in the working folder); this is the solution's file {source}. Use full paths.)\n";

        public static string Resolve(ToolContext context, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required.");
            path = path.Trim().Trim('"');
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(context.WorkingDirectory, path));
        }

        /// <summary>
        /// The file an Edit, MultiEdit or Write of this path changes, found as Edit finds it (relative to the working
        /// folder, the solution's file rather than a copy in the build folder, or the only file of that name); null if none.
        /// For the permission card: its diff and its link to the code. <paramref name="creates"/>: a Write, which takes the path as it is.
        /// </summary>
        public static string FileToEdit(ToolContext context, string requested, bool creates = false)
        {
            try
            {
                var path = Resolve(context, requested);
                // Write writes where it is told (a new file there, not another file of that name).
                if (creates) return path;
                if (File.Exists(path)) return SolutionFileFor(context, requested, path) ?? path;
                var candidates = context.SolutionOrNull()?.ByName(requested) ?? new List<string>();
                if (candidates.Count == 0) candidates = FindByName(context, requested);
                return Unique(candidates, requested) ?? path;
            }
            catch (Exception) { return null; }
        }

        private static void CheckSecret(ToolContext context, string path)
        {
            if (context.ProtectSecrets && Safety.IsSecret(path))
                throw new UnauthorizedAccessException("This file may contain secrets and reading it is blocked (Settings > Protect secret files).");
        }

        // ---------- Read ----------

        private static Task<ToolResult> ReadAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var path = Resolve(context, (string)input["file_path"]);
            CheckSecret(context, path);
            if (Directory.Exists(path)) return Task.FromResult(ToolResult.Error("That is a folder. Use LS to list it."));
            string note = null;
            if (File.Exists(path) && SolutionFileFor(context, (string)input["file_path"], path) is string source)
            {
                note = CopyNote(path, source);
                path = source;
                CheckSecret(context, path);
            }
            else if (!File.Exists(path))
            {
                // Small models often get the folder wrong: look for the file by name before failing, first among the
                // files of the solution (Solution Explorer knows where they are), then in the folders.
                var requested = (string)input["file_path"];
                var candidates = context.SolutionOrNull()?.ByName(requested) ?? new List<string>();
                if (candidates.Count == 0) candidates = FindByName(context, requested);
                var chosen = Unique(candidates, requested);
                if (chosen == null)
                    return Task.FromResult(ToolResult.Error("File not found: " + path +
                        (candidates.Count > 1
                            ? "\nFiles with that name (read one of these paths):\n" + string.Join("\n", candidates.Take(20))
                            : "\nNo file with that name in the solution or in " + string.Join(", ", context.SearchRoots()) +
                              ". Find it with searchCode (part of the name) or Glob (\"**/*part*\").")));
                path = chosen;
                CheckSecret(context, path);
                note = $"(Not found where asked; this is {path})\n";
            }
            var lines = File.ReadAllLines(path);
            context.ReadFiles.Add(path);
            var offset = Math.Max(1, (int?)input["offset"] ?? 1);
            var limit = Math.Max(1, Math.Min((int?)input["limit"] ?? 2000, 5000));
            if (lines.Length == 0) return Task.FromResult(new ToolResult(note + "(empty file)"));
            var changed = File.GetLastWriteTimeUtc(path);
            if (context.WholeFiles.TryGetValue(path, out var seen) && seen == changed)
                note += "(You have the whole file from an earlier Read and it has not changed: these are the lines you asked for.)\n";
            else
            {
                var window = ReadWindow.Choose(lines, offset, limit, context.ReadBudget?.Invoke() ?? 0);
                if (window.Note != null) note += window.Note + "\n";
                offset = window.Offset;
                limit = window.Limit;
                if (offset == 1 && limit >= lines.Length) context.WholeFiles[path] = changed;
            }
            var text = new StringBuilder(note ?? "");
            for (var i = offset - 1; i < lines.Length && i < offset - 1 + limit; i++)
            {
                var line = lines[i].Length > 2000 ? lines[i].Substring(0, 2000) + "…" : lines[i];
                text.Append((i + 1).ToString().PadLeft(6)).Append('\t').Append(line).Append('\n');
            }
            if (offset - 1 + limit < lines.Length) text.Append($"… {lines.Length - (offset - 1 + limit)} more lines (use offset to read them)\n");
            return Task.FromResult(new ToolResult(text.ToString()));
        }

        /// <summary>
        /// The one candidate meant: the only one, or the only one whose path ends with the requested relative path
        /// ("src/math/Calc.h"). Null when there is none or it is ambiguous.
        /// </summary>
        public static string Unique(List<string> candidates, string requested)
        {
            if (candidates.Count == 1) return candidates[0];
            if (candidates.Count == 0) return null;
            var wanted = "\\" + (requested ?? "").Trim().Trim('"').Replace('/', '\\').TrimStart('.', '\\');
            var ending = candidates.Where(c => c.EndsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            return ending.Count == 1 && wanted.Count(ch => ch == '\\') > 1 ? ending[0] : null;
        }

        /// <summary>Files with the name of the given path under the search roots (working directory, added folders, the solution's source folders), skipping build folders.</summary>
        public static List<string> FindByName(ToolContext context, string requested)
        {
            var name = Path.GetFileName((requested ?? "").Trim().Trim('"').Replace('/', '\\'));
            var found = new List<string>();
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return found;
            var roots = context.SearchRoots();
            foreach (var root in roots)
            {
                var pending = new Stack<string>();
                pending.Push(root);
                var visited = 0;
                while (pending.Count > 0 && visited++ < 20000 && found.Count < 50)
                {
                    var folder = pending.Pop();
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(folder, name)) found.Add(file);
                        foreach (var child in Directory.EnumerateDirectories(folder))
                            if (!SkippedFolders.Contains(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { }
                }
            }
            // The one whose path looks most like the requested one first.
            var wanted = (requested ?? "").Replace('/', '\\').ToLowerInvariant();
            return found.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(f => CommonSuffix(f.ToLowerInvariant(), wanted)).ThenBy(f => f.Length).ToList();
        }

        private static int CommonSuffix(string a, string b)
        {
            var n = 0;
            while (n < a.Length && n < b.Length && a[a.Length - 1 - n] == b[b.Length - 1 - n]) n++;
            return n;
        }

        // ---------- LS ----------

        private static Task<ToolResult> ListAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var path = string.IsNullOrWhiteSpace((string)input["path"]) ? context.WorkingDirectory : Resolve(context, (string)input["path"]);
            if (File.Exists(path)) return Task.FromResult(ToolResult.Error("That is a file. Read it with Read."));
            string note = null;
            if (!Directory.Exists(path))
            {
                // The folder by its name in the search roots and among the folders of the solution's files.
                var folders = FoldersNamed(context, (string)input["path"]);
                var chosen = PickFolder(context, folders, (string)input["path"]);
                if (chosen == null)
                    return Task.FromResult(ToolResult.Error("Folder not found: " + path +
                        (folders.Count > 1 ? "\nFolders with that name:\n" + string.Join("\n", folders.Take(20))
                            : "\nThe solution's files are under: " + string.Join(", ", context.SearchRoots()) + ". List one of them, or use searchCode or Glob.")));
                note = $"(Not found where asked; this is {chosen})\n";
                path = chosen;
            }
            var text = new StringBuilder(note + path.TrimEnd('\\') + "\\\n");
            var skipped = new List<string>();
            foreach (var folder in Directory.EnumerateDirectories(path).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var folderName = Path.GetFileName(folder);
                if (SkippedFolders.Contains(folderName)) { skipped.Add(folderName); continue; }
                int count;
                try { count = Directory.EnumerateFileSystemEntries(folder).Take(1000).Count(); }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { count = -1; }
                text.Append("  ").Append(folderName).Append("\\").Append(count >= 0 ? $"  ({count}{(count == 1000 ? "+" : "")} entries)" : "  (no access)").Append('\n');
            }
            var files = Directory.EnumerateFiles(path).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var file in files.Take(500))
                text.Append("  ").Append(Path.GetFileName(file)).Append("  ").Append(Size(new FileInfo(file).Length)).Append('\n');
            if (files.Count > 500) text.Append($"  … {files.Count - 500} more files (use Glob)\n");
            if (skipped.Count > 0) text.Append($"(Skipped build and tool folders: {string.Join(", ", skipped)})\n");
            return Task.FromResult(new ToolResult(text.ToString()));
        }

        /// <summary>
        /// The folder meant among several with that name: the one, or the only one that holds source files of the
        /// solution (CMake mirrors the source folders in the build folder with only project files in them).
        /// </summary>
        public static string PickFolder(ToolContext context, List<string> folders, string requested)
        {
            var unique = Unique(folders, requested);
            if (unique != null || folders.Count < 2) return unique;
            var index = context.SolutionOrNull();
            if (index == null) return null;
            var sources = new HashSet<string>(index.Files.Where(f => !f.EndsWith("proj", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".filters", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetDirectoryName), StringComparer.OrdinalIgnoreCase);
            var withSources = folders.Where(f => sources.Any(s => (s + "\\").StartsWith(f.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
            return withSources.Count == 1 ? withSources[0] : null;
        }

        /// <summary>Folders with the last name of the given path: the folders of the solution's files, then the search roots (a few levels down).</summary>
        public static List<string> FoldersNamed(ToolContext context, string requested)
        {
            var name = Path.GetFileName((requested ?? "").Trim().Trim('"').Replace('/', '\\').TrimEnd('\\'));
            var found = new List<string>();
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return found;
            var index = context.SolutionOrNull();
            if (index != null)
                foreach (var folder in index.Files.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase))
                    for (var f = folder; !string.IsNullOrEmpty(f); f = Path.GetDirectoryName(f))
                        if (string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase)) { found.Add(f); break; }
            foreach (var root in context.SearchRoots())
            {
                var pending = new Queue<(string Folder, int Depth)>();
                pending.Enqueue((root, 0));
                var visited = 0;
                while (pending.Count > 0 && visited++ < 5000)
                {
                    var (folder, depth) = pending.Dequeue();
                    if (string.Equals(Path.GetFileName(folder), name, StringComparison.OrdinalIgnoreCase)) found.Add(folder);
                    if (depth >= 6) continue;
                    try
                    {
                        foreach (var child in Directory.EnumerateDirectories(folder))
                            if (!SkippedFolders.Contains(Path.GetFileName(child))) pending.Enqueue((child, depth + 1));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { }
                }
            }
            var wanted = (requested ?? "").Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
            return found.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(f => CommonSuffix(f.ToLowerInvariant(), wanted)).ThenBy(f => f.Length).ToList();
        }

        private static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? (bytes / 1024) + " KB" : (bytes / (1024 * 1024)) + " MB";

        // ---------- Glob ----------

        private static Task<ToolResult> GlobAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var (roots, note) = RootsFor(context, (string)input["path"]);
            var pattern = (string)input["pattern"];
            var matches = GlobIn(context, roots, GlobRegex(pattern), ct);
            // A folder part that does not exist ("src/Shop/**/*.cpp" where the files are elsewhere): the file part anywhere.
            var namePart = (pattern ?? "").Replace('\\', '/').Split('/').Last();
            if (matches.Count == 0 && (pattern ?? "").Replace('\\', '/').Contains("/") && namePart.Length > 0 && namePart != "**" && namePart != "*")
            {
                matches = GlobIn(context, roots, GlobRegex(namePart), ct);
                if (matches.Count > 0) note += $"(Nothing matched \"{pattern}\"; these match \"{namePart}\" in any folder)\n";
            }
            if (matches.Count == 0)
                return Task.FromResult(new ToolResult(note + "No files found in " + string.Join(", ", roots) +
                    ". The pattern matches paths relative to those folders (\"**/name*\" matches a name in any folder); searchCode finds files and code by part of the name."));
            return Task.FromResult(new ToolResult(note + string.Join("\n", matches)));
        }

        /// <summary>The files under the roots, and the solution's files, that match: newest first, at most 300.</summary>
        private static List<string> GlobIn(ToolContext context, List<string> roots, Regex regex, CancellationToken ct)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
                foreach (var file in Files(root, ct))
                    if (regex.IsMatch(Relative(root, file))) found.Add(file);
            var index = context.SolutionOrNull();
            if (index != null)
            {
                var all = roots.Select(r => r.TrimEnd('\\') + "\\").ToList();
                foreach (var file in index.Matching(regex, roots))
                    if (all.Count == 0 || all.Any(r => file.StartsWith(r, StringComparison.OrdinalIgnoreCase)) || roots.Count > 1) found.Add(file);
            }
            return found.Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc).Take(300).Select(f => f.FullName).ToList();
        }

        /// <summary>
        /// The folders to search: the given path, or every search root (working directory, the solution's source
        /// folders). A path that does not exist is looked up by name, or else every root is searched, with a note.
        /// </summary>
        private static (List<string> Roots, string Note) RootsFor(ToolContext context, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return (context.SearchRoots(), "");
            var full = Resolve(context, path);
            if (Directory.Exists(full)) return (new List<string> { full }, "");
            var named = PickFolder(context, FoldersNamed(context, path), path);
            if (named != null) return (new List<string> { named }, $"(Folder {full} does not exist; searched {named})\n");
            var roots = context.SearchRoots();
            return (roots, $"(Folder {full} does not exist; searched {string.Join(", ", roots)})\n");
        }

        /// <summary>** is any number of folders, * anything but a separator, ? one character. Without a folder part, matches the name anywhere.</summary>
        public static Regex GlobRegex(string pattern)
        {
            pattern = (pattern ?? "*").Replace('\\', '/').TrimStart('/');
            if (pattern.StartsWith("./")) pattern = pattern.Substring(2);
            if (!pattern.Contains("/")) pattern = "**/" + pattern;
            var regex = new StringBuilder("^");
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/') { i++; regex.Append("(.*/)?"); }
                    else regex.Append(".*");
                }
                else if (c == '*') regex.Append("[^/]*");
                else if (c == '?') regex.Append("[^/]");
                else if (c == '{')
                {
                    var end = pattern.IndexOf('}', i);
                    if (end < 0) { regex.Append("\\{"); continue; }
                    regex.Append("(" + string.Join("|", pattern.Substring(i + 1, end - i - 1).Split(',').Select(Regex.Escape)) + ")");
                    i = end;
                }
                else regex.Append(Regex.Escape(c.ToString()));
            }
            return new Regex(regex.Append("$").ToString(), RegexOptions.IgnoreCase);
        }

        private static string Relative(string root, string file) =>
            file.Substring(root.TrimEnd('\\', '/').Length).TrimStart('\\', '/').Replace('\\', '/');

        private static IEnumerable<string> Files(string root, CancellationToken ct)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            var count = 0;
            while (pending.Count > 0 && count < 50000)
            {
                ct.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                string[] files, folders;
                try
                {
                    files = Directory.GetFiles(directory);
                    folders = Directory.GetDirectories(directory);
                }
                catch (UnauthorizedAccessException) { continue; }
                catch (IOException) { continue; }
                foreach (var file in files)
                {
                    count++;
                    yield return file;
                }
                foreach (var folder in folders)
                    if (!SkippedFolders.Contains(Path.GetFileName(folder)) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(folder);
            }
        }

        // ---------- Grep ----------

        private static Task<ToolResult> GrepAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            Regex regex;
            try
            {
                regex = new Regex((string)input["pattern"] ?? "", (bool?)input["-i"] == true ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException ex) { return Task.FromResult(ToolResult.Error("Invalid regular expression: " + ex.Message)); }
            var mode = (string)input["output_mode"] ?? "files_with_matches";
            var limit = (int?)input["head_limit"] ?? 200;
            var filter = string.IsNullOrWhiteSpace((string)input["glob"]) ? null : GlobRegex((string)input["glob"]);
            var requested = (string)input["path"];
            var note = "";
            // (file, the folder its relative path for the glob filter starts from)
            IEnumerable<(string File, string Root)> files;
            var single = string.IsNullOrWhiteSpace(requested) ? null : Resolve(context, requested);
            if (single != null && !File.Exists(single) && !Directory.Exists(single) && Path.HasExtension(single))
            {
                // A file in the wrong folder: the file of the solution with that name.
                var candidates = context.SolutionOrNull()?.ByName(requested) ?? new List<string>();
                if (candidates.Count == 0) candidates = FindByName(context, requested);
                var chosen = Unique(candidates, requested);
                if (chosen == null)
                    return Task.FromResult(ToolResult.Error("Not found: " + single + (candidates.Count > 1 ? "\nFiles with that name:\n" + string.Join("\n", candidates.Take(20)) : "")));
                note = $"(Not found where asked; searched {chosen})\n";
                single = chosen;
            }
            if (single != null && File.Exists(single)) files = new[] { (single, Path.GetDirectoryName(single)) };
            else
            {
                var (roots, rootsNote) = RootsFor(context, requested);
                note += rootsNote;
                files = FilesWithSolution(context, roots, ct);
            }

            var output = new List<string>();
            foreach (var (file, root) in files)
            {
                if (output.Count >= limit) break;
                if (filter != null && !filter.IsMatch(Relative(root, file)) && !filter.IsMatch(Path.GetFileName(file))) continue;
                if (context.ProtectSecrets && Safety.IsSecret(file)) continue;
                string[] lines;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 2_000_000 || IsBinary(file)) continue;
                    lines = File.ReadAllLines(file);
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                var hits = 0;
                for (var i = 0; i < lines.Length; i++)
                {
                    bool match;
                    try { match = regex.IsMatch(lines[i]); }
                    catch (RegexMatchTimeoutException) { match = false; }
                    if (!match) continue;
                    hits++;
                    if (mode == "content" && output.Count < limit)
                        output.Add($"{file}:{i + 1}:{(lines[i].Length > 500 ? lines[i].Substring(0, 500) + "…" : lines[i])}");
                    if (mode == "files_with_matches") break;
                }
                if (hits == 0) continue;
                if (mode == "files_with_matches") output.Add(file);
                else if (mode == "count") output.Add($"{file}:{hits}");
            }
            return Task.FromResult(new ToolResult(note + (output.Count == 0
                ? "No matches" + (single != null && File.Exists(single) ? " in " + single : " in " + string.Join(", ", context.SearchRoots())) +
                  ". Try a shorter or case-insensitive pattern (-i), without glob, or searchCode for names."
                : Shorten(string.Join("\n", output)))));
        }

        /// <summary>The files under the roots and then the solution's files elsewhere, each once, with the folder its relative path starts from.</summary>
        private static IEnumerable<(string File, string Root)> FilesWithSolution(ToolContext context, List<string> roots, CancellationToken ct)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
                foreach (var file in Files(root, ct))
                    if (seen.Add(file)) yield return (file, root);
            // Only when searching everywhere: a given folder means that folder.
            if (roots.Count > 1 || roots.Count == 1 && string.Equals(roots[0].TrimEnd('\\'), context.WorkingDirectory?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                foreach (var file in context.SolutionOrNull()?.Files ?? new string[0])
                    if (seen.Add(file)) yield return (file, Path.GetDirectoryName(file));
        }

        private static bool IsBinary(string file)
        {
            var buffer = new byte[4096];
            using (var stream = File.OpenRead(file))
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                for (var i = 0; i < read; i++) if (buffer[i] == 0) return true;
            }
            return false;
        }

        // ---------- Edit, MultiEdit, Write ----------

        private static async Task<ToolResult> EditAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var path = Resolve(context, (string)input["file_path"]);
            string found = null;
            if (File.Exists(path) && SolutionFileFor(context, (string)input["file_path"], path) is string source)
            {
                CheckSecret(context, source);
                found = $" ({path} is a copy outside the solution; edited the solution's file {source})";
                path = source;
            }
            else if (!File.Exists(path))
            {
                // The folder wrong (relative to the build folder, say): the file of that name, as Read finds it.
                var requested = (string)input["file_path"];
                var candidates = context.SolutionOrNull()?.ByName(requested) ?? new List<string>();
                if (candidates.Count == 0) candidates = FindByName(context, requested);
                var chosen = Unique(candidates, requested);
                if (chosen == null)
                    return ToolResult.Error("File not found: " + path + (candidates.Count > 1
                        ? ". Files with that name (edit one of these paths):\n" + string.Join("\n", candidates.Take(20))
                        : ". Find it with Glob or searchCode; to create a new file use Write."));
                CheckSecret(context, chosen);
                path = chosen;
                found = $" (not found where asked; this is {path})";
            }
            // Without reading it first, the edit is still safe when old_string is found exactly (the model saw the
            // text, for example on screen in the IDE state); otherwise it has to read the file.
            var wasRead = context.ReadFiles.Contains(path);
            var original = File.ReadAllText(path);
            input = (JObject)input.DeepClone();
            var repaired = new List<string>();
            var edits = input["edits"] as JArray ?? new JArray(input);
            foreach (var edit in edits.OfType<JObject>())
            {
                var fix = EditRepair.Fix(original, (string)edit["old_string"], (string)edit["new_string"]);
                if (fix == null) continue;
                edit["old_string"] = fix.Value.Old;
                edit["new_string"] = fix.Value.New;
                repaired.Add(fix.Value.Note);
            }
            if (input["edits"] == null && edits.Count == 1) input = (JObject)edits[0];
            foreach (var edit in edits)
            {
                var old = (string)edit["old_string"] ?? "";
                if (old.Length == 0) return ToolResult.Error("old_string is empty. Use Write to replace the whole file.");
                if ((string)edit["new_string"] == old) return ToolResult.Error("old_string and new_string are the same.");
                if ((bool?)edit["replace_all"] != true && Occurrences(original, old) > 1)
                    return ToolResult.Error("old_string appears more than once. Include more surrounding lines to make it unique, or set replace_all.");
            }
            var normalized = (JObject)input.DeepClone();
            normalized["file_path"] = path;
            var preview = EditPreview.TryCreate(input["edits"] != null ? "MultiEdit" : "Edit", normalized);
            if (preview == null)
            {
                // Already applied (the model makes the same edit again after a result it did not trust): nothing to do.
                if (edits.OfType<JObject>().All(e => Occurrences(original, (string)e["old_string"] ?? "") == 0 && Occurrences(original, (string)e["new_string"] ?? "") > 0
                                                      && ((string)e["new_string"] ?? "").Trim().Length > 0))
                    return new ToolResult($"Already done: {path} already has new_string and no longer has old_string. Go on with the next step (build or run the test).");
                return ToolResult.Error(wasRead
                    ? "old_string was not found in the file. Read it again and copy the text exactly, including indentation."
                    : "old_string was not found in the file. Read the file first and copy the text exactly, including indentation.");
            }
            await WriteFileAsync(context, path, preview.Proposed).ConfigureAwait(false);
            context.ReadFiles.Add(path);
            var (added, removed) = LineDiff.Count(original, preview.Proposed);
            // Telling it what was repaired helps the model copy exactly next time.
            var repairNote = repaired.Count > 0 ? " Note: " + string.Join("; ", repaired.Distinct()) + "." : "";
            return new ToolResult($"Edited {path}{found} (+{added} -{removed}).{repairNote}");
        }

        private static int Occurrences(string text, string value)
        {
            if (text.IndexOf(value, StringComparison.Ordinal) < 0 && text.Contains("\r\n")) value = value.Replace("\r\n", "\n").Replace("\n", "\r\n");
            var count = 0;
            for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)) count++;
            return count;
        }

        private static async Task<ToolResult> WriteAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var path = Resolve(context, (string)input["file_path"]);
            var exists = File.Exists(path);
            if (exists && !context.ReadFiles.Contains(path)) return ToolResult.Error("The file exists: Read it before replacing it.");
            var content = (string)input["content"] ?? "";
            await WriteFileAsync(context, path, content).ConfigureAwait(false);
            return new ToolResult((exists ? "Replaced " : "Created ") + path + $" ({content.Split('\n').Length} lines).");
        }

        /// <summary>Keeps the byte order mark of the file, if it had one.</summary>
        public static async Task WriteFileAsync(ToolContext context, string path, string content)
        {
            if (context.BeforeWrite != null) await context.BeforeWrite(path).ConfigureAwait(false);
            var bom = false;
            if (File.Exists(path))
            {
                using (var stream = File.OpenRead(path))
                {
                    var head = new byte[3];
                    bom = stream.Read(head, 0, 3) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(bom));
            context.ReadFiles.Add(path);
        }

        // ---------- PowerShell ----------

        private static async Task<ToolResult> PowerShellAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var command = (string)input["command"];
            if (string.IsNullOrWhiteSpace(command)) return ToolResult.Error("command is empty.");
            var timeout = TimeSpan.FromMilliseconds(Math.Max(1000, Math.Min((int?)input["timeout"] ?? 120000, 600000)));
            if ((bool?)input["run_in_background"] == true) return await BackgroundAsync(command, (string)input["description"], context).ConfigureAwait(false);
            using (var process = Process.Start(PowerShellInfo(context)))
            {
                var output = new StringBuilder();
                DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.OutputDataReceived += collect;
                process.ErrorDataReceived += collect;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                // The script goes through stdin: no quoting problems and UTF-8 output.
                await process.StandardInput.WriteLineAsync("[Console]::OutputEncoding = [Text.Encoding]::UTF8; $ProgressPreference = 'SilentlyContinue'").ConfigureAwait(false);
                await process.StandardInput.WriteLineAsync(command).ConfigureAwait(false);
                process.StandardInput.Close();

                var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                process.EnableRaisingEvents = true;
                process.Exited += (s, e) => exited.TrySetResult(true);
                if (process.HasExited) exited.TrySetResult(true);
                var finished = await Task.WhenAny(exited.Task, Task.Delay(timeout, ct)).ConfigureAwait(false) == exited.Task;
                if (!finished)
                {
                    Kill(process);
                    ct.ThrowIfCancellationRequested();
                    lock (output) return ToolResult.Error($"The command did not finish in {timeout.TotalSeconds:0} s and was stopped.\n{Shorten(output.ToString())}");
                }
                process.WaitForExit(); // flushes the asynchronous readers
                string text;
                lock (output) text = output.ToString().TrimEnd();
                var code = process.ExitCode;
                return new ToolResult(Shorten(text.Length == 0 ? "(no output)" : text) + (code != 0 ? $"\nExit code {code}" : ""), code != 0);
            }
        }

        private static ProcessStartInfo PowerShellInfo(ToolContext context)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command -")
            {
                WorkingDirectory = context.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            return info;
        }

        /// <summary>Starts the command and returns at once; TaskOutput reads what it prints.</summary>
        private static async Task<ToolResult> BackgroundAsync(string command, string description, ToolContext context)
        {
            var process = Process.Start(PowerShellInfo(context));
            var task = new BackgroundTask
            {
                Id = "b" + Guid.NewGuid().ToString("N").Substring(0, 7),
                Type = "local_bash",
                Description = string.IsNullOrWhiteSpace(description) ? command.Split('\n')[0].Trim() : description,
            };
            task.Cancel = () => Kill(process);
            DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) task.Append(e.Data + "\n"); };
            process.OutputDataReceived += collect;
            process.ErrorDataReceived += collect;
            process.EnableRaisingEvents = true;
            process.Exited += (s, e) =>
            {
                process.WaitForExit();
                var code = process.ExitCode;
                if (code != 0) task.Append($"Exit code {code}\n");
                task.Finish(code == 0 ? "completed" : "failed");
                context.TaskChanged?.Invoke(task, "task_notification");
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            context.Background[task.Id] = task;
            context.TaskChanged?.Invoke(task, "task_started");
            await process.StandardInput.WriteLineAsync("[Console]::OutputEncoding = [Text.Encoding]::UTF8; $ProgressPreference = 'SilentlyContinue'").ConfigureAwait(false);
            await process.StandardInput.WriteLineAsync(command).ConfigureAwait(false);
            process.StandardInput.Close();
            return new ToolResult($"Command running in the background with ID {task.Id}. Read its output with TaskOutput and stop it with TaskStop.");
        }

        private static void Kill(Process process)
        {
            try
            {
                if (process.HasExited) return;
                using (var kill = Process.Start(new ProcessStartInfo("taskkill.exe", "/t /f /pid " + process.Id) { CreateNoWindow = true, UseShellExecute = false }))
                    kill?.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
        }

        /// <summary>Keeps the start and the end of a long output.</summary>
        public static string Shorten(string text)
        {
            if (text == null || text.Length <= MaxOutput) return text;
            var half = MaxOutput / 2;
            return text.Substring(0, half) + $"\n… [{text.Length - MaxOutput} characters omitted] …\n" + text.Substring(text.Length - half);
        }
    }
}
