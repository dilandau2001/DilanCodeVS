using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Ide;
using NativeNavigation = DilanCodeVS.Core.Agent.NativeNavigation;
using EnvDTE;
using EnvDTE80;
using EnvDTE90a;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Project = EnvDTE.Project;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>What the agent can do in Visual Studio beyond editing files: build, debug and navigate.</summary>
    internal sealed partial class AgentTools
    {
        private static readonly Guid BuildPane = new Guid("1BD8A850-02D1-11D1-BEE7-00A0C913D1F8");
        private readonly VsIdeHost _host;
        private readonly DTE2 _dte;
        private readonly VisualStudioWorkspace _workspace;

        private AgentTools(VsIdeHost host, DTE2 dte, VisualStudioWorkspace workspace)
        {
            _host = host;
            _dte = dte;
            _workspace = workspace;
        }

        public static async System.Threading.Tasks.Task<IReadOnlyList<IdeTool>> CreateAsync(AsyncPackage package, VsIdeHost host)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var dte = (DTE2)await package.GetServiceAsync(typeof(DTE));
            var components = (IComponentModel)await package.GetServiceAsync(typeof(SComponentModel));
            Microsoft.Assumes.Present(dte);
            Microsoft.Assumes.Present(components);
            var tools = new AgentTools(host, dte, components.GetService<VisualStudioWorkspace>());
            tools.WatchBuilds();
            tools._tests = TestExplorerBridge.WatchActivity();
            Instance = tools;
            return tools.Describe();
        }

        private IReadOnlyList<IdeTool> Describe()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return CoreTools().Concat(StateTools()).Concat(WaitTools()).Concat(CodeTools()).Concat(TestTools()).Concat(DebuggerTools()).Concat(InfoTools()).Concat(ReviewTools()).Concat(ProfilingTools()).Concat(RefactorTools()).Concat(UiTools()).ToList();
        }

        private IdeTool[] CoreTools() => new[]
        {
            new IdeTool("getSolutionInfo", "Get the open solution: projects, target frameworks, startup project and active configuration.", true,
                (a, ct) => SolutionInfoAsync()),
            new IdeTool("buildSolution",
                "Build the solution (or one project) with Visual Studio's MSBuild and return errors. It is an incremental build, as Visual Studio does after a change: only what changed is compiled again (a clean rebuild takes long in a big solution and is never needed to fix errors: the user does it from Visual Studio if they want one). If the last build failed and no file changed since, it returns that build's errors without building again (force: true builds anyway). Use it instead of 'dotnet build', which fails on .NET Framework, C++ and VSIX projects.",
                false, async (a, ct) =>
                {
                    // A model asked for a full rebuild "to make sure" (gpt-oss did it after each edit): with Visual Studio open the
                    // incremental build gives the same errors in a fraction of the time, so a rebuild is never done for a model.
                    var result = await BuildAsync((string)a["projectName"], false, ct, (bool?)a["force"] ?? false);
                    if ((bool?)a["rebuild"] == true && result is JObject built)
                        built["rebuild"] = "Not a rebuild: an incremental build was done, which compiles everything that changed. A clean rebuild is only done by the user, from Visual Studio.";
                    return result;
                },
                "projectName:string", "force:boolean"),
            new IdeTool("findSymbols", "Search declarations (types and members) in the C#/VB solution by name pattern, using Roslyn.", true,
                (a, ct) => FindSymbolsAsync((string)a["query"], ct), "query:string!"),
            new IdeTool("findReferences", "Find All References (Shift+F12): every use of a symbol in the solution, with the line and the function each " +
                "use is in. C#/VB with Roslyn; C/C++ in the solution's sources. symbolName can be \"Type::name\". Use it instead of Grep to follow a function.", true,
                (a, ct) => FindReferencesAsync((string)a["symbolName"], (string)a["containingType"], ct),
                "symbolName:string!", "containingType:string"),
            new IdeTool("debugStart", "Build and start debugging the startup project. Waits until it stops at a breakpoint or exception, exits, or the wait time elapses.",
                false, (a, ct) => DebugStartAsync((int?)a["waitSeconds"] ?? 30, ct), "waitSeconds:integer"),
            new IdeTool("debugControl", "Control the debugger. action: continue, stepOver, stepInto, stepOut, pause, detach or stop.", false,
                (a, ct) => DebugControlAsync((string)a["action"], (int?)a["waitSeconds"] ?? 30, ct), "action:string!", "waitSeconds:integer"),
            new IdeTool("debugState",
                "Get debugger mode and, when paused, the exception, call stack and local variables. frameIndex selects another stack frame (its index in callStack; 0 = top).",
                true, async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    if ((int?)a["frameIndex"] is int frame) SelectFrame(frame);
                    return DebugState();
                }, "frameIndex:integer"),
            new IdeTool("setBreakpoint",
                "Set or remove a breakpoint (line is 1-based). condition makes it conditional (with whenChanged, it stops when the value of the condition expression has changed since the last hit); logMessage makes a tracepoint that logs to the Output window without stopping.",
                false, (a, ct) => BreakpointAsync((string)a["filePath"], (int)a["line"], (bool?)a["remove"] ?? false, (string)a["condition"], (string)a["logMessage"], (bool?)a["whenChanged"] ?? false),
                "filePath:string!", "line:integer!", "remove:boolean", "condition:string", "logMessage:string", "whenChanged:boolean"),
            // Read-only like the Watch window (no permission asked for each value); assignments, which change the program, are refused.
            new IdeTool("evaluateExpression",
                "Evaluate an expression while the debugger is paused, in the current stack frame or in the frame frameIndex of callStack. " +
                "Like the Watch window: variables, fields, properties and calls; assignments are refused. The members of the value come back expanded " +
                "(depth levels, 1 to 6) with the type's visualizer, so to see inside an object or a container evaluate it and read its members rather than calling its functions " +
                "(the debugger does not apply default arguments or implicit conversions). path goes down by member names as they come back, also those that are not " +
                "expressions (\"[\\\"bands\\\"]\", \"[0]\", \"second\"): {expression: \"*obj.m_value.object\", path: [\"[\\\"bands\\\"]\", \"second\"]}. " +
                "Up to 30 members come back: from skips that many to see the next ones of a long container. A pointer shows the element it points to: " +
                "pointer,N shows N elements; text behind char pointers comes back as text. When it is not valid, the result lists the variables of that frame.",
                true, (a, ct) => EvaluateAsync((string)a["expression"], (int?)a["frameIndex"], (int?)a["depth"] ?? 1, (a["path"] as JArray)?.Select(p => (string)p).ToList(), (int?)a["from"] ?? 0),
                "expression:string!", "frameIndex:integer", "depth:integer", "path:array", "from:integer"),
        };

        // ---------- solution and build ----------

        private IEnumerable<Project> Projects()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var pending = new Stack<Project>();
            foreach (Project project in _dte.Solution.Projects) pending.Push(project);
            var result = new List<Project>();
            while (pending.Count > 0)
            {
                var project = pending.Pop();
                if (project.Kind == ProjectKinds.vsProjectKindSolutionFolder)
                {
                    foreach (ProjectItem item in project.ProjectItems)
                        if (item.SubProject != null) pending.Push(item.SubProject);
                }
                else result.Add(project);
            }
            return result;
        }

        private static string Property(Func<object> read)
        {
            // The available properties depend on the project type.
            try { return read()?.ToString(); }
            catch (Exception) { return null; }
        }

        private async System.Threading.Tasks.Task<JToken> SolutionInfoAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!_dte.Solution.IsOpen) return new JObject { ["solution"] = null, ["folder"] = _host.WorkspaceFolder };

            var build = _dte.Solution.SolutionBuild;
            var configuration = build.ActiveConfiguration as SolutionConfiguration2;
            var projects = new JArray();
            foreach (var project in Projects())
            {
                if (project.Kind == EnvDTE.Constants.vsProjectKindMisc) continue;
                projects.Add(new JObject
                {
                    ["name"] = project.Name,
                    ["path"] = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return project.FullName; }),
                    ["targetFramework"] = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return project.Properties.Item("TargetFrameworkMoniker").Value; }),
                });
            }
            return new JObject
            {
                ["solution"] = _dte.Solution.FullName,
                ["configuration"] = configuration?.Name,
                ["platform"] = configuration?.PlatformName,
                ["startupProjects"] = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return string.Join(", ", ((object[])build.StartupProjects).Cast<string>()); }),
                ["projects"] = projects,
            };
        }

        /// <summary>
        /// A debug session left running (often paused at a breakpoint after debugTest) blocks building and running the
        /// tests: the run waits for ever. It is stopped first; the note says so, or null if nothing was being debugged.
        /// </summary>
        internal async System.Threading.Tasks.Task<string> EndDebuggingAsync(CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var debugger = _dte.Debugger;
            if (debugger.CurrentMode == dbgDebugMode.dbgDesignMode) return null;
            var where = debugger.CurrentMode == dbgDebugMode.dbgBreakMode ? " (paused in " + debugger.CurrentStackFrame?.FunctionName + ")" : "";
            debugger.Stop(false);
            for (var i = 0; i < 60; i++)
            {
                await System.Threading.Tasks.Task.Delay(250, ct);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                if (_dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode) break;
            }
            return "The debug session" + where + " was stopped first: while it runs, the build and the tests wait.";
        }

        private static JToken WithNote(JToken result, string note)
        {
            if (note != null && result is JObject o) o["debugSessionStopped"] = note;
            return result;
        }

        private async System.Threading.Tasks.Task<JToken> BuildAsync(string projectName, bool rebuild, CancellationToken ct, bool force = false)
        {
            if (!rebuild && !force && await LastFailedBuildAsync(ct) is JObject last) return last;
            var stopped = await EndDebuggingAsync(ct);
            return WithNote(await BuildOnlyAsync(projectName, rebuild, ct, force), stopped);
        }

        private async System.Threading.Tasks.Task<JToken> BuildOnlyAsync(string projectName, bool rebuild, CancellationToken ct, bool force = false)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (!_dte.Solution.IsOpen) throw new InvalidOperationException("No solution is open. Build from the shell instead.");
            var build = _dte.Solution.SolutionBuild;
            // A build the user started: its result is the answer, once it ends.
            if (build.BuildState == vsBuildState.vsBuildStateInProgress)
            {
                await WaitForBuildAsync(ct, cancelOnStop: false);
                if (await LastFailedBuildAsync(ct) is JObject running) return running;
            }
            if (!rebuild && !force && await LastFailedBuildAsync(ct) is JObject last) return last;
            _host.SaveAll();

            if (rebuild)
            {
                build.Clean(false);
                await WaitForBuildAsync(ct);
            }
            if (string.IsNullOrEmpty(projectName))
            {
                build.Build(false);
            }
            else
            {
                var project = Projects().FirstOrDefault(p =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return string.Equals(p.Name, projectName, StringComparison.OrdinalIgnoreCase);
                }) ?? throw new ArgumentException("Project not found: " + projectName);
                var configuration = (SolutionConfiguration2)build.ActiveConfiguration;
                build.BuildProject(configuration.Name + "|" + configuration.PlatformName, project.UniqueName, false);
            }
            await WaitForBuildAsync(ct);
            return BuildResult(projectName);
        }

        private JObject BuildResult(string projectName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var failed = _dte.Solution.SolutionBuild.LastBuildInfo;
            var output = BuildOutput();
            var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            var errors = lines.Where(l => l.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) >= 0
                    || l.IndexOf(": fatal error ", StringComparison.OrdinalIgnoreCase) >= 0)
                .Distinct().Take(60).ToList();
            var result = new JObject
            {
                ["succeeded"] = failed == 0,
                ["failedProjects"] = failed,
                ["errors"] = new JArray(errors),
            };
            if (failed != 0) result["outputTail"] = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 40)));
            if (!string.IsNullOrEmpty(projectName))
            {
                // A small model takes "succeeded" for the whole solution and never sees the errors of the other projects (the tests).
                var others = Projects().Select(p =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return p.Name;
                }).Where(n => !string.Equals(n, projectName, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
                if (others.Count > 0)
                    result["note"] = $"Only {projectName} (and the projects it uses) was built. Not checked: {string.Join(", ", others)}. " +
                                     "To know whether the whole solution builds, call buildSolution without projectName.";
            }
            return result;
        }

        // When the last build or rebuild ended (UTC), from Visual Studio's events: the user's builds count too.
        private DateTime? _buildDone;
        private DateTime? _buildStarted;
        private BuildEvents _buildEvents;

        private void WatchBuilds()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // The events object must be kept, or the COM wrapper is collected and the events stop.
            _buildEvents = _dte.Events.BuildEvents;
            _buildEvents.OnBuildBegin += (scope, action) => { _buildDone = null; _buildStarted = DateTime.UtcNow; };
            _buildEvents.OnBuildDone += (scope, action) =>
                _buildDone = action == vsBuildAction.vsBuildActionBuild || action == vsBuildAction.vsBuildActionRebuildAll ? DateTime.UtcNow : (DateTime?)null;
        }

        /// <summary>
        /// The errors of the last build when it failed and nothing changed since (no unsaved document, no file of the solution
        /// written after it): building again would only give the same errors. Null when a build is needed.
        /// </summary>
        private async System.Threading.Tasks.Task<JObject> LastFailedBuildAsync(CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (!_dte.Solution.IsOpen || !(_buildDone is DateTime done)) return null;
            var build = _dte.Solution.SolutionBuild;
            if (build.BuildState != vsBuildState.vsBuildStateDone || build.LastBuildInfo == 0) return null;
            foreach (EnvDTE.Document document in _dte.Documents)
                if (!document.Saved) return null;
            var files = GetSolutionIndex()?.Files;
            if (files == null) return null;
            var projects = Projects().Select(p =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try { return p.FullName; } catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
            }).Where(f => !string.IsNullOrEmpty(f)).ToList();
            await System.Threading.Tasks.TaskScheduler.Default;
            // A second of slack: the file times and the event are not taken at the same instant.
            var since = done.AddSeconds(-1);
            foreach (var file in files.Concat(projects))
            {
                ct.ThrowIfCancellationRequested();
                try { if (File.GetLastWriteTimeUtc(file) > since) return null; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { }
            }
            // The index can be older than a file just created (an SDK project compiles every file in its folder): the project
            // folders are looked at too, without their build output.
            if (ChangedUnder(projects.Select(Path.GetDirectoryName).Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase), since, ct)) return null;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var result = BuildResult(null);
            result["reused"] = $"Not built again: the build that ended at {done.ToLocalTime():HH:mm:ss} failed and no file changed since, so these are its errors. " +
                               "Fix them and call buildSolution again (force: true builds anyway).";
            return result;
        }

        private static readonly HashSet<string> NotSource = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "bin", "obj", ".vs", ".git", "node_modules", "packages", "TestResults" };

        /// <summary>Whether a file under those folders (not build output) was written after that time.</summary>
        internal static bool ChangedUnder(IEnumerable<string> folders, DateTime sinceUtc, CancellationToken ct)
        {
            var pending = new Stack<string>(folders);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var looked = 0;
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var folder = pending.Pop();
                if (!seen.Add(folder)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder))
                    {
                        if (File.GetLastWriteTimeUtc(file) > sinceUtc) return true;
                        // A huge tree: building is cheaper than looking at all of it.
                        if (++looked > 20000) return true;
                    }
                    foreach (var sub in Directory.EnumerateDirectories(folder))
                        if (!NotSource.Contains(Path.GetFileName(sub))) pending.Push(sub);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException) { }
            }
            return false;
        }

        private async Task WaitForBuildAsync(CancellationToken ct, bool cancelOnStop = true)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            while (_dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateInProgress)
            {
                // A build the user started is theirs: stopping the agent does not cancel it.
                if (ct.IsCancellationRequested && !cancelOnStop) ct.ThrowIfCancellationRequested();
                if (ct.IsCancellationRequested)
                {
                    _dte.ExecuteCommand("Build.Cancel");
                    ct.ThrowIfCancellationRequested();
                }
                await Task.Delay(300);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            }
        }

        private string BuildOutput()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (OutputWindowPane pane in _dte.ToolWindows.OutputWindow.OutputWindowPanes)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!Guid.TryParse(pane.Guid, out var id) || id != BuildPane) continue;
                var document = pane.TextDocument;
                return document.StartPoint.CreateEditPoint().GetText(document.EndPoint);
            }
            return "";
        }

        // ---------- symbols (Roslyn) ----------

        private async System.Threading.Tasks.Task<List<ISymbol>> DeclarationsAsync(string pattern, CancellationToken ct, bool exact)
        {
            var found = new List<ISymbol>();
            var seen = new HashSet<string>();
            foreach (var project in _workspace.CurrentSolution.Projects)
            {
                var symbols = exact
                    ? await SymbolFinder.FindSourceDeclarationsAsync(project, pattern, false, ct)
                    : await SymbolFinder.FindSourceDeclarationsWithPatternAsync(project, pattern, ct);
                foreach (var symbol in symbols)
                {
                    if (seen.Add(symbol.ToDisplayString())) found.Add(symbol);
                }
                if (found.Count >= 50) break;
            }
            return found.Take(50).ToList();
        }

        private static JObject Describe(Location location)
        {
            var span = location.GetLineSpan();
            var line = span.StartLinePosition.Line;
            var text = location.SourceTree?.GetText().Lines[line].ToString().Trim();
            return new JObject { ["file"] = span.Path, ["line"] = line + 1, ["text"] = text };
        }

        private async System.Threading.Tasks.Task<JToken> FindSymbolsAsync(string query, CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var symbols = await DeclarationsAsync(query, ct, false);
            return new JArray(symbols.Select(s => new JObject
            {
                ["symbol"] = s.ToDisplayString(),
                ["kind"] = s.Kind.ToString(),
                ["declarations"] = new JArray(s.Locations.Where(l => l.IsInSource).Select(Describe)),
            }));
        }

        private async System.Threading.Tasks.Task<JToken> FindReferencesAsync(string name, string containingType, CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var symbols = (await DeclarationsAsync(name, ct, true))
                .Where(s => containingType == null || s.ContainingType?.Name == containingType)
                .Take(5);
            var result = new JArray();
            foreach (var symbol in symbols)
            {
                var references = await SymbolFinder.FindReferencesAsync(symbol, _workspace.CurrentSolution, ct);
                var locations = references.SelectMany(r => r.Locations).Take(100).Select(l => Describe(l.Location));
                result.Add(new JObject { ["symbol"] = symbol.ToDisplayString(), ["references"] = new JArray(locations) });
            }
            if (result.Count > 0) return result;
            // C and C++: Roslyn does not see them.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var files = GetSolutionIndex()?.Files;
            await System.Threading.Tasks.TaskScheduler.Default;
            var native = NativeNavigation.References(files, name, containingType, 150, ct);
            return native.Count == 0 ? (JToken)result : new JObject
            {
                ["symbol"] = name,
                ["note"] = "C/C++: found in the solution's sources (comments and strings left out), as Find All References (Shift+F12) lists them; " +
                           "\"in\" is the function each use is in.",
                ["references"] = Hits(native),
            };
        }

        // ---------- depurador ----------

        private async System.Threading.Tasks.Task<JToken> DebugStartAsync(int waitSeconds, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) throw new InvalidOperationException("Already debugging; use debugControl.");

            // Building first avoids the modal dialog "there were build errors, continue?".
            var build = await BuildAsync(null, false, ct);
            if (!(bool)build["succeeded"]) return build;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            _dte.Debugger.Go(false);
            return await WaitForDebuggerAsync(waitSeconds, true, ct);
        }

        private async System.Threading.Tasks.Task<JToken> DebugControlAsync(string action, int waitSeconds, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var debugger = _dte.Debugger;
            if (debugger.CurrentMode == dbgDebugMode.dbgDesignMode) throw new InvalidOperationException("Not debugging.");
            if (action == "stop")
            {
                debugger.Stop(false);
                return new JObject { ["mode"] = "stopped" };
            }
            if (action == "detach")
            {
                debugger.DetachAll();
                return new JObject { ["mode"] = "detached" };
            }
            if (action == "pause")
            {
                if (debugger.CurrentMode == dbgDebugMode.dbgRunMode) debugger.Break(false);
                return await WaitForDebuggerAsync(waitSeconds, false, ct);
            }
            if (debugger.CurrentMode != dbgDebugMode.dbgBreakMode) throw new InvalidOperationException("The program is running, not paused.");
            switch (action)
            {
                case "continue": debugger.Go(false); break;
                case "stepOver": debugger.StepOver(false); break;
                case "stepInto": debugger.StepInto(false); break;
                case "stepOut": debugger.StepOut(false); break;
                default: throw new ArgumentException("Unknown action: " + action);
            }
            return await WaitForDebuggerAsync(waitSeconds, false, ct);
        }

        private async System.Threading.Tasks.Task<JToken> WaitForDebuggerAsync(int waitSeconds, bool starting, CancellationToken ct)
        {
            var limit = DateTime.UtcNow.AddSeconds(Math.Max(1, Math.Min(waitSeconds, 600)));
            var started = !starting;
            do
            {
                await Task.Delay(300, ct);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                var mode = _dte.Debugger.CurrentMode;
                if (mode != dbgDebugMode.dbgDesignMode) started = true;
                if (mode == dbgDebugMode.dbgBreakMode || (started && mode == dbgDebugMode.dbgDesignMode)) break;
            } while (DateTime.UtcNow < limit);
            return DebugState();
        }

        private JObject DebugState()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var debugger = _dte.Debugger;
            if (debugger.CurrentMode == dbgDebugMode.dbgDesignMode) return new JObject { ["mode"] = "notDebugging" };
            if (debugger.CurrentMode == dbgDebugMode.dbgRunMode) return new JObject { ["mode"] = "running" };

            var state = new JObject { ["mode"] = "paused", ["reason"] = debugger.LastBreakReason.ToString() };
            if (debugger.LastBreakReason == dbgEventReason.dbgEventReasonBreakpoint || debugger.LastBreakReason == dbgEventReason.dbgEventReasonStep)
                state["note"] = Core.Agent.DebuggerText.StoppedBeforeLine;
            var exception = debugger.GetExpression("$exception", false, 2000);
            if (exception.IsValidValue) state["exception"] = exception.Type + ": " + Truncate(exception.Value);
            // A crash in the standard library of a program that mixes debug and release builds: say so, it is not a bug of the code.
            if (debugger.LastBreakReason == dbgEventReason.dbgEventReasonExceptionThrown || debugger.LastBreakReason == dbgEventReason.dbgEventReasonExceptionNotHandled)
            {
                try
                {
                    foreach (OutputWindowPane pane in _dte.ToolWindows.OutputWindow.OutputWindowPanes)
                    {
                        if (!Guid.TryParse(pane.Guid, out var id) || id != DebugPane) continue;
                        var text = pane.TextDocument.StartPoint.CreateEditPoint().GetText(pane.TextDocument.EndPoint);
                        if (Core.Agent.DebuggerText.MixedRuntimes(text) is string mixed) state["runtimes"] = mixed;
                        break;
                    }
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is ArgumentException || ex is InvalidOperationException) { }
            }

            ThreadHelper.ThrowIfNotOnUIThread();
            var stack = new JArray();
            if (debugger.CurrentThread != null)
            {
                foreach (EnvDTE.StackFrame frame in debugger.CurrentThread.StackFrames)
                {
                    var item = new JObject { ["index"] = stack.Count, ["function"] = frame.FunctionName };
                    if (frame is StackFrame2 detail && !string.IsNullOrEmpty(detail.FileName))
                    {
                        item["file"] = detail.FileName;
                        item["line"] = (int)detail.LineNumber;
                    }
                    stack.Add(item);
                    if (stack.Count >= 40) break;
                }
            }
            state["callStack"] = Core.Agent.DebuggerText.CollapseRuns(stack);

            var locals = new JArray();
            if (debugger.CurrentStackFrame != null)
            {
                foreach (Expression local in debugger.CurrentStackFrame.Locals)
                {
                    locals.Add(new JObject { ["name"] = local.Name, ["type"] = local.Type, ["value"] = Truncate(local.Value) });
                    if (locals.Count >= 50) break;
                }
            }
            state["locals"] = locals;
            return state;
        }

        private static string Truncate(string value) => value != null && value.Length > 300 ? value.Substring(0, 300) + "…" : value;

        private async System.Threading.Tasks.Task<JToken> BreakpointAsync(string filePath, int line, bool remove, string condition, string logMessage, bool whenChanged)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!File.Exists(filePath)) throw new FileNotFoundException("File not found: " + filePath);
            if (!remove)
            {
                var added = string.IsNullOrEmpty(condition)
                    ? _dte.Debugger.Breakpoints.Add(File: filePath, Line: line)
                    : _dte.Debugger.Breakpoints.Add(File: filePath, Line: line, Condition: condition,
                        ConditionType: whenChanged ? dbgBreakpointConditionType.dbgBreakpointConditionTypeWhenChanged
                            : dbgBreakpointConditionType.dbgBreakpointConditionTypeWhenTrue);
                if (!string.IsNullOrEmpty(logMessage))
                {
                    foreach (Breakpoint2 tracepoint in added)
                    {
                        tracepoint.Message = logMessage;
                        tracepoint.BreakWhenHit = false;
                    }
                    return $"Tracepoint set at {filePath}:{line}";
                }
                return $"Breakpoint set at {filePath}:{line}";
            }
            var removed = 0;
            foreach (Breakpoint breakpoint in _dte.Debugger.Breakpoints.Cast<Breakpoint>().ToList())
            {
                // The same file written with / or \ or another case is the same breakpoint.
                if (breakpoint.FileLine != line || !string.Equals(Path.GetFullPath(breakpoint.File), Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase)) continue;
                breakpoint.Delete();
                removed++;
            }
            return $"Removed {removed} breakpoint(s)";
        }

        /// <summary>The children of a value read one by one by index: enumerating the collection reads every child (millions for a bad pointer).</summary>
        private sealed class Children
        {
            private readonly Expressions _all;
            private readonly List<Expression> _read = new List<Expression>();
            public int Count { get; private set; }

            public Children(Expression value)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    _all = value.DataMembers;
                    Count = _all?.Count ?? 0;
                }
                catch { Count = 0; }
            }

            /// <summary>The i-th child (1-based), or null.</summary>
            public Expression this[int i]
            {
                get
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    while (_read.Count < i && _read.Count < Count)
                    {
                        try { _read.Add(_all.Item(_read.Count + 1)); }
                        catch { Count = _read.Count; }
                    }
                    return i <= _read.Count ? _read[i - 1] : null;
                }
            }
        }

        /// <summary>A base class part with nothing in it (it only adds a level).</summary>
        private static bool IsEmptyBase(Expression child)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (child.Name != child.Type && !(child.Name.Contains("::") && child.Name.IndexOf(' ') < 0 && child.Value == "{...}")) return false;
            return new Children(child).Count == 0;
        }

        /// <summary>What expanding a value may still spend, and how to evaluate an expression on the way.</summary>
        private sealed class Reading
        {
            public int Budget = 150;
            public DateTime Deadline = DateTime.UtcNow.AddSeconds(15);
            public Func<string, Expression> Eval;

            /// <summary>The value of an expression, or null when it is not valid.</summary>
            public Expression Try(string expression)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (Eval == null || expression == null || DateTime.UtcNow > Deadline) return null;
                try
                {
                    var value = Eval(expression);
                    return value != null && value.IsValidValue ? value : null;
                }
                catch { return null; }
            }
        }

        private const int Shown = 30;

        /// <summary>
        /// The members of a value as the Watch window expands them, a few levels deep and not too many, within a time
        /// limit: without a visualizer, the raw members of a type (a union of pointers read as containers) can take minutes.
        /// Levels that hold a single member do not count towards depth, and in a tagged union (a member says "object" and
        /// another holds one called object) only the member the tag names is expanded: the others are the same bytes read wrong.
        /// What the debugger shows badly whatever the type is read another way when the expression is known: the text a char
        /// pointer points to, and the elements of a pointer next to a member that counts them.
        /// </summary>
        private static JArray Members(Expression value, int depth, Reading reading, out string text, string only = null, string expression = null, int from = 0, bool part = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            text = null;
            var members = new JArray();
            if (reading.Budget <= 0 || DateTime.UtcNow > reading.Deadline) return members;
            // A char pointer shows its first character only: the text is read as an array, which the debugger writes as text.
            var element = Core.Agent.DebuggerText.CharPointerElement(value.Type);
            if (element != null && expression != null)
            {
                var read = reading.Try(Core.Agent.DebuggerText.TextBehind(expression, element, 128));
                if (read != null)
                {
                    var quoted = Core.Agent.DebuggerText.Unquote(read.Value);
                    if (quoted != null) { text = Core.Agent.DebuggerText.UnescapeText(quoted); return members; }
                    Members(read, 1, reading, out var behind);
                    if (behind != null) { text = behind; return members; }
                }
            }
            // At the last level only a text is still worth reading: its value is "{...}" otherwise.
            if (depth <= 0 && (value.Type ?? "").IndexOf("string", StringComparison.Ordinal) < 0 && !Core.Agent.DebuggerText.IsCharArray(value.Type)) return members;
            var children = new Children(value);
            var count = children.Count;
            if (count == 0) return members;
            var chars = new List<(string, string, string)>();
            for (var i = 1; i <= Math.Min(count, 31); i++)
            {
                var child = children[i];
                if (child == null) break;
                if (Core.Agent.DebuggerText.IsPlumbing(child.Name)) continue;
                chars.Add((child.Name, child.Type, child.Value));
            }
            if (chars.Count > 0 && Core.Agent.DebuggerText.TextOf(chars, value.Type) != null)
            {
                for (var i = 32; i <= Math.Min(count, 300) && DateTime.UtcNow < reading.Deadline; i++)
                {
                    var child = children[i];
                    if (child == null) break;
                    chars.Add((child.Name, child.Type, child.Value));
                }
                text = Core.Agent.DebuggerText.TextOf(chars, value.Type);
                return members;
            }
            if (depth <= 0) return members;

            var kids = new List<Expression>();
            var more = 0;
            var skipped = 0;
            for (var i = 1; i <= count; i++)
            {
                var child = children[i];
                if (child == null) break;
                if (Core.Agent.DebuggerText.IsPlumbing(child.Name) || IsEmptyBase(child)) continue;
                if (skipped < from) { skipped++; continue; }
                if (kids.Count >= Shown) { more = count - i + 1; break; }
                kids.Add(child);
            }
            // An object of a derived type seen through its base: its real class, from RTTI, and its members as that class.
            Expression table = null;
            if (!part && !(value.Type ?? "").StartsWith("std::", StringComparison.Ordinal))
                foreach (var kid in kids)
                    if (kid.Name == "__vfptr") table = kid;
            string real = null;
            if (table != null)
            {
                real = DynamicType(reading, Core.Agent.DebuggerText.Address(table.Value));
                var address = (value.Type ?? "").TrimEnd().EndsWith("*", StringComparison.Ordinal) ? Core.Agent.DebuggerText.Address(value.Value)
                    : expression != null ? $"&({expression})" : null;
                if (real != null && address != null && real != Core.Agent.DebuggerText.ClassOf(value.Type))
                {
                    var cast = $"(({real}*){address})";
                    var derived = reading.Try("*" + cast);
                    if (derived != null)
                    {
                        var shown = Members(derived, depth, reading, out text, only, cast, from, true);
                        shown.Insert(0, new JObject { ["realType"] = real, ["note"] = $"declared as {Core.Agent.DebuggerText.ShortType(value.Type)} but it is a {real}: these are its members (evaluate *(({real}*)pointer) for more)" });
                        return shown;
                    }
                }
            }
            if (from > 0 && kids.Count == 0) { members.Add(new JObject { ["more"] = $"nothing from {from}: it has {skipped} members" }); return members; }
            // The member the tag of a tagged union names, alone.
            var tags = new List<string>();
            Expression named = null;
            Expression counter = null;
            var counters = 0;
            foreach (var kid in kids)
            {
                if (only != null && kid.Name == only) named = kid;
                var shown = kid.Value;
                if (Core.Agent.DebuggerText.LooksLikeTag(shown)) tags.Add(shown);
                if (Core.Agent.DebuggerText.IsCountName(kid.Name) && Core.Agent.DebuggerText.Count(kid.Type, kid.Value) != null) { counter = kid; counters++; }
            }
            if (counters != 1) counter = null;
            if (named != null) { kids = new List<Expression> { named }; tags.Clear(); }
            var tag = tags.Count == 1 ? tags[0] : null;
            // A level with a single member does not count: json → m_data → m_value would take the whole depth.
            var next = kids.Count == 1 ? depth : depth - 1;
            var polymorphic = false;
            foreach (var child in kids)
            {
                if (reading.Budget-- <= 0) { members.Add(new JObject { ["more"] = "not shown: too many members; evaluate a member's path to see it" }); break; }
                if (DateTime.UtcNow > reading.Deadline) { members.Add(new JObject { ["more"] = "not read: the time to expand the value ran out; evaluate a member's path to see it" }); break; }
                var item = new JObject { ["name"] = child.Name, ["type"] = Core.Agent.DebuggerText.ShortType(child.Type), ["value"] = Truncate(child.Value) };
                members.Add(item);
                // The table of virtual functions is addresses: it only says that the object may be of a derived type.
                if (child.Name == "__vfptr") { polymorphic = true; continue; }
                var path = Core.Agent.DebuggerText.Member(expression, value.Type, child.Name);
                JArray inner = null;
                string childText = null;
                if (counter != null && child != counter && path != null && Core.Agent.DebuggerText.IsDataPointer(child.Type, child.Name))
                {
                    // A pointer and the member that counts its elements: the elements, as the Watch window shows "data,count".
                    var n = Core.Agent.DebuggerText.Count(counter.Type, counter.Value) ?? 0;
                    var array = n > 0 ? reading.Try($"{path},{Math.Min(n, Shown)}") : null;
                    if (array != null)
                    {
                        inner = Members(array, Math.Max(next, 1), reading, out childText);
                        item["value"] = $"{child.Value} ({n} elements, counted by {counter.Name})";
                        if (n > Shown) inner.Add(new JObject { ["more"] = $"{n - Shown} more not shown: evaluate {path},{n} with from={Shown} for the next ones" });
                    }
                }
                // A base class part is the same object: its real type was already looked at.
                var basePart = child.Name == child.Type || (child.Name.Contains("::") && child.Name.IndexOf(' ') < 0);
                if (inner == null) inner = Members(child, next, reading, out childText, tag, path, 0, basePart);
                if (childText != null) item["value"] = Truncate(JsonConvert.ToString(childText));
                else if (inner.Count > 0) item["members"] = inner;
                var note = Note(child.Type, inner);
                if (note != null) item["note"] = note;
            }
            // Not for the library's own parts (a shared_ptr's control block): only for the program's types.
            if (polymorphic && real == null && !part && !(value.Type ?? "").StartsWith("std::", StringComparison.Ordinal))
                members.Add(new JObject { ["note"] = "it has virtual functions, so it may be an object of a derived type with more members: the debugger shows the declared type. " +
                                                     "Find the derived types (typeHierarchy) and cast to the one it is, e.g. (Derived*)pointer." });
            if (more > 0) members.Add(new JObject { ["more"] = $"{more} more not shown: evaluate the same with from={from + Shown} for the next ones" });
            return members;
        }

        /// <summary>
        /// The real class of an object with virtual functions, from the RTTI its table of virtual functions points to (MSVC):
        /// the Complete Object Locator just before the table names the type descriptor, whose name is the decorated class.
        /// </summary>
        private static string DynamicType(Reading reading, string table)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var locator = reading.Try($"*(int(*)[6])((void**){table})[-1]");
            if (locator == null) return null;
            var fields = new Children(locator);
            var numbers = new List<long>();
            for (var i = 1; i <= Math.Min(fields.Count, 6); i++)
            {
                var field = fields[i];
                if (field == null || !long.TryParse(field.Value, out var number)) return null;
                numbers.Add(number);
            }
            if (numbers.Count < 6) return null;
            // 64 bits: offsets from the module's start (the locator knows its own); 32 bits: the descriptor's address.
            var descriptor = numbers[0] == 1
                ? $"((_TypeDescriptor*)((char*)((void**){table})[-1] - {numbers[5]} + {numbers[3]}))"
                : $"(*(_TypeDescriptor**)((char*)((void**){table})[-1] + 12))";
            var name = reading.Try($"*(char(*)[128])({descriptor})->name");
            if (name == null) return null;
            var decorated = Core.Agent.DebuggerText.Unquote(name.Value);
            if (decorated == null) Members(name, 1, reading, out decorated);
            return Core.Agent.DebuggerText.ClassFromRtti(decorated);
        }

        /// <summary>What a value the debugger cannot show by itself needs, said for the model: a void pointer, a pointer to one element of what may be an array.</summary>
        private static string Note(string type, JArray members)
        {
            if (Core.Agent.DebuggerText.IsUntyped(type))
                return "an untyped pointer: cast it to the type it points to, e.g. (MyType*)pointer, or read its bytes with *(unsigned char(*)[32])pointer.";
            if (Core.Agent.DebuggerText.IsDataPointer(type) && members != null && members.Count == 1 && (string)members[0]["name"] == "")
                return "a pointer shows the one element it points to; if it is the start of an array, evaluate pointer,N to see N elements.";
            return null;
        }

        /// <summary>Goes down from a value by member names, as they came back (also "[\"key\"]" and "[0]", which are not expressions).</summary>
        private static Expression Walk(Expression value, IList<string> path, out string error)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            error = null;
            var current = value;
            var walked = new List<string>();
            foreach (var step in path)
            {
                var name = (step ?? "").Trim();
                var children = new Children(current);
                var names = new List<string>();
                Expression found = null;
                    for (var i = 1; i <= Math.Min(children.Count, 5000) && found == null; i++)
                {
                    var child = children[i];
                    if (child == null) break;
                    if (child.Name == name || child.Name == "[" + name + "]" || child.Name == "[\"" + name + "\"]" || child.Name.Trim('"') == name.Trim('"')) found = child;
                    else if (names.Count < 40 && !Core.Agent.DebuggerText.IsPlumbing(child.Name)) names.Add(child.Name);
                }
                if (found == null)
                {
                    error = $"{(walked.Count == 0 ? "The value" : string.Join(" > ", walked))} has no member {name}. Its members: {string.Join(", ", names)}";
                    return null;
                }
                walked.Add(found.Name);
                current = found;
            }
            return current;
        }

        private async System.Threading.Tasks.Task<JToken> EvaluateAsync(string expression, int? frameIndex, int depth = 1, IList<string> path = null, int from = 0)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var debugger = _dte.Debugger;
            if (debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                throw new InvalidOperationException("The debugger is not paused" + (debugger.CurrentMode == dbgDebugMode.dbgRunMode ? " (it is running: wait for a breakpoint, or debugControl pause)." : " (nothing is being debugged: debugTest starts a test)."));
            if (Core.Agent.DebuggerText.IsAssignment(expression))
                throw new InvalidOperationException("Assignments are not evaluated: they would change the program being debugged. Evaluate the value instead.");
            if (Core.Agent.DebuggerText.ChangingCall(expression) is string call)
                throw new InvalidOperationException($"Not evaluated: it calls {call}(), a function of the program, which would run inside the program being debugged and change it "
                    + "(objects created, files written, work done twice). Read the values instead: the variables and their members (with path and depth), "
                    + "or let the program run it (debugControl stepOver or stepInto) and look at the result.");

            EnvDTE.StackFrame original = null;
            if (frameIndex != null)
            {
                var frames = debugger.CurrentThread?.StackFrames.Cast<EnvDTE.StackFrame>().ToList() ?? new List<EnvDTE.StackFrame>();
                if (frameIndex < 0 || frameIndex >= frames.Count)
                    throw new ArgumentException($"frameIndex {frameIndex} is not in the call stack (0 to {frames.Count - 1}).");
                original = debugger.CurrentStackFrame;
                debugger.CurrentStackFrame = frames[frameIndex.Value];
            }
            try
            {
                var result = debugger.GetExpression(expression, false, 5000);
                if (result.IsValidValue && path != null && path.Count > 0)
                {
                    var target = Walk(result, path, out var error);
                    if (target == null) return new JObject { ["valid"] = false, ["expression"] = expression, ["path"] = new JArray(path), ["value"] = error };
                    result = target;
                }
                var answer = new JObject { ["valid"] = result.IsValidValue, ["type"] = Core.Agent.DebuggerText.ShortType(result.Type), ["value"] = Truncate(result.Value) };
                if (result.IsValidValue)
                {
                    var reading = new Reading { Eval = e => { ThreadHelper.ThrowIfNotOnUIThread(); return debugger.GetExpression(e, false, 3000); } };
                    // Members go on from the expression (to read char pointers and counted pointers), unless a path took a different way.
                    var known = path == null || path.Count == 0 ? expression : null;
                    var members = Members(result, Math.Max(1, Math.Min(depth, 6)), reading, out var text, null, known, Math.Max(0, from));
                    if (text != null) answer["value"] = Truncate(JsonConvert.ToString(text));
                    else if (members.Count > 0) answer["members"] = members;
                    else if (result.Value == "{...}" && from == 0) answer["value"] = "{} (empty: nothing in it)";
                    // A filled value is not a real pointer: its "members" and the polymorphic note only mislead.
                    var note = Core.Agent.DebuggerText.FillNote(result.Value) ?? Note(result.Type, members);
                    if (note != null) answer["note"] = note;
                }
                else
                {
                    var why = Core.Agent.DebuggerText.HintFor(result.Value);
                    // Without this the model guesses other names again and again: where it looked and what is there.
                    var frame = debugger.CurrentStackFrame;
                    answer["frame"] = frame?.FunctionName;
                    var names = new JArray();
                    if (frame != null)
                        foreach (Expression local in frame.Locals)
                        {
                            names.Add(local.Name);
                            if (names.Count >= 40) break;
                        }
                    answer["variablesInFrame"] = names;
                    answer["hint"] = why ?? "Use one of these names, or frameIndex to evaluate in another frame of callStack (debugState lists them).";
                    // Slower but it gives what was asked: the longest part the debugger can evaluate, expanded (the value is among its members).
                    foreach (var part in Core.Agent.DebuggerText.Candidates(expression, names.Select(n => (string)n)))
                    {
                        var partial = debugger.GetExpression(part, false, 5000);
                        if (!partial.IsValidValue) continue;
                        var members = Members(partial, 3, new Reading { Eval = e => { ThreadHelper.ThrowIfNotOnUIThread(); return debugger.GetExpression(e, false, 3000); } }, out var partText, null, part);
                        var fallback = new JObject { ["expression"] = part, ["type"] = Core.Agent.DebuggerText.ShortType(partial.Type), ["value"] = Truncate(partText != null ? JsonConvert.ToString(partText) : partial.Value) };
                        if (partText == null && members.Count > 0) fallback["members"] = members;
                        answer["fallback"] = fallback;
                        answer["hint"] = $"The debugger could not evaluate the whole expression, so here is {part} expanded three levels: look for the value in its members; " +
                                         "to go deeper, evaluate it again with path (the member names that came back) and depth. Do not call functions on it.";
                        break;
                    }
                }
                return answer;
            }
            finally
            {
                if (original != null) debugger.CurrentStackFrame = original;
            }
        }
    }
}
