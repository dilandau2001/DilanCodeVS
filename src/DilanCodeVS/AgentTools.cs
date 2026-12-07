using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Ide;
using EnvDTE;
using EnvDTE80;
using EnvDTE90a;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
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
            Instance = tools;
            return tools.Describe();
        }

        private IReadOnlyList<IdeTool> Describe()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return CoreTools().Concat(StateTools()).Concat(CodeTools()).Concat(TestTools()).Concat(DebuggerTools()).Concat(InfoTools()).Concat(ReviewTools()).Concat(ProfilingTools()).Concat(RefactorTools()).Concat(UiTools()).ToList();
        }

        private IdeTool[] CoreTools() => new[]
        {
            new IdeTool("getSolutionInfo", "Get the open solution: projects, target frameworks, startup project and active configuration.", true,
                (a, ct) => SolutionInfoAsync()),
            new IdeTool("buildSolution",
                "Build the solution (or one project) with Visual Studio's MSBuild and return errors. Use it instead of 'dotnet build', which fails on .NET Framework, C++ and VSIX projects.",
                false, (a, ct) => BuildAsync((string)a["projectName"], (bool?)a["rebuild"] ?? false, ct),
                "projectName:string", "rebuild:boolean"),
            new IdeTool("findSymbols", "Search declarations (types and members) in the C#/VB solution by name pattern, using Roslyn.", true,
                (a, ct) => FindSymbolsAsync((string)a["query"], ct), "query:string!"),
            new IdeTool("findReferences", "Find every reference to a C#/VB symbol in the solution, using Roslyn.", true,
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
            new IdeTool("evaluateExpression", "Evaluate an expression in the current stack frame while the debugger is paused.", false,
                (a, ct) => EvaluateAsync((string)a["expression"]), "expression:string!"),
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

        private async System.Threading.Tasks.Task<JToken> BuildAsync(string projectName, bool rebuild, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (!_dte.Solution.IsOpen) throw new InvalidOperationException("No solution is open. Build from the shell instead.");
            var build = _dte.Solution.SolutionBuild;
            if (build.BuildState == vsBuildState.vsBuildStateInProgress) throw new InvalidOperationException("A build is already running.");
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
            var failed = build.LastBuildInfo;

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

        private async Task WaitForBuildAsync(CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            while (_dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateInProgress)
            {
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
            return result;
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
            var exception = debugger.GetExpression("$exception", false, 2000);
            if (exception.IsValidValue) state["exception"] = exception.Type + ": " + Truncate(exception.Value);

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
                if (breakpoint.FileLine != line || !string.Equals(breakpoint.File, filePath, StringComparison.OrdinalIgnoreCase)) continue;
                breakpoint.Delete();
                removed++;
            }
            return $"Removed {removed} breakpoint(s)";
        }

        private async System.Threading.Tasks.Task<JToken> EvaluateAsync(string expression)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode) throw new InvalidOperationException("The debugger is not paused.");
            var result = _dte.Debugger.GetExpression(expression, false, 5000);
            return new JObject { ["valid"] = result.IsValidValue, ["type"] = result.Type, ["value"] = result.Value };
        }
    }
}
