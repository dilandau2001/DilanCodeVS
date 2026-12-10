using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Ide;
using EnvDTE;
using EnvDTE80;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using CodeDocument = Microsoft.CodeAnalysis.Document;

namespace DilanCodeVS
{
    /// <summary>Where the mouse last rested on code: recorded by the Quick Info source each time a tooltip is asked for.</summary>
    internal static class IdeHover
    {
        internal sealed class Point
        {
            public ITextBuffer Buffer;
            public ITrackingPoint Position;
            public string FilePath;
            public string Word;
            public string Problem;
            public DateTime Time;
        }

        private static Point _last;

        public static Point Last => _last;

        public static void Record(ITextBuffer buffer, SnapshotPoint point, string problem)
        {
            try
            {
                var line = point.GetContainingLine();
                var text = line.GetText();
                int start = point.Position - line.Start.Position, end = start;
                bool Part(char c) => char.IsLetterOrDigit(c) || c == '_';
                while (start > 0 && start <= text.Length && Part(text[start - 1])) start--;
                while (end < text.Length && Part(text[end])) end++;
                _last = new Point
                {
                    Buffer = buffer,
                    Position = point.Snapshot.CreateTrackingPoint(point.Position, PointTrackingMode.Positive),
                    FilePath = buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) ? document.FilePath : null,
                    Word = end > start ? text.Substring(start, end - start) : null,
                    Problem = problem,
                    Time = DateTime.Now,
                };
            }
            catch (Exception) { /* only a hint for the agent */ }
        }
    }

    /// <summary>
    /// What the user is doing in Visual Studio, as text for the model (the &lt;ide_state&gt; block sent with each
    /// message and the getIdeState tool), "Go to All" search (Ctrl+T) and Quick Info for the agent.
    /// </summary>
    internal sealed partial class AgentTools
    {
        private const int StateLimit = 30000;

        /// <summary>The tools of the package, for the panel (null until the package has started).</summary>
        internal static AgentTools Instance { get; private set; }

        private IdeTool[] StateTools() => new[]
        {
            new IdeTool("getIdeState",
                "What the user is doing in Visual Studio right now: active file, caret, selection and the code on screen, what is under the mouse, " +
                "errors and warnings, last build, the debugger (exception, call stack, locals) and the Output window. The same <ide_state> block comes " +
                "with each user message; call this to refresh it after you act (build, debug, edit).",
                true, async (a, ct) => (JToken)await IdeStateAsync(ct)),
            new IdeTool("searchCode",
                "Visual Studio's Go to All (Ctrl+T): find types, members and files of the solution by name. Accepts CamelCase initials (\"CuSe\" finds " +
                "CustomerService), the start or any part of the name. Returns kind, name, container and file:line. kind filters: type, member, file, " +
                "class, interface, method, property... Use it first to find where something is, before Grep or Glob.",
                true, (a, ct) => SearchCodeAsync((string)a["query"], (string)a["kind"], (int?)a["max"] ?? 30, ct),
                "query:string!", "kind:string", "max:integer"),
            new IdeTool("quickInfo",
                "Quick Info as when hovering in Visual Studio: the symbol at a place of a C#/VB file (1-based line and column; without column, every " +
                "identifier of the line) with kind, signature, type, documentation and where it is declared, plus the errors and warnings of that line.",
                true, (a, ct) => QuickInfoAsync((string)a["filePath"], (int)a["line"], (int?)a["column"], ct),
                "filePath:string!", "line:integer!", "column:integer"),
        };

        /// <summary>
        /// The map of the solution for the instructions of the built-in agent: projects (folder and framework) and
        /// the source folders, so the model knows where things are without exploring.
        /// </summary>
        internal string SolutionMap()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var root = _host.WorkspaceFolder;
            if (root == null) return "";
            var text = new StringBuilder();
            text.Append("\n\n# The solution\n");
            if (_dte.Solution.IsOpen && !string.IsNullOrEmpty(_dte.Solution.FullName))
            {
                text.Append("Solution ").Append(Path.GetFileName(_dte.Solution.FullName)).Append(" in ").Append(root).Append(". Projects:\n");
                var count = 0;
                foreach (var project in Projects())
                {
                    if (project.Kind == EnvDTE.Constants.vsProjectKindMisc) continue;
                    var path = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return project.FullName; });
                    if (string.IsNullOrEmpty(path)) continue;
                    var framework = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return project.Properties.Item("TargetFrameworkMoniker").Value; });
                    text.Append("- ").Append(project.Name).Append(": ").Append(Relative(root, path))
                        .Append(string.IsNullOrEmpty(framework) ? "" : " (" + framework + ")").Append('\n');
                    if (++count >= 80) { text.Append("- …\n"); break; }
                }
            }
            var tree = CodeSearch.Tree(root);
            if (tree.Length > 0)
                text.Append("Source folders (build output such as bin, obj and .vs left out; the number of source files of each):\n").Append(tree).Append('\n');
            // Code outside the solution folder (CMake, makefiles: the solution is generated in a build folder).
            try
            {
                var index = _index;
                if (index == null)
                {
                    var (folder, projects, extra) = SolutionParts();
                    if (folder != null) index = new SolutionIndex(folder, projects, extra);
                }
                if (index != null && index.Roots.Count > 0)
                {
                    text.Append("The solution's source files are outside its folder, in: ").Append(string.Join(", ", index.Roots))
                        .Append(". Read, Glob, Grep, LS and searchCode search there too.\n");
                    foreach (var outside in index.Roots.Take(4))
                    {
                        var outsideTree = CodeSearch.Tree(outside, 3, 60);
                        if (outsideTree.Length > 0) text.Append(outside).Append(":\n").Append(outsideTree).Append('\n');
                    }
                }
            }
            catch (Exception) { /* the map without them */ }
            return text.ToString();
        }

        // ---------- the state ----------

        /// <summary>What is captured on the UI thread for the Roslyn part, which runs in the background.</summary>
        private sealed class EditorCapture
        {
            public string Path;
            public ITextSnapshot Snapshot;
            public int Caret;
            public SnapshotSpan Selection;
        }

        internal async System.Threading.Tasks.Task<string> IdeStateAsync(CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var text = new StringBuilder();
            text.Append("<ide_state time=\"").Append(DateTime.Now.ToString("HH:mm:ss")).Append("\">\n");
            var root = _host.WorkspaceFolder;
            EditorCapture editor = null;
            var hover = IdeHover.Last;
            if (hover != null && (DateTime.Now - hover.Time).TotalMinutes > 15) hover = null;

            void Section(string name, Action write)
            {
                try { write(); }
                catch (Exception ex) { text.Append(name).Append(": (not available: ").Append(ex.Message).Append(")\n"); }
            }

            Section("Solution", () => WriteSolution(text, root));
            Section("Editor", () => editor = WriteEditor(text, root));
            var roslynAt = text.Length;
            Section("Open documents", () => WriteOpenDocuments(text, root));
            Section("Error List", () => WriteErrorList(text, root, editor?.Path));
            Section("Build", () => WriteBuild(text));
            Section("Tests", () => WriteTests(text, root));
            Section("Debugger", () => WriteDebugger(text, root));
            Section("Output", () => WriteOutput(text));

            // Roslyn (where the caret is, problems of the file, the symbol under the mouse) without blocking the UI.
            var semantic = new StringBuilder();
            await System.Threading.Tasks.TaskScheduler.Default;
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                budget.CancelAfter(TimeSpan.FromSeconds(3));
                try { await WriteSemanticAsync(semantic, root, editor, hover, budget.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { semantic.Append("(code analysis took too long; use quickInfo)\n"); }
                catch (Exception ex) { semantic.Append("(code analysis not available: ").Append(ex.Message).Append(")\n"); }
            }
            text.Insert(roslynAt, semantic.ToString());

            if (text.Length > StateLimit) text.Length = StateLimit;
            if (text[text.Length - 1] != '\n') text.Append("\n[state truncated]\n");
            text.Append("</ide_state>");
            return text.ToString();
        }

        private static string Relative(string root, string path)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return path;
            var prefix = root.TrimEnd('\\') + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path.Substring(prefix.Length) : path;
        }

        private static string Shorten(string value, int max)
        {
            if (value == null) return null;
            value = value.Replace("\r", "");
            return value.Length > max ? value.Substring(0, max) + "…" : value;
        }

        private void WriteSolution(StringBuilder text, string root)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!_dte.Solution.IsOpen || string.IsNullOrEmpty(_dte.Solution.FullName))
            {
                text.Append("Solution: none open").Append(root != null ? "; folder " + root : "").Append('\n');
                return;
            }
            var build = _dte.Solution.SolutionBuild;
            var configuration = build.ActiveConfiguration as SolutionConfiguration2;
            var startup = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return string.Join(", ", ((object[])build.StartupProjects).Cast<string>().Select(p => Path.GetFileNameWithoutExtension(p))); });
            text.Append("Solution: ").Append(_dte.Solution.FullName);
            if (configuration != null) text.Append(" (").Append(configuration.Name).Append('|').Append(configuration.PlatformName).Append(')');
            if (!string.IsNullOrEmpty(startup)) text.Append("; startup project: ").Append(startup);
            text.Append("\nPaths below are relative to ").Append(root).Append('\n');
        }

        private EditorCapture WriteEditor(StringBuilder text, string root)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = _host.ActiveView();
            if (view == null || !view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document))
            {
                text.Append("Active document: none\n");
                return null;
            }
            var snapshot = view.TextSnapshot;
            var caret = view.Caret.Position.BufferPosition;
            var caretLine = caret.GetContainingLine();
            text.Append("Active document: ").Append(document.FilePath)
                .Append(", caret at line ").Append(caretLine.LineNumber + 1).Append(", column ").Append(caret.Position - caretLine.Start.Position + 1)
                .Append(document.IsDirty ? " (unsaved changes)" : "").Append('\n');

            var selection = view.Selection.StreamSelectionSpan.SnapshotSpan;
            if (!selection.IsEmpty)
            {
                var first = selection.Start.GetContainingLine().LineNumber + 1;
                var last = selection.End.GetContainingLine().LineNumber + 1;
                text.Append("Selection: lines ").Append(first).Append('-').Append(last).Append(" (").Append(selection.Length).Append(" characters):\n")
                    .Append(Shorten(selection.GetText(), 6000)).Append("\n[end of selection]\n");
            }

            // The code on screen, numbered, with the caret line marked.
            int top = caretLine.LineNumber, bottom = caretLine.LineNumber;
            try
            {
                top = view.TextViewLines.FirstVisibleLine.Start.GetContainingLine().LineNumber;
                bottom = view.TextViewLines.LastVisibleLine.End.GetContainingLine().LineNumber;
            }
            catch (Exception) { top = Math.Max(0, top - 30); bottom = Math.Min(snapshot.LineCount - 1, bottom + 30); }
            bottom = Math.Min(bottom, top + 150);
            var code = new StringBuilder();
            for (var i = top; i <= bottom && code.Length < 9000; i++)
            {
                var line = snapshot.GetLineFromLineNumber(i);
                code.Append(i == caretLine.LineNumber ? ">" : " ").Append((i + 1).ToString().PadLeft(5)).Append("| ").Append(Shorten(line.GetText(), 300)).Append('\n');
            }
            text.Append("On screen (lines ").Append(top + 1).Append('-').Append(bottom + 1).Append("; > marks the caret line):\n").Append(code);
            return new EditorCapture { Path = document.FilePath, Snapshot = snapshot, Caret = caret.Position, Selection = selection };
        }

        private void WriteOpenDocuments(StringBuilder text, string root)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var names = new List<string>();
            var total = 0;
            foreach (EnvDTE.Document document in _dte.Documents)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                total++;
                if (names.Count < 20) names.Add(Relative(root, document.FullName) + (document.Saved ? "" : " (unsaved)"));
            }
            if (total == 0) return;
            text.Append("Open documents (").Append(total).Append("): ").Append(string.Join(", ", names)).Append(total > names.Count ? ", …" : "").Append('\n');
        }

        private void WriteErrorList(StringBuilder text, string root, string activePath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var items = _dte.ToolWindows.ErrorList.ErrorItems;
            int errors = 0, warnings = 0, messages = 0;
            var top = new List<string>();
            var active = new List<string>();
            for (var i = 1; i <= Math.Min(items.Count, 400); i++)
            {
                var item = items.Item(i);
                var severity = item.ErrorLevel == vsBuildErrorLevel.vsBuildErrorLevelHigh ? "error"
                    : item.ErrorLevel == vsBuildErrorLevel.vsBuildErrorLevelMedium ? "warning" : "message";
                if (severity == "error") errors++; else if (severity == "warning") warnings++; else messages++;
                var line = $"  {severity} {Relative(root, item.FileName)}:{item.Line} {Shorten(item.Description, 250)}";
                if (activePath != null && string.Equals(item.FileName, activePath, StringComparison.OrdinalIgnoreCase))
                {
                    if (active.Count < 25) active.Add(line);
                }
                else if (severity != "message" && top.Count < 15) top.Add(line);
            }
            text.Append("Error List: ").Append(errors).Append(" errors, ").Append(warnings).Append(" warnings, ").Append(messages).Append(" messages")
                .Append(items.Count > 400 ? " (first 400 items counted)" : "").Append('\n');
            if (active.Count > 0) text.Append("In the active document:\n").Append(string.Join("\n", active)).Append('\n');
            // Errors first.
            if (top.Count > 0) text.Append("Elsewhere:\n").Append(string.Join("\n", top.OrderBy(l => l.StartsWith("  error", StringComparison.Ordinal) ? 0 : 1))).Append('\n');
        }

        private void WriteBuild(StringBuilder text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!_dte.Solution.IsOpen) return;
            var build = _dte.Solution.SolutionBuild;
            switch (build.BuildState)
            {
                case vsBuildState.vsBuildStateInProgress:
                    text.Append("Last build: running now");
                    if (_buildStarted is DateTime began) text.Append($" (started {began.ToLocalTime():HH:mm:ss}, {(int)(DateTime.UtcNow - began).TotalSeconds} s ago; waitFor \"build\" waits for it)");
                    text.Append('\n');
                    break;
                case vsBuildState.vsBuildStateDone:
                    text.Append("Last build: ").Append(build.LastBuildInfo == 0 ? "succeeded" : $"FAILED ({build.LastBuildInfo} project(s))");
                    if (_buildDone is DateTime ended) text.Append($" (ended {ended.ToLocalTime():HH:mm:ss})");
                    text.Append('\n');
                    break;
                default: text.Append("Last build: none in this session\n"); break;
            }
        }

        /// <summary>The last test run of the agent (Test Explorer results are not available to extensions).</summary>
        private static void WriteTests(StringBuilder text, string root)
        {
            if (Instance?._tests?.Running == true || Instance?._agentTestRuns > 0) text.Append("Tests: running now in Test Explorer (waitFor \"tests\" waits for them)\n");
            var last = LastTestRun;
            if (last == null || (DateTime.Now - last.Value.Time).TotalHours > 4) return;
            var (time, filter, report) = last.Value;
            text.Append("Last test run by Dilan (").Append(time.ToString("HH:mm")).Append(filter != null ? ", filter " + filter : "").Append("): ")
                .Append((int?)report["passed"] ?? 0).Append(" passed, ").Append((int?)report["failed"] ?? 0).Append(" failed, ")
                .Append((int?)report["skipped"] ?? 0).Append(" skipped\n");
            foreach (var failure in (report["failures"] as JArray ?? new JArray()).OfType<JObject>().Take(10))
            {
                text.Append("  FAILED ").Append((string)failure["test"]);
                if (failure["failsAt"] != null) text.Append(" at ").Append(Relative(root, ((string)failure["failsAt"]).Split(new[] { ": " }, 2, StringSplitOptions.None)[0]));
                if (failure["changedInBranch"] is JArray culprits && culprits.Count > 0) text.Append(" (in code changed by the branch)");
                text.Append(": ").Append(Shorten(((string)failure["message"] ?? "").Split('\n')[0], 200)).Append('\n');
            }
        }

        private void WriteDebugger(StringBuilder text, string root)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var state = DebugState();
            var mode = (string)state["mode"];
            if (mode == "notDebugging") { text.Append("Debugger: not debugging\n"); return; }
            var process = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return Path.GetFileName(_dte.Debugger.CurrentProcess?.Name ?? ""); });
            var testHost = process != null && process.IndexOf("testhost", StringComparison.OrdinalIgnoreCase) >= 0;
            var what = string.IsNullOrEmpty(process) ? "" : testHost ? " — debugging a unit test (" + process + ")" : " — process " + process;
            if (mode == "running") { text.Append("Debugger: the program is running (not paused)").Append(what).Append('\n'); return; }
            text.Append("Debugger: PAUSED (").Append((string)state["reason"]).Append(')').Append(what).Append('\n');
            if (state["exception"] != null) text.Append("  Exception: ").Append((string)state["exception"]).Append('\n');
            if (state["callStack"] is JArray stack && stack.Count > 0)
            {
                text.Append("  Call stack:\n");
                var index = 0;
                foreach (var frame in stack)
                {
                    text.Append("    #").Append(index++).Append(' ').Append(Shorten((string)frame["function"], 200));
                    if (frame["file"] != null) text.Append("  ").Append(Relative(root, (string)frame["file"])).Append(':').Append((int)frame["line"]);
                    text.Append('\n');
                }
            }
            if (state["locals"] is JArray locals && locals.Count > 0)
            {
                text.Append("  Locals of the current frame:\n");
                foreach (var local in locals)
                    text.Append("    ").Append((string)local["name"]).Append(" (").Append(Shorten((string)local["type"], 80)).Append(") = ").Append((string)local["value"]).Append('\n');
            }
        }

        private void WriteOutput(StringBuilder text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = _dte.ToolWindows.OutputWindow;
            var active = window.ActivePane;
            var shown = new HashSet<Guid>();
            void Pane(OutputWindowPane pane, int lines, string why)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (pane == null || !Guid.TryParse(pane.Guid, out var id) || !shown.Add(id)) return;
                var tail = PaneTail(pane, lines);
                if (string.IsNullOrWhiteSpace(tail)) return;
                text.Append("Output window, pane '").Append(pane.Name).Append("' (").Append(why).Append(", last lines):\n").Append(Shorten(tail, 4000)).Append('\n');
            }
            OutputWindowPane Find(Guid wanted)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                foreach (OutputWindowPane pane in window.OutputWindowPanes)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (Guid.TryParse(pane.Guid, out var id) && id == wanted) return pane;
                }
                return null;
            }

            Pane(active, 25, "the one shown");
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) Pane(Find(DebugPane), 20, "debugging");
            var build = _dte.Solution.IsOpen ? _dte.Solution.SolutionBuild : null;
            if (build != null && build.BuildState == vsBuildState.vsBuildStateDone && build.LastBuildInfo != 0) Pane(Find(BuildPane), 25, "the last build failed");
        }

        private static string PaneTail(OutputWindowPane pane, int lines)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var document = pane.TextDocument;
            var start = document.EndPoint.CreateEditPoint();
            start.LineUp(lines);
            start.StartOfLine();
            return start.GetText(document.EndPoint).TrimEnd();
        }

        private async System.Threading.Tasks.Task WriteSemanticAsync(StringBuilder text, string root, EditorCapture editor, IdeHover.Point hover, CancellationToken ct)
        {
            if (editor != null)
            {
                var document = editor.Snapshot.GetOpenDocumentInCurrentContextWithChanges();
                var model = document == null ? null : await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                if (model != null)
                {
                    var member = model.GetEnclosingSymbol(editor.Caret, ct);
                    while (member is IMethodSymbol lambda && (lambda.MethodKind == MethodKind.AnonymousFunction || lambda.MethodKind == MethodKind.LocalFunction))
                        member = member.ContainingSymbol;
                    if (member != null && !(member is INamespaceSymbol))
                        text.Append("The caret is in: ").Append(KindOf(member)).Append(' ').Append(member.ToDisplayString()).Append('\n');

                    // The compiler's view of the file, also before building (the Error List can be behind).
                    var problems = model.GetDiagnostics(null, ct)
                        .Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Location.IsInSource)
                        .OrderByDescending(d => d.Severity).ThenBy(d => d.Location.SourceSpan.Start).Take(25)
                        .Select(d => $"  line {d.Location.GetLineSpan().StartLinePosition.Line + 1} {d.Severity.ToString().ToLowerInvariant()} {d.Id}: {Shorten(d.GetMessage(), 250)}")
                        .ToList();
                    if (problems.Count > 0) text.Append("Compiler problems in the active document:\n").Append(string.Join("\n", problems)).Append('\n');
                }
            }

            if (hover != null)
            {
                var snapshot = hover.Buffer.CurrentSnapshot;
                var position = hover.Position.GetPosition(snapshot);
                var line = snapshot.GetLineFromPosition(position);
                var ago = (int)(DateTime.Now - hover.Time).TotalSeconds;
                text.Append("Mouse: rested ").Append(ago < 120 ? ago + " s" : ago / 60 + " min").Append(" ago")
                    .Append(hover.Word != null ? " on '" + hover.Word + "'" : "")
                    .Append(" at ").Append(Relative(root, hover.FilePath)).Append(" line ").Append(line.LineNumber + 1)
                    .Append(", column ").Append(position - line.Start.Position + 1).Append(": ").Append(Shorten(line.GetText().Trim(), 200)).Append('\n');
                if (hover.Problem != null) text.Append("  Squiggle there: ").Append(hover.Problem).Append('\n');
                var document = snapshot.GetOpenDocumentInCurrentContextWithChanges();
                if (document != null)
                {
                    var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, position, ct).ConfigureAwait(false);
                    if (symbol != null) text.Append("  ").Append(DescribeSymbolText(symbol, root).Replace("\n", "\n  ")).Append('\n');
                }
            }
        }

        // ---------- Quick Info ----------

        private static string KindOf(ISymbol symbol)
        {
            switch (symbol)
            {
                case INamedTypeSymbol type:
                    switch (type.TypeKind)
                    {
                        case TypeKind.Interface: return "interface";
                        case TypeKind.Struct: return type.IsRecord ? "record struct" : "struct";
                        case TypeKind.Enum: return "enum";
                        case TypeKind.Delegate: return "delegate";
                        default: return type.IsRecord ? "record" : "class";
                    }
                case IMethodSymbol method when method.MethodKind == MethodKind.Constructor || method.MethodKind == MethodKind.StaticConstructor: return "constructor";
                case IMethodSymbol method when method.MethodKind == MethodKind.LocalFunction: return "local function";
                case IMethodSymbol _: return "method";
                case IPropertySymbol property: return property.IsIndexer ? "indexer" : "property";
                case IFieldSymbol field: return field.IsConst ? "constant" : field.ContainingType?.TypeKind == TypeKind.Enum ? "enum member" : "field";
                case IEventSymbol _: return "event";
                case ILocalSymbol _: return "local variable";
                case IParameterSymbol _: return "parameter";
                case INamespaceSymbol _: return "namespace";
                case ITypeParameterSymbol _: return "type parameter";
                default: return symbol.Kind.ToString().ToLowerInvariant();
            }
        }

        private static ITypeSymbol TypeOf(ISymbol symbol)
        {
            switch (symbol)
            {
                case ILocalSymbol local: return local.Type;
                case IFieldSymbol field: return field.Type;
                case IPropertySymbol property: return property.Type;
                case IParameterSymbol parameter: return parameter.Type;
                case IEventSymbol e: return e.Type;
                case IMethodSymbol method when method.MethodKind != MethodKind.Constructor: return method.ReturnType;
                default: return null;
            }
        }

        private static string Summary(ISymbol symbol)
        {
            var xml = symbol.GetDocumentationCommentXml();
            if (string.IsNullOrWhiteSpace(xml)) return null;
            try
            {
                var element = XElement.Parse(xml).Element("summary");
                if (element == null) return null;
                // <see cref="T:Ns.Type"/> as Type.
                foreach (var see in element.Descendants().Where(e => e.Name == "see" || e.Name == "paramref" || e.Name == "typeparamref").ToList())
                {
                    var reference = (string)see.Attribute("cref") ?? (string)see.Attribute("name") ?? (string)see.Attribute("langword") ?? "";
                    see.ReplaceWith(reference.Contains(":") ? reference.Substring(reference.IndexOf(':') + 1) : reference);
                }
                var text = string.Join(" ", element.Value.Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));
                return Shorten(text, 500);
            }
            catch (Exception) { return null; }
        }

        private static string DescribeSymbolText(ISymbol symbol, string root)
        {
            var text = new StringBuilder();
            text.Append("Symbol: ").Append(KindOf(symbol)).Append(' ').Append(symbol.ToDisplayString());
            var type = TypeOf(symbol);
            if (type != null && !(symbol is IMethodSymbol)) text.Append(" : ").Append(type.ToDisplayString());
            else if (symbol is IMethodSymbol method && !method.ReturnsVoid && type != null) text.Append(" returns ").Append(type.ToDisplayString());
            if (symbol is IFieldSymbol field && field.HasConstantValue) text.Append(" = ").Append(field.ConstantValue ?? "null");
            var summary = Summary(symbol);
            if (summary != null) text.Append("\nDocumentation: ").Append(summary);
            var source = symbol.Locations.FirstOrDefault(l => l.IsInSource);
            if (source != null)
            {
                var span = source.GetLineSpan();
                text.Append("\nDeclared at ").Append(Relative(root, span.Path)).Append(':').Append(span.StartLinePosition.Line + 1);
            }
            else if (symbol.ContainingAssembly != null) text.Append("\nFrom the assembly ").Append(symbol.ContainingAssembly.Identity.Name);
            return text.ToString();
        }

        private CodeDocument FindDocument(string path)
        {
            var solution = _workspace.CurrentSolution;
            var id = solution.GetDocumentIdsWithFilePath(path).FirstOrDefault();
            return id == null ? null : solution.GetDocument(id);
        }

        private async System.Threading.Tasks.Task<JToken> QuickInfoAsync(string filePath, int line, int? column, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var root = _host.WorkspaceFolder;
            if (!Path.IsPathRooted(filePath) && root != null) filePath = Path.Combine(root, filePath);
            filePath = Path.GetFullPath(filePath);
            await System.Threading.Tasks.TaskScheduler.Default;

            var document = FindDocument(filePath)
                ?? throw new ArgumentException("Not a C# or VB document of the open solution: " + filePath + ". Read the file instead.");
            var source = await document.GetTextAsync(ct);
            if (line < 1 || line > source.Lines.Count) throw new ArgumentException($"The file has {source.Lines.Count} lines.");
            var textLine = source.Lines[line - 1];
            var result = new StringBuilder();
            result.Append(Relative(root, filePath)).Append(':').Append(line).Append(": ").Append(textLine.ToString().Trim()).Append('\n');

            var positions = new List<int>();
            if (column.HasValue)
                positions.Add(Math.Min(textLine.End, textLine.Start + Math.Max(0, column.Value - 1)));
            else
            {
                var tree = await document.GetSyntaxRootAsync(ct);
                positions.AddRange(tree.DescendantTokens(textLine.Span)
                    .Where(t => t.Span.Length > 0 && (char.IsLetter(t.ValueText.FirstOrDefault()) || t.ValueText.StartsWith("_", StringComparison.Ordinal)))
                    .Select(t => t.SpanStart));
            }
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var position in positions.Take(15))
            {
                var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, position, ct);
                // Without a column, int, string and the like are noise.
                if (symbol == null || (!column.HasValue && symbol is ITypeSymbol t && t.SpecialType != SpecialType.None) || !seen.Add(symbol)) continue;
                result.Append(DescribeSymbolText(symbol, root)).Append("\n\n");
            }
            if (seen.Count == 0) result.Append("No symbol there.\n");

            var model = await document.GetSemanticModelAsync(ct);
            var problems = model.GetDiagnostics(textLine.Span, ct).Where(d => d.Severity >= DiagnosticSeverity.Info).ToList();
            foreach (var problem in problems)
                result.Append(problem.Severity.ToString().ToLowerInvariant()).Append(' ').Append(problem.Id).Append(": ").Append(problem.GetMessage()).Append('\n');
            return result.ToString().TrimEnd();
        }

        // ---------- Go to All ----------

        private async System.Threading.Tasks.Task<JToken> SearchCodeAsync(string query, string kind, int max, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var root = _host.WorkspaceFolder;
            await System.Threading.Tasks.TaskScheduler.Default;
            query = (query ?? "").Trim();
            if (query.Length == 0) throw new ArgumentException("query is empty.");
            max = Math.Max(1, Math.Min(max, 100));
            kind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
            var wantsFiles = kind == null || kind == "file" || kind == "files";
            var wantsSymbols = kind != "file" && kind != "files";

            var found = new List<(int Score, int Order, string Line)>();
            if (wantsSymbols)
            {
                var filter = kind == "type" || kind == "types" ? SymbolFilter.Type : kind == "member" || kind == "members" ? SymbolFilter.Member : SymbolFilter.TypeAndMember;
                var seen = new HashSet<string>();
                // Visual Studio's own pattern matcher: CamelCase, prefixes and fragments.
                var searchName = query.Contains('.') ? query.Substring(query.LastIndexOf('.') + 1) : query;
                foreach (var project in _workspace.CurrentSolution.Projects)
                {
                    ct.ThrowIfCancellationRequested();
                    IEnumerable<ISymbol> symbols;
                    try { symbols = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(project, searchName, filter, ct); }
                    catch (Exception ex) when (!(ex is OperationCanceledException)) { continue; }
                    foreach (var symbol in symbols)
                    {
                        var symbolKind = KindOf(symbol);
                        if (kind != null && filter == SymbolFilter.TypeAndMember && !symbolKind.StartsWith(kind.TrimEnd('s'), StringComparison.Ordinal)) continue;
                        if (query.Contains('.') && symbol.ToDisplayString().IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        foreach (var location in symbol.Locations.Where(l => l.IsInSource))
                        {
                            var span = location.GetLineSpan();
                            var key = symbol.ToDisplayString() + "|" + span.Path + "|" + span.StartLinePosition.Line;
                            if (!seen.Add(key)) continue;
                            var score = CodeSearch.Score(symbol.Name, searchName);
                            if (score == 0) score = 30;
                            var container = symbol.ContainingType?.ToDisplayString() ?? symbol.ContainingNamespace?.ToDisplayString();
                            found.Add((score, symbol is INamedTypeSymbol ? 0 : 1,
                                $"{symbolKind} {symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}" +
                                (string.IsNullOrEmpty(container) || container == "<global namespace>" ? "" : " in " + container) +
                                $"  {Relative(root, span.Path)}:{span.StartLinePosition.Line + 1}"));
                        }
                    }
                }
            }
            // The files and C/C++ declarations of the solution as Solution Explorer knows them, also outside the
            // solution folder (a solution generated by CMake or makefiles in a build folder).
            SolutionIndex index = null;
            try { index = GetSolutionIndex(); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { }
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (wantsSymbols && index != null)
            {
                var nativeKind = kind == "type" || kind == "types" ? "type" : kind == "member" || kind == "members" ? "function" : kind;
                foreach (var symbol in index.NativeSymbols(query, max * 2, ct))
                {
                    var isType = symbol.Kind == "class" || symbol.Kind == "struct" || symbol.Kind == "enum" || symbol.Kind == "union" || symbol.Kind == "namespace";
                    if (nativeKind == "type" && !isType) continue;
                    if (nativeKind != null && nativeKind != "type" && !symbol.Kind.StartsWith(nativeKind.TrimEnd('s'), StringComparison.Ordinal)) continue;
                    found.Add((symbol.Score, isType ? 0 : 1, $"{symbol.Kind} {symbol.Name}  {Relative(root, symbol.File)}:{symbol.Line}"));
                }
            }
            if (wantsFiles && index != null)
                foreach (var file in index.FilesLike(query, max))
                    if (listed.Add(file.Path)) found.Add((file.Score, 2, "file " + Relative(root, file.Path)));
            if (wantsFiles && root != null)
                foreach (var file in CodeSearch.Files(root, query, max))
                    if (listed.Add(file.Path)) found.Add((file.Score, 2, "file " + Relative(root, file.Path)));
            if (wantsFiles && index != null)
                foreach (var outside in index.Roots)
                    foreach (var file in CodeSearch.Files(outside, query, max))
                        if (listed.Add(file.Path)) found.Add((file.Score, 2, "file " + file.Path));

            if (found.Count == 0)
                return $"Nothing named like '{query}' in the solution" + (index != null && index.Roots.Count > 0 ? " (also searched " + string.Join(", ", index.Roots) + ")" : "") +
                       ". Try a shorter part of the name or CamelCase initials; Grep searches the text of every file.";
            var best = found.OrderByDescending(f => f.Score).ThenBy(f => f.Order).ThenBy(f => f.Line.Length).Take(max).Select(f => f.Line).ToList();
            return string.Join("\n", best) + (found.Count > max ? $"\n… {found.Count - max} more: be more specific or pass kind." : "");
        }
    }
}
