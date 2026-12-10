using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>A frame of a stack trace that points to a source file.</summary>
    public sealed class SourceFrame
    {
        public string Method { get; set; }
        public string File { get; set; }
        public int Line { get; set; }
        /// <summary>Under the solution folder and present on disk.</summary>
        public bool InSolution { get; set; }
    }

    /// <summary>The changes of the current branch: since it left the base branch, plus what is not committed.</summary>
    public sealed class BranchDiff
    {
        public string Base { get; set; }
        public string MergeBase { get; set; }
        public List<string> Commits { get; } = new List<string>();
        /// <summary>Changed files (full paths) with the changed line ranges in the current text (start, count; count 0 is a deletion before start).</summary>
        public Dictionary<string, List<(int Start, int Count)>> Files { get; } = new Dictionary<string, List<(int, int)>>(StringComparer.OrdinalIgnoreCase);
        public List<string> Untracked { get; } = new List<string>();
        public Dictionary<string, (int Added, int Removed)> Stats { get; } = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The commits of the branch ("abc1234 subject", newest first) that changed each file.</summary>
        public Dictionary<string, List<string>> FileCommits { get; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public string Root { get; set; }
        /// <summary>The current branch (HEAD when detached).</summary>
        public string Branch { get; set; }
        /// <summary>The tracked files with changes not committed yet: "staged", "not staged" or "staged and not staged".</summary>
        public Dictionary<string, string> Local { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The line ranges (current text) not committed yet, staged or not: git diff HEAD.</summary>
        public Dictionary<string, List<(int Start, int Count)>> LocalLines { get; } = new Dictionary<string, List<(int, int)>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Whether a change of a file (or of a line, when given) is not committed yet, for the model: " [not committed yet: staged]",
        /// " [new file, not in git yet]", " [the file also has changes not committed yet (not staged)]" or "".
        /// </summary>
        public string LocalNote(string file, int? line = null)
        {
            if (Untracked.Any(u => string.Equals(u, file, StringComparison.OrdinalIgnoreCase))) return " [new file, not in git yet]";
            if (!Local.TryGetValue(file, out var state)) return "";
            if (line == null || (LocalLines.TryGetValue(file, out var ranges) && ranges.Any(r => line >= r.Start - 3 && line < r.Start + Math.Max(1, r.Count) + 3)))
                return " [not committed yet: " + state + "]";
            return " [the file also has changes not committed yet (" + state + ")]";
        }

        /// <summary>Whether a line (1-based) of a file was changed in the branch: "changed", "near" (within 3 lines), "file" (elsewhere in the file) or null.</summary>
        public string Touches(string file, int line)
        {
            if (Untracked.Any(u => string.Equals(u, file, StringComparison.OrdinalIgnoreCase))) return "changed";
            if (!Files.TryGetValue(file, out var ranges)) return null;
            if (ranges.Any(r => line >= r.Start && line < r.Start + Math.Max(1, r.Count))) return "changed";
            if (ranges.Any(r => line >= r.Start - 3 && line < r.Start + Math.Max(1, r.Count) + 3)) return "near";
            return "file";
        }
    }

    /// <summary>
    /// What helps to investigate a failing test without Visual Studio: where the stack trace points in the code
    /// and which of those places the current branch changed.
    /// </summary>
    public static class TestInvestigation
    {
        // "at Ns.Type.Method() in C:\src\File.cs:line 42" in any language ("en … en …:línea 42").
        private static readonly Regex Frame = new Regex(
            @"^\s*\S+\s+(?<method>.+?)\s+\S+\s+(?<file>(?:[A-Za-z]:[\\/]|\\\\|/)[^:*?""<>|\r\n]+?\.\w{1,6}):\s*\S*?\s*(?<line>\d+)\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

        /// <summary>
        /// The frames of a stack trace with a file. A frame is in the solution when its file exists under one of the
        /// roots: the solution folder, and also the repository and the source folders when the solution is generated
        /// elsewhere (CMake in buildDebug, makefiles).
        /// </summary>
        public static List<SourceFrame> SourceFrames(string text, params string[] roots)
        {
            var frames = new List<SourceFrame>();
            if (string.IsNullOrEmpty(text)) return frames;
            var prefixes = (roots ?? new string[0]).Where(r => !string.IsNullOrEmpty(r)).Select(r => r.TrimEnd('\\', '/').Replace('/', '\\') + "\\").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (Match match in Frame.Matches(text.Replace("\r\n", "\n")))
            {
                var file = match.Groups["file"].Value.Trim().Replace('/', '\\');
                frames.Add(new SourceFrame
                {
                    Method = match.Groups["method"].Value.Trim(),
                    File = file,
                    Line = int.Parse(match.Groups["line"].Value),
                    InSolution = prefixes.Any(p => file.StartsWith(p, StringComparison.OrdinalIgnoreCase)) && File.Exists(file),
                });
            }
            return frames;
        }

        // ---------- git ----------

        /// <summary>Runs git in a folder; null if git is missing or fails.</summary>
        public static string Git(string folder, params string[] args)
        {
            try
            {
                // Names as they are, not quoted with escapes ("Caf\303\251.cs"), whatever the user's configuration says.
                var info = new ProcessStartInfo("git", "-c core.quotepath=false " + string.Join(" ", args.Select(a => a.Contains(" ") ? "\"" + a + "\"" : a)))
                {
                    WorkingDirectory = folder,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var process = Process.Start(info))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(30000)) { try { process.Kill(); } catch (InvalidOperationException) { } return null; }
                    return process.ExitCode == 0 ? output.Result : null;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is IOException) { return null; }
        }

        /// <summary>
        /// The changes of the branch against baseRef (by default the first of origin/main, origin/master, main,
        /// master, origin/develop or develop that exists), including uncommitted ones. Null outside a git repository.
        /// </summary>
        public static BranchDiff BranchChanges(string folder, string baseRef = null)
        {
            var top = Git(folder, "rev-parse", "--show-toplevel")?.Trim();
            if (string.IsNullOrEmpty(top)) return null;
            var root = Path.GetFullPath(top.Replace('/', '\\'));
            var branch = Git(root, "rev-parse", "--abbrev-ref", "HEAD")?.Trim();
            var candidates = baseRef != null ? new[] { baseRef } : new[] { "origin/main", "origin/master", "main", "master", "origin/develop", "develop" };
            string chosen = null, mergeBase = null;
            foreach (var candidate in candidates)
            {
                if (baseRef == null && (candidate == branch || candidate == "origin/" + branch)) continue;
                if (Git(root, "rev-parse", "--verify", "--quiet", candidate + "^{commit}") == null) continue;
                mergeBase = Git(root, "merge-base", "HEAD", candidate)?.Trim();
                if (!string.IsNullOrEmpty(mergeBase)) { chosen = candidate; break; }
            }
            // Without a base branch, the uncommitted changes against HEAD.
            var from = mergeBase ?? "HEAD";
            var diff = new BranchDiff { Base = chosen ?? "HEAD (no base branch found: only uncommitted changes)", MergeBase = from, Root = root, Branch = branch };
            if (mergeBase != null)
                foreach (var line in (Git(root, "log", "--oneline", "--no-decorate", "-n", "30", mergeBase + "..HEAD") ?? "").Split('\n'))
                    if (line.Trim().Length > 0) diff.Commits.Add(line.Trim());
            if (mergeBase != null) ParseLogNames(Git(root, "log", "--no-color", "--format=%x01%h %s", "--name-only", "-n", "100", mergeBase + "..HEAD") ?? "", root, diff);

            // Changes of spaces or line endings only are not changes of behaviour: a file saved with other line endings is not "every line changed".
            // A rename counts as a deletion and an addition: with renames, --numstat writes "old => new", which is not a path.
            ParseUnifiedDiff(Git(root, "diff", "--no-color", "--no-ext-diff", "--no-renames", "--unified=0", "-w", "--ignore-blank-lines", from) ?? "", root, diff);
            foreach (var line in (Git(root, "diff", "--numstat", "--no-renames", "-w", from) ?? "").Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                int.TryParse(parts[0], out var added);
                int.TryParse(parts[1], out var removed);
                if (FullPath(root, parts[2]) is string changed) diff.Stats[changed] = (added, removed);
            }
            foreach (var line in (Git(root, "ls-files", "--others", "--exclude-standard") ?? "").Split('\n'))
                if (FullPath(root, line) is string untracked) diff.Untracked.Add(untracked);

            // What is not committed yet, staged or not: a local change is the first suspect, and git diff alone leaves out the staged ones.
            var staged = GitNames(Git(root, "diff", "--cached", "--name-only", "--no-renames", "-w", "--ignore-blank-lines"), root);
            var unstaged = GitNames(Git(root, "diff", "--name-only", "--no-renames", "-w", "--ignore-blank-lines"), root);
            foreach (var file in staged.Union(unstaged, StringComparer.OrdinalIgnoreCase))
                diff.Local[file] = staged.Contains(file) && unstaged.Contains(file) ? "staged and not staged" : staged.Contains(file) ? "staged" : "not staged";
            if (diff.Local.Count > 0)
            {
                var local = new BranchDiff { Root = root };
                ParseUnifiedDiff(Git(root, "diff", "--no-color", "--no-ext-diff", "--no-renames", "--unified=0", "-w", "--ignore-blank-lines", "HEAD") ?? "", root, local);
                foreach (var file in local.Files) diff.LocalLines[file.Key] = file.Value;
            }
            return diff;
        }

        private static HashSet<string> GitNames(string text, string root) =>
            new HashSet<string>((text ?? "").Split('\n').Select(n => FullPath(root, n)).Where(n => n != null), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The full path of a name git printed, relative to the repository; null if it is not a valid path (git may quote
        /// names with escapes, and a line may not be a name at all): one odd name must not stop the rest.
        /// </summary>
        public static string FullPath(string root, string name)
        {
            name = Unquote(name?.Trim() ?? "");
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || name.IndexOfAny(new[] { '<', '>', '"', '|', '*', '?' }) >= 0) return null;
            try { return Path.GetFullPath(Path.Combine(root, name.Replace('/', '\\'))); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return null; }
        }

        /// <summary>A name as git quotes it ("dir/Caf\303\251.cs": C escapes, UTF-8 bytes in octal), unquoted.</summary>
        public static string Unquote(string name)
        {
            if (name == null || name.Length < 2 || name[0] != '"' || name[name.Length - 1] != '"') return name;
            var bytes = new List<byte>();
            var end = name.Length - 1;
            for (var i = 1; i < end; i++)
            {
                var c = name[i];
                if (c != '\\' || i + 1 >= end) { bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString())); continue; }
                var next = name[++i];
                if (next >= '0' && next <= '7' && i + 2 < end)
                {
                    bytes.Add(Convert.ToByte(name.Substring(i, 3), 8));
                    i += 2;
                    continue;
                }
                bytes.AddRange(Encoding.UTF8.GetBytes(next == 'n' ? "\n" : next == 't' ? "\t" : next.ToString()));
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        /// <summary>The files of each commit, from git log --format=%x01%h %s --name-only.</summary>
        public static void ParseLogNames(string text, string root, BranchDiff diff)
        {
            string commit = null;
            foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.Trim();
                if (raw.StartsWith("\u0001", StringComparison.Ordinal)) { commit = raw.Substring(1).Trim(); continue; }
                if (line.Length == 0 || commit == null) continue;
                var file = FullPath(root, line);
                if (file == null) continue;
                if (!diff.FileCommits.TryGetValue(file, out var list)) diff.FileCommits[file] = list = new List<string>();
                if (!list.Contains(commit)) list.Add(commit);
            }
        }

        /// <summary>The commits of the branch that changed a file, for the model: " (abc1234 subject; …)" or "".</summary>
        public static string CommitsOf(BranchDiff diff, string file, int max = 3) =>
            diff.FileCommits.TryGetValue(file, out var commits) && commits.Count > 0
                ? " (" + string.Join("; ", commits.Take(max)) + (commits.Count > max ? "; …" : "") + ")"
                : "";

        private static readonly Regex Hunk = new Regex(@"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@", RegexOptions.Compiled);

        /// <summary>The changed ranges of the new side of a unified diff, by file.</summary>
        public static void ParseUnifiedDiff(string text, string root, BranchDiff diff)
        {
            string file = null;
            foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    var name = raw.Substring(4).Trim();
                    name = Unquote(name);
                    file = name == "/dev/null" ? null : FullPath(root, name.StartsWith("b/", StringComparison.Ordinal) ? name.Substring(2) : name);
                    if (file != null && !diff.Files.ContainsKey(file)) diff.Files[file] = new List<(int, int)>();
                    continue;
                }
                var hunk = Hunk.Match(raw);
                if (hunk.Success && file != null)
                    diff.Files[file].Add((int.Parse(hunk.Groups[1].Value), hunk.Groups[2].Success ? int.Parse(hunk.Groups[2].Value) : 1));
            }
        }

        /// <summary>The summary of the branch for the model.</summary>
        public static string Describe(BranchDiff diff, int maxFiles = 60)
        {
            if (diff == null) return "Not a git repository.";
            var text = new StringBuilder();
            if (!string.IsNullOrEmpty(diff.Branch) && diff.Branch != "HEAD") text.Append("Branch: ").Append(diff.Branch).Append('\n');
            text.Append("Base: ").Append(diff.Base);
            if (diff.MergeBase != "HEAD") text.Append(" (merge base ").Append(diff.MergeBase.Substring(0, Math.Min(10, diff.MergeBase.Length))).Append(')');
            text.Append('\n');
            if (diff.Commits.Count > 0) text.Append("Commits of the branch (newest first):\n  ").Append(string.Join("\n  ", diff.Commits)).Append('\n');
            var files = diff.Files.Keys.Concat(diff.Untracked).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count == 0) { text.Append("No changes."); return text.ToString(); }
            // The changes not committed yet first: they are the newest, and the first suspects.
            bool IsLocal(string f) => diff.Local.ContainsKey(f) || diff.Untracked.Contains(f, StringComparer.OrdinalIgnoreCase);
            files = files.OrderBy(f => IsLocal(f) ? 0 : 1).ToList();
            var local = files.Count(IsLocal);
            if (local > 0)
                text.Append(local).Append(" file(s) with changes not committed yet (marked [not committed yet: staged / not staged] or new): they are part of ")
                    .Append("what the tests run, and git diff HEAD shows them (git diff alone leaves out the staged ones).\n");
            text.Append("Changed files (committed in the branch or not yet committed):\n");
            foreach (var file in files.Take(maxFiles))
            {
                var relative = file.StartsWith(diff.Root + "\\", StringComparison.OrdinalIgnoreCase) ? file.Substring(diff.Root.Length + 1) : file;
                text.Append("  ").Append(relative);
                if (diff.Untracked.Contains(file, StringComparer.OrdinalIgnoreCase)) text.Append(" (new, not in git yet)");
                else if (diff.Stats.TryGetValue(file, out var stat)) text.Append($" (+{stat.Added} -{stat.Removed})");
                if (diff.Files.TryGetValue(file, out var ranges) && ranges.Count > 0)
                    text.Append(" lines ").Append(string.Join(", ", ranges.Take(8).Select(r => r.Count <= 1 ? r.Start.ToString() : $"{r.Start}-{r.Start + r.Count - 1}")))
                        .Append(ranges.Count > 8 ? ", …" : "");
                else if (!diff.Untracked.Contains(file, StringComparer.OrdinalIgnoreCase)) text.Append(" only spaces or line endings");
                if (diff.FileCommits.TryGetValue(file, out var commits) && commits.Count > 0)
                    text.Append(" by ").Append(string.Join("; ", commits.Take(3))).Append(commits.Count > 3 ? "; …" : "");
                if (diff.Local.TryGetValue(file, out var state))
                {
                    text.Append(" [not committed yet: ").Append(state);
                    // With commits too, which lines are the local ones.
                    if (commits != null && commits.Count > 0 && diff.LocalLines.TryGetValue(file, out var localRanges) && localRanges.Count > 0)
                        text.Append(", lines ").Append(string.Join(", ", localRanges.Take(8).Select(r => r.Count <= 1 ? r.Start.ToString() : $"{r.Start}-{r.Start + r.Count - 1}")));
                    text.Append(']');
                }
                text.Append('\n');
            }
            if (files.Count > maxFiles) text.Append("  … ").Append(files.Count - maxFiles).Append(" more\n");
            return text.ToString().TrimEnd();
        }

        /// <summary>
        /// Adds to each failure of a test report where it fails in the solution's code (with the line) and which
        /// of those places the branch changed: the likely culprits.
        /// </summary>
        public static void Annotate(JObject report, string root, BranchDiff diff, IEnumerable<string> sourceRoots = null)
        {
            if (!(report?["failures"] is JArray failures)) return;
            var roots = new[] { root, diff?.Root }.Concat(sourceRoots ?? Enumerable.Empty<string>()).ToArray();
            foreach (var failure in failures.OfType<JObject>())
            {
                // What failed, one line per check, before the frames (a failure in code outside the solution has none).
                var checks = AssertionText.Read((string)failure["message"]);
                if (checks.Count > 0) failure["checks"] = new JArray(checks.Take(10));
                var frames = SourceFrames((string)failure["stackTrace"] + "\n" + (string)failure["message"], roots)
                    .Where(f => f.InSolution).GroupBy(f => f.File + ":" + f.Line).Select(g => g.First()).Take(8).ToList();
                if (frames.Count == 0) continue;
                var top = frames[0];
                failure["failsAt"] = $"{top.File}:{top.Line}: {LineText(top.File, top.Line)}";
                failure["sourceFrames"] = new JArray(frames.Select(f => $"{f.Method}  {f.File}:{f.Line}"));
                if (diff == null) continue;
                var culprits = frames.Select(f => (f, touch: diff.Touches(f.File, f.Line))).Where(x => x.touch != null)
                    .Select(x => $"{x.f.File}:{x.f.Line} ({(x.touch == "file" ? "the file changed elsewhere" : x.touch == "near" ? "a few lines from a change" : "this line changed")}){CommitsOf(diff, x.f.File)}{diff.LocalNote(x.f.File, x.f.Line)}")
                    .ToList();
                // An assertion fails in the test: the code that computed the wrong value is not in the stack trace any more,
                // so the other changes of the branch (with the commits that made them) are listed too.
                var inFrames = new HashSet<string>(frames.Select(f => f.File), StringComparer.OrdinalIgnoreCase);
                var changed = diff.Files.Where(f => f.Value.Count > 0).Select(f => f.Key).Concat(diff.Untracked).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(f => !inFrames.Contains(f) && !f.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => diff.Local.ContainsKey(f) || diff.Untracked.Contains(f, StringComparer.OrdinalIgnoreCase) ? 0 : 1).Take(8)
                    .Select(f => Relative(diff.Root, f) + (diff.Files.TryGetValue(f, out var r) && r.Count > 0 ? " lines " + string.Join(", ", r.Take(4).Select(x => x.Count <= 1 ? x.Start.ToString() : $"{x.Start}-{x.Start + x.Count - 1}")) : " (new)")
                        + CommitsOf(diff, f) + (diff.Untracked.Contains(f, StringComparer.OrdinalIgnoreCase) ? "" : diff.LocalNote(f)))
                    .ToList();
                if (diff.Local.Count > 0 || diff.Untracked.Count > 0)
                    failure["localChanges"] = "there are changes not committed yet (staged, not staged or new files), marked [not committed yet]: "
                        + "check them first; git diff HEAD shows them all (git diff alone leaves out the staged ones), branchChanges with filePath one file";
                if (culprits.Count > 0)
                {
                    failure["changedInBranch"] = new JArray(culprits);
                    if (changed.Count > 0)
                        failure["otherChangesInBranch"] = "the code under test may have changed too, even if it is not in the stack trace: " + string.Join("; ", changed);
                    continue;
                }
                failure["changedInBranch"] = changed.Count == 0
                    ? "neither the branch nor the changes not committed yet changed anything"
                    : "no frame of the stack trace is in code changed by the branch or by the changes not committed yet, but the code under test may be: they changed " + string.Join("; ", changed);
            }
        }

        /// <summary>
        /// The note for a test that ran to the end under the debugger: null if no breakpoint is set or a tracepoint logged its
        /// message (the debugger did reach the code). Otherwise the lines did not run in the test's process.
        /// </summary>
        public static string MissedBreakpoints(IEnumerable<(string File, int Line, string Message)> points, string debugOutput)
        {
            var list = points.ToList();
            if (list.Count == 0) return null;
            debugOutput = debugOutput ?? "";
            if (list.Any(p => !string.IsNullOrEmpty(p.Message) && debugOutput.IndexOf(TracepointText(p.Message), StringComparison.Ordinal) >= 0)) return null;
            return "The test ran to the end under the debugger without stopping at any breakpoint, and no tracepoint logged anything ("
                + string.Join(", ", list.Take(6).Select(p => Path.GetFileName(p.File) + ":" + p.Line)) + (list.Count > 6 ? ", …" : "")
                + "). Those lines did not run in the test's process: they are not on the path of this test, or the test runs the code in "
                + "another process (it starts a program and checks its exit code or output: a debugger on the test does not see that "
                + "program), or the binary is older than the code. Do not set the same breakpoints again: read the test to see how it "
                + "reaches the code; if it starts another program, debug that program with the same arguments, or read its output and "
                + "the files it writes.";
        }

        // A tracepoint message with {expressions} logs their values: the fixed text before the first one is what can be found.
        private static string TracepointText(string message)
        {
            var brace = message.IndexOf('{');
            var text = (brace >= 0 ? message.Substring(0, brace) : message).Trim();
            return text.Length >= 3 ? text : message;
        }

        private static string Relative(string root, string file) =>
            root != null && file.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ? file.Substring(root.TrimEnd('\\').Length + 1) : file;

        private static string LineText(string file, int line)
        {
            try
            {
                var text = File.ReadLines(file).Skip(line - 1).FirstOrDefault()?.Trim() ?? "";
                return text.Length > 200 ? text.Substring(0, 200) + "…" : text;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { return ""; }
        }

        /// <summary>A test name filter with several names ("A|B" or "A, B") as a VSTest filter expression.</summary>
        public static string VsTestFilter(string filter)
        {
            var names = Names(filter);
            return string.Join("|", names.Select(n => "FullyQualifiedName~" + n));
        }

        public static List<string> Names(string filter) =>
            (filter ?? "").Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
    }
}
