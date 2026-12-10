using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using EnvDTE;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Process = System.Diagnostics.Process;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>Discover, run and debug tests (dotnet test or vstest.console).</summary>
    internal sealed partial class AgentTools
    {
        private static readonly string[] TestAttributes =
            { "FactAttribute", "TheoryAttribute", "TestAttribute", "TestCaseAttribute", "TestCaseSourceAttribute", "TestMethodAttribute", "DataTestMethodAttribute" };

        private IdeTool[] TestTools() => new[]
        {
            new IdeTool("listTests", "List the unit tests of the solution (xUnit, NUnit, MSTest, and C++ Google Test from Test Explorer or the source), with file and line. It does not run them: runTests runs them and reports the failures. " +
                "onlyFailed: only the tests whose last run in Test Explorer failed, with the message (to find them without running the whole suite).", true,
                (a, ct) => (bool?)a["onlyFailed"] == true ? FailedTestsAsync((string)a["filter"], ct) : ListTestsAsync((string)a["filter"], ct),
                "filter:string", "onlyFailed:boolean"),
            new IdeTool("runTests",
                "Run unit tests. filter: a test name fragment, or several separated by | (\"OrderTests|Checkout_applies_discount\"). For each failure: " +
                "message, checks (each failed check in one line: the value computed and the one expected), stack trace, failsAt (the line of the solution's code where it fails), sourceFrames, and changedInBranch (which of those " +
                "places the branch or the local changes not committed yet changed: the likely culprits, with the commits, or [not committed yet: staged / not staged]) and otherChangesInBranch (the other code the branch changed, " +
                "where the code under test is when an assertion fails). repeat runs them up to N times and stops at the first failure (flaky tests).",
                false, (a, ct) => RunTestsAsync((string)a["projectName"], (string)a["filter"], (int?)a["repeat"] ?? 1, ct),
                "projectName:string", "filter:string", "repeat:integer"),
            new IdeTool("branchChanges",
                "What the current git branch changed: commits since it left the base branch (origin/main, master... or baseBranch) and the changed " +
                "files with their changed lines, including the changes not committed yet (staged, not staged and new files, each marked). With filePath, the diff of that file. Use it to find which change " +
                "broke a test or a build.",
                true, (a, ct) => BranchChangesAsync((string)a["baseBranch"], (string)a["filePath"], ct),
                "baseBranch:string", "filePath:string"),
            new IdeTool("testCoverage",
                "Run the tests collecting code coverage. Returns the files with most uncovered lines; fileFilter (part of a path) also lists the uncovered line numbers. Needs SDK-style test projects.",
                false, (a, ct) => CoverageAsync((string)a["projectName"], (string)a["fileFilter"], ct),
                "projectName:string", "fileFilter:string"),
            new IdeTool("debugTest",
                "Run one test under the Visual Studio debugger (through Test Explorer: .NET and C++ Google Test; projectName is optional). Set breakpoints, tracepoints (setBreakpoint with logMessage, to " +
                "capture values without stopping) or breakOnException first. Returns the state when it stops (exception, call stack, locals) or, if it " +
                "runs to the end, the test output and what the tracepoints logged.",
                false, (a, ct) => DebugTestAsync((string)a["projectName"], (string)a["filter"], (int?)a["waitSeconds"] ?? 60, ct),
                "projectName:string", "filter:string!", "waitSeconds:integer"),
        };

        private async System.Threading.Tasks.Task<JToken> ListTestsAsync(string filter, CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var result = new JArray();
            foreach (var project in _workspace.CurrentSolution.Projects)
            {
                var compilation = await project.GetCompilationAsync(ct);
                if (compilation == null) continue;
                var pending = new Stack<INamespaceOrTypeSymbol>();
                pending.Push(compilation.Assembly.GlobalNamespace);
                while (pending.Count > 0 && result.Count < 500)
                {
                    foreach (var member in pending.Pop().GetMembers())
                    {
                        if (member is INamespaceOrTypeSymbol container) pending.Push(container);
                        else if (member is IMethodSymbol method && method.GetAttributes().Any(x => TestAttributes.Contains(x.AttributeClass?.Name)))
                        {
                            var name = method.ContainingType.ToDisplayString() + "." + method.Name;
                            if (filter != null && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            var location = method.Locations.FirstOrDefault(l => l.IsInSource);
                            var item = location == null ? new JObject() : Describe(location);
                            item["test"] = name;
                            item["project"] = project.Name;
                            result.Add(item);
                        }
                    }
                }
            }
            if (result.Count == 0) await AddOtherTestsAsync(result, filter, ct);
            return result;
        }

        /// <summary>The tests whose last run in Test Explorer failed, with the first lines of the message.</summary>
        private async System.Threading.Tasks.Task<JToken> FailedTestsAsync(string filter, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var explorer = TestExplorerBridge.TryCreate();
            await System.Threading.Tasks.TaskScheduler.Default;
            if (explorer == null) return new JObject { ["note"] = "Test Explorer is not available: run the tests involved with runTests and a filter." };
            var wanted = TestInvestigation.Names(filter);
            var failed = (await explorer.TestsAsync())
                .Where(t => t.State == "Failed" && (wanted.Count == 0 || wanted.Any(w => t.FullyQualifiedName.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)))
                .ToList();
            var result = new JArray(failed.Take(100).Select(t =>
            {
                var message = (t.LastResult().Message ?? "").Trim();
                var item = new JObject { ["test"] = t.FullyQualifiedName, ["project"] = Path.GetFileNameWithoutExtension(t.Source) };
                if (!string.IsNullOrEmpty(t.FilePath)) item["file"] = t.FilePath + (t.LineNumber > 0 ? ":" + t.LineNumber : "");
                if (message.Length > 0) item["message"] = message.Length > 300 ? message.Substring(0, 300) + "…" : message;
                return item;
            }));
            if (failed.Count == 0) return new JObject { ["failed"] = 0, ["note"] = "No test failed in its last run in Test Explorer (tests never run are not counted)." };
            return new JObject { ["failed"] = failed.Count, ["tests"] = result };
        }

        /// <summary>
        /// The tests that Roslyn does not see (C++ with Google Test or other adapters): those of Test Explorer, or the
        /// TEST(...) of the source when Test Explorer has not discovered them yet.
        /// </summary>
        private async System.Threading.Tasks.Task AddOtherTestsAsync(JArray result, string filter, CancellationToken ct)
        {
            var wanted = TestInvestigation.Names(filter);
            bool Wanted(string name) => wanted.Count == 0 || wanted.Any(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                var explorer = TestExplorerBridge.TryCreate();
                await System.Threading.Tasks.TaskScheduler.Default;
                if (explorer != null)
                    foreach (var test in (await explorer.TestsAsync()).Where(t => Wanted(t.FullyQualifiedName)).Take(500))
                    {
                        var item = new JObject { ["test"] = test.FullyQualifiedName, ["project"] = Path.GetFileNameWithoutExtension(test.Source) };
                        if (!string.IsNullOrEmpty(test.FilePath)) item["file"] = test.FilePath + (test.LineNumber > 0 ? ":" + test.LineNumber : "");
                        item["lastResult"] = test.State;
                        result.Add(item);
                    }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { }
            if (result.Count > 0) return;
            try
            {
                var index = GetSolutionIndex();
                if (index == null) return;
                foreach (var symbol in index.NativeSymbols(wanted.Count == 0 ? "TEST" : wanted[0], 500, ct).Where(s => s.Kind == "test" && Wanted(s.Name)))
                    result.Add(new JObject { ["test"] = symbol.Name, ["file"] = symbol.File + ":" + symbol.Line });
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { }
        }

        private sealed class TestTarget
        {
            public string Path;
            public string Folder;
            public bool SdkStyle;
            public string Assembly;
            /// <summary>A C++ project (Google Test): run through Test Explorer or its executable, never dotnet test.</summary>
            public bool Native;
            /// <summary>The C++ test projects to run when Test Explorer cannot (the one asked, or those of the solution that look like tests).</summary>
            public List<EnvDTE.Project> NativeProjects = new List<EnvDTE.Project>();
        }

        private async System.Threading.Tasks.Task<TestTarget> TestTargetAsync(string projectName)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _host.SaveAll();
            var folder = _host.WorkspaceFolder ?? throw new InvalidOperationException("No solution or folder is open.");
            if (string.IsNullOrEmpty(projectName))
            {
                var all = new TestTarget { Path = _dte.Solution.IsOpen ? _dte.Solution.FullName : folder, Folder = folder, SdkStyle = true };
                // C++ test projects (Google Test): dotnet test does not run them.
                foreach (var candidate in Projects())
                {
                    var path = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return candidate.FullName; });
                    if (path == null || !path.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)) continue;
                    string text;
                    try { text = File.ReadAllText(path); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { continue; }
                    if (text.IndexOf("gtest", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("gmock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        candidate.Name.IndexOf("test", StringComparison.OrdinalIgnoreCase) >= 0)
                        all.NativeProjects.Add(candidate);
                }
                all.Native = all.NativeProjects.Count > 0 && !_workspace.CurrentSolution.Projects.Any();
                return all;
            }

            var project = _workspace.CurrentSolution.Projects
                .FirstOrDefault(p => p.Name == projectName || p.Name.StartsWith(projectName + " (", StringComparison.Ordinal));
            if (project == null)
            {
                // Not C# or VB (Roslyn does not know it): a C++ project, found as Solution Explorer shows it.
                var native = Projects().FirstOrDefault(p =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return string.Equals(p.Name, projectName, StringComparison.OrdinalIgnoreCase);
                });
                var nativePath = native == null ? null : Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return native.FullName; });
                if (nativePath != null && nativePath.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase))
                    return new TestTarget { Path = nativePath, Folder = folder, Native = true, NativeProjects = { native } };
                var names = Projects().Select(p =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return p.Name;
                }).Where(n => !string.IsNullOrEmpty(n) && n != "Miscellaneous Files").Distinct().OrderBy(n => n).Take(60);
                throw new ArgumentException($"Project not found: {projectName}. The projects of the solution are: {string.Join(", ", names)}. " +
                                            "Or call it without projectName to run the tests of every project.");
            }
            var head = File.ReadAllText(project.FilePath);
            return new TestTarget
            {
                Path = project.FilePath,
                Folder = folder,
                SdkStyle = head.Contains("Sdk=") || head.Contains("Sdk Name="),
                Assembly = project.OutputFilePath,
            };
        }

        private static bool UsesTestingPlatform(string folder)
        {
            for (var directory = new DirectoryInfo(folder); directory != null; directory = directory.Parent)
            {
                var file = Path.Combine(directory.FullName, "global.json");
                if (File.Exists(file)) return File.ReadAllText(file).Contains("Microsoft.Testing.Platform");
            }
            return false;
        }

        /// <summary>A test project (or one in a solution) that uses xUnit v3.</summary>
        private static bool UsesXunitV3(string path)
        {
            try
            {
                var projects = path.EndsWith("proj", StringComparison.OrdinalIgnoreCase)
                    ? new[] { path }
                    : Directory.GetFiles(Path.GetDirectoryName(path), "*.csproj", SearchOption.AllDirectories);
                return projects.Any(p => File.ReadAllText(p).IndexOf("xunit.v3", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return false; }
        }

        private static ProcessStartInfo Redirected(string file, IEnumerable<string> args, string folder) => new ProcessStartInfo
        {
            FileName = file,
            Arguments = string.Join(" ", args.Select(ClaudeSession.Quote)),
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        private static async System.Threading.Tasks.Task<(int code, string output)> ExecuteAsync(ProcessStartInfo info, CancellationToken ct)
        {
            using (var process = Process.Start(info))
            using (ct.Register(() => Kill(process)))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                await Task.Run(() => process.WaitForExit());
                ct.ThrowIfCancellationRequested();
                return (process.ExitCode, await output + await errors);
            }
        }

        private static void Kill(Process process)
        {
            try
            {
                if (process.HasExited) return;
                // With its children (testhost).
                Process.Start(new ProcessStartInfo("taskkill.exe", "/t /f /pid " + process.Id) { CreateNoWindow = true, UseShellExecute = false })?.Dispose();
            }
            catch (InvalidOperationException) { }
        }

        private async System.Threading.Tasks.Task<JToken> RunTestsAsync(string projectName, string filter, int repeat, CancellationToken ct)
        {
            System.Threading.Interlocked.Increment(ref _agentTestRuns);
            try
            {
                var stopped = await EndDebuggingAsync(ct);
                return WithNote(await RunTestsOnlyAsync(projectName, filter, repeat, ct), stopped);
            }
            finally { System.Threading.Interlocked.Decrement(ref _agentTestRuns); }
        }

        private async System.Threading.Tasks.Task<JToken> RunTestsOnlyAsync(string projectName, string filter, int repeat, CancellationToken ct)
        {
            var target = await TestTargetAsync(projectName);
            var runs = Math.Max(1, Math.Min(repeat, 100));
            JObject report = null;

            // In Test Explorer, where the user sees them run (not for repeated runs: that is a loop of its own).
            if (runs == 1)
            {
                var explorer = await TestExplorerRunAsync(projectName, filter, ct);
                if (explorer is JObject ran && ran["ranIn"] == null) return ran; // a build failure
                report = explorer as JObject;
            }
            // C++ (Google Test) that Test Explorer could not run: the test executables themselves, never dotnet test.
            if (report == null && target.Native)
            {
                var native = await RunGoogleTestsAsync(target, projectName, filter, ct);
                if (native["ranIn"] == null) return native; // a build failure, or no test executable: it says why
                report = native;
            }
            if (report == null && !target.SdkStyle)
            {
                // vstest.console needs the assembly already built.
                var build = await BuildAsync(projectName, false, ct);
                if (!(bool)build["succeeded"]) return build;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var ide = Path.GetDirectoryName(_dte.FullName);
            await System.Threading.Tasks.TaskScheduler.Default;

            var testingPlatform = target.SdkStyle && UsesTestingPlatform(target.Folder);
            var fromExplorer = report != null;
            for (var run = 1; !fromExplorer && run <= runs; run++)
            {
                var results = Path.Combine(Path.GetTempPath(), "claude-vs-tests", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(results);
                try
                {
                    var args = new List<string>();
                    ProcessStartInfo info;
                    if (target.SdkStyle)
                    {
                        args.Add("test");
                        if (testingPlatform)
                        {
                            // Without --report-trx: it needs the TrxReport extension, which many projects (xUnit v3) do not
                            // have. The console summary is read instead.
                            args.AddRange(new[] { target.Path.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ? "--project" : "--solution", target.Path,
                                "--no-ansi", "--results-directory", results });
                            if (filter != null)
                            {
                                // xUnit v3 has its own filters; MSTest and NUnit accept the VSTest syntax.
                                if (UsesXunitV3(target.Path))
                                    foreach (var name in TestInvestigation.Names(filter)) args.AddRange(new[] { "--filter-method", "*" + name + "*" });
                                else args.AddRange(new[] { "--filter", TestInvestigation.VsTestFilter(filter) });
                            }
                        }
                        else
                        {
                            args.AddRange(new[] { target.Path, "--logger", "trx", "--results-directory", results });
                            if (filter != null) args.AddRange(new[] { "--filter", TestInvestigation.VsTestFilter(filter) });
                        }
                        info = Redirected("dotnet.exe", args, target.Folder);
                    }
                    else
                    {
                        args.AddRange(new[] { target.Assembly, "/Logger:trx", "/ResultsDirectory:" + results });
                        if (filter != null) args.Add("/TestCaseFilter:" + TestInvestigation.VsTestFilter(filter));
                        info = Redirected(VsTestConsole(ide), args, target.Folder);
                    }

                    var (code, output) = await ExecuteAsync(info, ct);
                    var files = Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories);
                    var fromConsole = testingPlatform && files.Length == 0 ? TestConsoleReport.Parse(output) : null;
                    report = fromConsole ?? Merge(files.Select(f => TrxReport.Parse(File.ReadAllText(f))));
                    report["exitCode"] = code;
                    report["run"] = run;
                    // Without a report it is usually a build or argument failure: the output is returned.
                    if ((files.Length == 0 && fromConsole == null) || (code != 0 && (int)report["failed"] == 0))
                        report["outputTail"] = output.Length > 6000 ? output.Substring(output.Length - 6000) : output;
                    if (code != 0) break;
                }
                finally
                {
                    try { Directory.Delete(results, true); }
                    catch (IOException) { }
                }
            }

            // Where each failure is in the code and whether the branch changed it.
            if (report != null && (int?)report["failed"] > 0)
            {
                // The clues are extras: if they cannot be worked out, the results of the tests are still returned.
                BranchDiff branch = null;
                try
                {
                    branch = TestInvestigation.BranchChanges(target.Folder);
                    // The sources may be outside the solution folder (CMake in buildDebug): the folders of the solution's files count too.
                    IEnumerable<string> sourceRoots = null;
                    try { sourceRoots = GetSolutionIndex()?.Roots; }
                    catch (Exception ex) when (!(ex is OperationCanceledException)) { }
                    TestInvestigation.Annotate(report, target.Folder, branch, sourceRoots);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is OutOfMemoryException))
                {
                    report["clues"] = "Where the failures are and what the branch changed could not be worked out (" + ex.Message + "); use branchChanges or git.";
                }
                if (branch != null) report["branch"] = (string.IsNullOrEmpty(branch.Branch) || branch.Branch == "HEAD" ? "" : branch.Branch + " against ") + branch.Base
                                                       + (branch.Commits.Count > 0 ? $", {branch.Commits.Count} commit(s)" : "")
                                                       + $", {branch.Files.Count + branch.Untracked.Count} changed file(s)"
                                                       + (branch.Local.Count + branch.Untracked.Count > 0
                                                           ? $", of them {branch.Local.Count} with changes not committed yet ({branch.Local.Count(l => l.Value != "not staged")} staged) and {branch.Untracked.Count} new"
                                                           : ", nothing left to commit")
                                                       + ": call branchChanges for the details";
                // One test that fails: where it went in the code, from a run of it alone with code coverage (no breakpoints).
                if ((int?)report["total"] == 1 && report["failures"] is JArray failed && failed.Count == 1 && failed[0] is JObject failure)
                {
                    try { await AddTestPathAsync(failure, target, branch, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { failure["ranThrough"] = "Where the test went could not be worked out: " + ex.Message; }
                }
            }
            if (report != null && _explorerNote != null) report["testExplorer"] = _explorerNote;
            _explorerNote = null;
            // Nothing ran: say why and what to do, or a model runs the same thing again and again.
            if (report == null || ((int?)report["total"] ?? 0) == 0)
            {
                report = report ?? new JObject { ["total"] = 0 };
                report["note"] = "No test ran. " + (filter != null ? $"No test matched \"{filter}\". " : "") +
                                 await KnownTestsAsync(filter, ct) +
                                 " Do not run the same call again: change the filter (part of the test name), or build first with buildSolution and look at its errors.";
            }
            if (report != null) LastTestRun = (DateTime.Now, filter, report);
            return report;
        }

        /// <summary>Some tests of the solution with a name like the filter, from Test Explorer or the source (TEST(...) of Google Test), for a run that matched none.</summary>
        private async System.Threading.Tasks.Task<string> KnownTestsAsync(string filter, CancellationToken ct)
        {
            var names = new List<string>();
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                var explorer = TestExplorerBridge.TryCreate();
                await System.Threading.Tasks.TaskScheduler.Default;
                if (explorer != null) names.AddRange((await explorer.TestsAsync()).Select(t => t.FullyQualifiedName));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { }
            if (names.Count == 0)
            {
                try
                {
                    var index = GetSolutionIndex();
                    if (index != null)
                        names.AddRange(index.NativeSymbols(string.IsNullOrEmpty(filter) ? "TEST" : TestInvestigation.Names(filter).First(), 200, ct)
                            .Where(s => s.Kind == "test").Select(s => s.Name));
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { }
            }
            if (names.Count == 0) return "No test was found in Test Explorer or in the source (it lists the tests after a successful build).";
            var wanted = TestInvestigation.Names(filter);
            var like = names.Distinct().OrderByDescending(n => wanted.Count(w => n.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))
                .ThenByDescending(n => wanted.Sum(w => CodeSearch.Score(n.Substring(n.LastIndexOf('.') + 1), w))).Take(15).ToList();
            return $"Tests of the solution ({names.Distinct().Count()} in all), the most similar first: {string.Join(", ", like)}.";
        }

        /// <summary>
        /// Google Test without Test Explorer: builds, then runs each test executable with --gtest_filter and reads its
        /// XML report. A JObject with "ranIn" is a report; without it, why nothing ran (build errors, no executable).
        /// </summary>
        private async System.Threading.Tasks.Task<JObject> RunGoogleTestsAsync(TestTarget target, string projectName, string filter, CancellationToken ct)
        {
            var build = (JObject)await BuildAsync(projectName, false, ct);
            if (!(bool)build["succeeded"]) { build["note"] = "The build failed, so the tests did not run. Fix these errors first."; return build; }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var executables = target.NativeProjects.Select(PrimaryOutput).Where(e => e != null && e.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(e))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var names = target.NativeProjects.Select(p =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return p.Name;
            }).ToList();
            await System.Threading.Tasks.TaskScheduler.Default;
            if (executables.Count == 0)
                return new JObject
                {
                    ["total"] = 0,
                    ["note"] = $"Test Explorer did not run the tests and no test executable was found for {string.Join(", ", names)} after building. " +
                               "Check that the test project builds an .exe (Google Test) and that the Test Adapter for Google Test is installed.",
                };

            var gtestFilter = GoogleTestReport.Filter(TestInvestigation.Names(filter));
            var reports = new List<JObject>();
            var outputs = new StringBuilder();
            foreach (var exe in executables)
            {
                var xml = Path.Combine(Path.GetTempPath(), "dilan-gtest-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    var args = new List<string> { "--gtest_output=xml:" + xml, "--gtest_color=no" };
                    if (gtestFilter != null) args.Add("--gtest_filter=" + gtestFilter);
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        limit.CancelAfter(TimeSpan.FromMinutes(10));
                        var (code, output) = await ExecuteAsync(Redirected(exe, args, Path.GetDirectoryName(exe)), limit.Token);
                        if (File.Exists(xml)) reports.Add(GoogleTestReport.Parse(File.ReadAllText(xml)));
                        else outputs.Append(Path.GetFileName(exe)).Append(" (exit code ").Append(code).Append("):\n").Append(output.Length > 3000 ? output.Substring(output.Length - 3000) : output).Append('\n');
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    outputs.Append(Path.GetFileName(exe)).Append(": did not finish in 10 minutes and was stopped (a test hangs?).\n");
                }
                finally
                {
                    try { File.Delete(xml); }
                    catch (IOException) { }
                }
            }
            var report = GoogleTestReport.Merge(reports);
            report["ranIn"] = "the Google Test executables (" + string.Join(", ", executables.Select(Path.GetFileName)) + ") instead of Test Explorer";
            if (outputs.Length > 0) report["outputTail"] = outputs.ToString();
            return report;
        }

        /// <summary>The Google Test executable of the project whose files declare the test (the first test executable otherwise), or null.</summary>
        private async System.Threading.Tasks.Task<string> NativeTestExecutableAsync(TestTarget target, string filter, CancellationToken ct)
        {
            var testFile = (GetSolutionIndex()?.NativeSymbols(TestInvestigation.Names(filter).FirstOrDefault() ?? "TEST", 20, ct) ?? new List<(int, string, string, string, int)>())
                .Where(s => s.Kind == "test").Select(s => s.File).FirstOrDefault();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var project = target.NativeProjects.FirstOrDefault(p =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return testFile != null && SolutionIndex.ItemsOf(p.FullName).Contains(testFile, StringComparer.OrdinalIgnoreCase);
            }) ?? target.NativeProjects.FirstOrDefault(p => PrimaryOutput(p)?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true);
            return project == null ? null : PrimaryOutput(project);
        }

        /// <summary>
        /// Visual Studio's vstest.console: Extensions\TestPlatform in Visual Studio 2022 and later, CommonExtensions\...\TestWindow
        /// in some installs and earlier versions. The first that exists (the usual one when none does, so the error names it).
        /// </summary>
        internal static string VsTestConsole(string ide)
        {
            var candidates = new[]
            {
                Path.Combine(ide, @"Extensions\TestPlatform\vstest.console.exe"),
                Path.Combine(ide, @"CommonExtensions\Microsoft\TestWindow\vstest.console.exe"),
            };
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        /// <summary>
        /// The program that runs these tests alone, as Test Explorer would: the Google Test executable with --gtest_filter, or
        /// vstest.console with the assembly and a filter of their names. Null when the executable or assembly is not found.
        /// </summary>
        private async System.Threading.Tasks.Task<(string File, string Arguments, string Source)?> TestCommandAsync(IReadOnlyList<string> names, TestTarget target, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var ide = Path.GetDirectoryName(_dte.FullName);
            // The executable or assembly of the test, as Test Explorer knows it; for C++ without it, the test project's executable.
            string source = null;
            var explorer = TestExplorerBridge.TryCreate();
            await System.Threading.Tasks.TaskScheduler.Default;
            if (explorer != null)
                source = (await explorer.TestsAsync()).FirstOrDefault(t => string.Equals(t.FullyQualifiedName, names[0], StringComparison.Ordinal))?.Source;
            if (string.IsNullOrEmpty(source) && target.Native) source = await NativeTestExecutableAsync(target, names[0], ct);
            await System.Threading.Tasks.TaskScheduler.Default;
            if (string.IsNullOrEmpty(source) || !File.Exists(source)) return null;
            if (source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return (source, "--gtest_color=no --gtest_filter=" + string.Join(":", names.Select(TestPath.GoogleTestName)), source);
            return (VsTestConsole(ide),
                ClaudeSession.Quote(source) + " " + ClaudeSession.Quote("/TestCaseFilter:" + string.Join("|", names.Select(n => "FullyQualifiedName=" + n))), source);
        }

        /// <summary>
        /// Where one failing test went in the code: it runs again alone under Visual Studio's code coverage
        /// (Microsoft.CodeCoverage.Console: C++ and .NET, no breakpoints) and the failure gets the functions and lines of the
        /// solution it ran, the lines of those functions it did not, and the changed lines it ran.
        /// </summary>
        private async System.Threading.Tasks.Task AddTestPathAsync(JObject failure, TestTarget target, BranchDiff branch, CancellationToken ct)
        {
            var name = (string)failure["test"];
            if (string.IsNullOrEmpty(name)) return;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var ide = Path.GetDirectoryName(_dte.FullName);
            var console = Path.Combine(ide, @"Extensions\Microsoft\CodeCoverage.Console\Microsoft.CodeCoverage.Console.exe");
            if (!File.Exists(console))
            {
                failure["ranThrough"] = "Not available: this Visual Studio has no Microsoft.CodeCoverage.Console (code coverage). Use tracepoints with debugTest to see the path.";
                return;
            }
            var launch = await TestCommandAsync(new[] { name }, target, ct);
            if (launch == null) return;
            var command = ClaudeSession.Quote(launch.Value.File) + " " + launch.Value.Arguments;
            var source = launch.Value.Source;
            var output = Path.Combine(Path.GetTempPath(), "claude-vs-coverage", Guid.NewGuid().ToString("N") + ".cobertura.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            try
            {
                var info = Redirected(console, new[] { "collect", "-f", "cobertura", "-o", output, command }, Path.GetDirectoryName(source));
                // A test that hangs must not hold the answer: two minutes at most.
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    limit.CancelAfter(TimeSpan.FromMinutes(2));
                    try { await ExecuteAsync(info, limit.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        failure["ranThrough"] = "The test did not end in two minutes under code coverage, so where it went is not known.";
                        return;
                    }
                }
                if (!File.Exists(output))
                {
                    failure["ranThrough"] = "No coverage was written: the test process ended abruptly (a crash) before it could be saved. Debug it with debugTest (it stops at the exception).";
                    return;
                }
                var files = new HashSet<string>(GetSolutionIndex()?.Files ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                var root = branch?.Root ?? target.Folder;
                // The solution's own code: libraries fetched or vendored (CMake _deps, third-party folders) say nothing about the bug.
                bool ThirdParty(string file) => System.Text.RegularExpressions.Regex.IsMatch(file, @"[\\/](_deps|third[_-]?party|external|vendor|packages)[\\/]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                bool Include(string file) => !ThirdParty(file) && (files.Count > 0
                    ? files.Contains(file)
                    : file.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
                var runs = TestPath.Parse(File.ReadAllText(output), Include);
                if (runs.Count == 0) { failure["ranThrough"] = "The coverage of the test has no file of the solution (it ran in another process, or the binary has no debug information)."; return; }
                TestPath.Annotate(failure, runs, branch, root);
            }
            finally
            {
                try { File.Delete(output); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }

        /// <summary>
        /// Debugs a Google Test without Test Explorer: builds, starts the test executable of the project that has the
        /// test with --gtest_filter under the native debugger, and returns the state when it stops or what it wrote.
        /// </summary>
        private async System.Threading.Tasks.Task<JToken> DebugGoogleTestAsync(TestTarget target, string projectName, string filter, int waitSeconds, CancellationToken ct)
        {
            var build = (JObject)await BuildAsync(projectName, false, ct);
            if (!(bool)build["succeeded"]) { build["note"] = "The build failed, so the test was not debugged. Fix these errors first."; return build; }
            var exe = await NativeTestExecutableAsync(target, filter, ct);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) throw new InvalidOperationException("Already debugging.");
            if (exe == null || !File.Exists(exe))
                throw new InvalidOperationException("No Google Test executable was found to debug (" + string.Join(", ", target.NativeProjects.Select(p =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return p.Name;
                })) + "). Build the test project first.");

            var gtestFilter = GoogleTestReport.Filter(TestInvestigation.Names(filter));
            var debugger = (Microsoft.VisualStudio.Shell.Interop.IVsDebugger4)Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsShellDebugger));
            var info = new[]
            {
                new Microsoft.VisualStudio.Shell.Interop.VsDebugTargetInfo4
                {
                    dlo = (uint)Microsoft.VisualStudio.Shell.Interop.DEBUG_LAUNCH_OPERATION.DLO_CreateProcess,
                    bstrExe = exe,
                    bstrArg = "--gtest_color=no" + (gtestFilter == null ? "" : " --gtest_filter=" + gtestFilter),
                    bstrCurDir = Path.GetDirectoryName(exe),
                    guidLaunchDebugEngine = new Guid("3B476D35-A401-11D2-AAD4-00C04F990171"), // native
                },
            };
            var results = new Microsoft.VisualStudio.Shell.Interop.VsDebugTargetProcessInfo[1];
            debugger.LaunchDebugTargets4(1, info, results);
            var state = (JObject)await WaitForDebuggerAsync(waitSeconds, false, ct);
            state["debugged"] = Path.GetFileName(exe) + " " + info[0].bstrArg;
            if ((string)state["mode"] == "paused") return state;
            // It ran to the end: what it wrote (the Google Test output) and what the tracepoints logged.
            var debugOutput = await ReadOutputAsync("Debug", null, 120);
            if (debugOutput.Type == JTokenType.String) state["debugOutput"] = debugOutput;
            if (debugOutput.Type == JTokenType.String && Core.Cli.GoogleTestReport.RanNothing((string)debugOutput))
                state["note"] = "No test matched the filter, so no breakpoint was hit. Filter by the test's name as listTests gives it (Google Test: Suite.Name).";
            else if (await MissedBreakpointsAsync((string)debugOutput ?? "", ct) is string missed) state["note"] = missed;
            return state;
        }

        /// <summary>
        /// When a test ran to the end under the debugger without stopping and without the tracepoints logging anything:
        /// why that happens, or a model sets the same breakpoints again and again.
        /// </summary>
        private async System.Threading.Tasks.Task<string> MissedBreakpointsAsync(string debugOutput, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var points = new List<(string File, int Line, string Message)>();
            foreach (Breakpoint breakpoint in _dte.Debugger.Breakpoints)
            {
                try
                {
                    if (!breakpoint.Enabled || string.IsNullOrEmpty(breakpoint.File)) continue;
                    var message = breakpoint is EnvDTE80.Breakpoint2 two && !two.BreakWhenHit ? two.Message : null;
                    points.Add((breakpoint.File, breakpoint.FileLine, message));
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            }
            return TestInvestigation.MissedBreakpoints(points, debugOutput);
        }

        /// <summary>The program a C++ project builds in the active configuration (VCProject), or null.</summary>
        private static string PrimaryOutput(EnvDTE.Project project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                dynamic vc = project.Object;
                string output = vc.ActiveConfiguration.PrimaryOutput;
                if (!string.IsNullOrEmpty(output)) return output;
            }
            catch (Exception) { /* below */ }
            try
            {
                // Without the VC project model: the newest <name>.exe next to the project or under the solution.
                var folder = Path.GetDirectoryName(project.FullName);
                return Directory.EnumerateFiles(folder, project.Name + ".exe", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        /// <summary>
        /// Runs the tests in Test Explorer. Null when Test Explorer cannot be used (its service is missing, has
        /// changed or does not know the tests yet): then dotnet test runs them. A JObject without "ranIn" is a build failure.
        /// </summary>
        /// <summary>Why Test Explorer did not run the tests of the last runTests, if it did not.</summary>
        private string _explorerNote;

        private async System.Threading.Tasks.Task<JToken> TestExplorerRunAsync(string projectName, string filter, CancellationToken ct)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                var explorer = TestExplorerBridge.TryCreate();
                if (explorer == null) return null;
                _host.SaveAll();
                await System.Threading.Tasks.TaskScheduler.Default;
                var all = await explorer.TestsAsync();
                var selected = TestExplorerBridge.Select(all, TestInvestigation.Names(filter), projectName);
                // Not discovered yet (never built, or new tests): dotnet test finds them.
                if (selected.Count == 0) return null;

                var report = await explorer.RunAndWaitAsync(selected, async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    var build = _dte.Solution.SolutionBuild;
                    return build.BuildState == vsBuildState.vsBuildStateDone && build.LastBuildInfo != 0;
                }, ct);
                // Test Explorer ran none of them: dotnet test runs them instead.
                if (report != null && (int?)report["notRun"] == (int?)report["total"])
                {
                    _explorerNote = "Test Explorer ran none of the tests (" + explorer.RunVia + "), so they ran outside it.";
                    return null;
                }
                if (report != null) return report;

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                var errors = BuildOutput().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) >= 0).Distinct().Take(60);
                return new JObject { ["succeeded"] = false, ["note"] = "The build failed, so Test Explorer did not run the tests.", ["errors"] = new JArray(errors) };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }
        }

        /// <summary>Debugs the tests from Test Explorer (any test framework or platform). Null when Test Explorer cannot be used.</summary>
        private async System.Threading.Tasks.Task<JObject> TestExplorerDebugAsync(string projectName, string filter, int waitSeconds, CancellationToken ct)
        {
            TestExplorerBridge explorer;
            List<TestExplorerBridge.TestItem> selected;
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) throw new InvalidOperationException("Already debugging.");
                explorer = TestExplorerBridge.TryCreate();
                if (explorer == null) return null;
                await System.Threading.Tasks.TaskScheduler.Default;
                selected = TestExplorerBridge.Select(await explorer.TestsAsync(), TestInvestigation.Names(filter), projectName);
                if (selected.Count == 0) return null;
                // A precise name wins over the tests that only contain it.
                var exact = selected.Where(t => TestInvestigation.Names(filter).Any(n => t.FullyQualifiedName.EndsWith("." + n, StringComparison.OrdinalIgnoreCase))).ToList();
                if (exact.Count > 0) selected = exact;
                selected = selected.Take(10).ToList();
                _ = explorer.DebugAsync(selected);
            }
            catch (InvalidOperationException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }

            // It builds first: wait until the debugger starts, then until it stops or the test ends.
            var limit = DateTime.UtcNow.AddMinutes(3);
            var retried = false;
            while (true)
            {
                await System.Threading.Tasks.Task.Delay(500, ct);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) break;
                // Built fine but nothing started (Test Explorer was still loading the tests): ask once more.
                if (!retried && DateTime.UtcNow > limit.AddMinutes(-2.5) && _dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateDone
                    && _dte.Solution.SolutionBuild.LastBuildInfo == 0)
                {
                    retried = true;
                    await System.Threading.Tasks.TaskScheduler.Default;
                    _ = explorer.DebugAsync(selected);
                    continue;
                }
                if (DateTime.UtcNow > limit || (_dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateDone && _dte.Solution.SolutionBuild.LastBuildInfo != 0
                                               && DateTime.UtcNow > limit.AddMinutes(-2.5)))
                    return new JObject { ["mode"] = "notDebugging", ["note"] = "The debugger did not start: check the build (buildSolution)." };
            }
            var state = (JObject)await WaitForDebuggerAsync(waitSeconds, false, ct);
            state["ranIn"] = "Test Explorer";
            state["tests"] = new JArray(selected.Select(t => t.FullyQualifiedName));
            if ((string)state["mode"] == "paused") return state;

            // It ran to the end: the results and what the tracepoints logged.
            await System.Threading.Tasks.Task.Delay(1000, ct);
            await System.Threading.Tasks.TaskScheduler.Default;
            var ids = new HashSet<Guid>(selected.Select(t => t.Id));
            var results = new JArray();
            foreach (var test in await explorer.TestsAsync(ids))
            {
                var last = test.LastResult();
                results.Add(new JObject { ["test"] = test.FullyQualifiedName, ["state"] = test.State, ["message"] = last.Message, ["stackTrace"] = last.StackTrace });
            }
            state["results"] = results;
            var debugOutput = await ReadOutputAsync("Debug", null, 80);
            if (debugOutput.Type == JTokenType.String) state["debugOutput"] = debugOutput;
            if (debugOutput.Type == JTokenType.String && Core.Cli.GoogleTestReport.RanNothing((string)debugOutput))
                state["note"] = "No test matched the filter, so no breakpoint was hit. Filter by the test's name as listTests gives it (Google Test: Suite.Name).";
            else if (await MissedBreakpointsAsync((string)debugOutput ?? "", ct) is string missed) state["note"] = missed;
            return state;
        }

        /// <summary>The last test run of the agent, for the IDE state.</summary>
        internal static (DateTime Time, string Filter, JObject Report)? LastTestRun { get; private set; }

        private async System.Threading.Tasks.Task<JToken> BranchChangesAsync(string baseBranch, string filePath, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var folder = _host.WorkspaceFolder ?? throw new InvalidOperationException("No solution or folder is open.");
            await System.Threading.Tasks.TaskScheduler.Default;
            var diff = TestInvestigation.BranchChanges(folder, string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch.Trim())
                ?? throw new InvalidOperationException("The solution is not in a git repository.");
            if (string.IsNullOrWhiteSpace(filePath)) return TestInvestigation.Describe(diff);

            var full = Path.GetFullPath(Path.IsPathRooted(filePath) ? filePath : Path.Combine(folder, filePath));
            if (diff.Untracked.Contains(full, StringComparer.OrdinalIgnoreCase)) return "New file, not in git yet: all of it is new. Read it.";
            // Without changes of spaces or line endings, which hide the real change in a diff of every line.
            var patch = TestInvestigation.Git(diff.Root, "diff", "--no-color", "--no-ext-diff", "--unified=4", "-w", "--ignore-blank-lines", diff.MergeBase, "--", full) ?? "";
            if (!patch.Contains("\n@@")) return "The branch did not change the code of " + full + (diff.Files.ContainsKey(full) ? " (only spaces or line endings)." : ".");
            var committed = diff.FileCommits.TryGetValue(full, out var commits) && commits.Count > 0;
            if (diff.Local.TryGetValue(full, out var state))
            {
                // Which part of the change is not committed yet: with commits too, the diff against the base mixes both.
                var local = committed ? TestInvestigation.Git(diff.Root, "diff", "--no-color", "--no-ext-diff", "--unified=4", "-w", "--ignore-blank-lines", "HEAD", "--", full) ?? "" : "";
                if (!committed) patch = "All of this change is not committed yet (" + state + ").\n" + patch;
                else if (local.Contains("\n@@"))
                    patch = "Not committed yet (" + state + "), git diff HEAD:\n" + local + "\nThe whole change against the base, committed and not:\n" + patch;
            }
            if (committed)
                patch = "Commits of the branch that changed it (newest first; the message says what was intended):\n  " + string.Join("\n  ", commits) + "\n\n" + patch;
            return patch.Length > 20000 ? patch.Substring(0, 20000) + "\n[diff truncated]" : patch;
        }

        private async System.Threading.Tasks.Task<JToken> CoverageAsync(string projectName, string fileFilter, CancellationToken ct)
        {
            var target = await TestTargetAsync(projectName);
            if (!target.SdkStyle) throw new NotSupportedException("testCoverage needs an SDK-style test project.");
            if (UsesTestingPlatform(target.Folder)) throw new NotSupportedException("testCoverage is not supported with Microsoft.Testing.Platform.");
            await System.Threading.Tasks.TaskScheduler.Default;
            var results = Path.Combine(Path.GetTempPath(), "claude-vs-coverage", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(results);
            try
            {
                // The collector comes with Microsoft.NET.Test.Sdk.
                var info = Redirected("dotnet.exe",
                    new[] { "test", target.Path, "--collect", "Code Coverage;Format=cobertura", "--results-directory", results }, target.Folder);
                var (code, output) = await ExecuteAsync(info, ct);
                var files = Directory.GetFiles(results, "*.cobertura.xml", SearchOption.AllDirectories);
                if (files.Length == 0)
                    throw new InvalidOperationException("No coverage report was produced (exit code " + code + "):\n"
                        + (output.Length > 4000 ? output.Substring(output.Length - 4000) : output));
                var report = CoverageReport.Summarize(files.Select(File.ReadAllText), fileFilter);
                report["testsPassed"] = code == 0;
                return report;
            }
            finally
            {
                try { Directory.Delete(results, true); }
                catch (IOException) { }
            }
        }

        /// <summary>
        /// For the branch review: the changes of the branch and the lines the tests run (a coverage run of every test, no model).
        /// note says why there is no coverage, when there is none.
        /// </summary>
        internal async System.Threading.Tasks.Task<(BranchDiff Diff, Dictionary<string, Dictionary<int, bool>> Coverage, string Note, bool? TestsPassed)> BranchReviewEvidenceAsync(CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var folder = _host.WorkspaceFolder ?? throw new InvalidOperationException("No solution or folder is open.");
            await System.Threading.Tasks.TaskScheduler.Default;
            var diff = TestInvestigation.BranchChanges(folder) ?? throw new InvalidOperationException("The solution is not in a git repository.");
            if (diff.Files.Count == 0 && diff.Untracked.Count == 0) return (diff, null, "The branch changes nothing against " + diff.Base + ".", null);
            var (coverage, note, passed) = await MeasureCoverageAsync(ct);
            return (diff, coverage, note, passed);
        }

        /// <summary>
        /// All the tests of the solution run once with code coverage (no model): each file with its coverable lines and whether
        /// a test ran them. Null coverage with a note when it cannot be measured; TestsPassed is false when some test failed.
        /// </summary>
        internal async System.Threading.Tasks.Task<(Dictionary<string, Dictionary<int, bool>> Coverage, string Note, bool? TestsPassed)> MeasureCoverageAsync(CancellationToken ct)
        {
            TestTarget target;
            try { target = await TestTargetAsync(null); }
            catch (InvalidOperationException ex) { return (null, "Not measured: " + ex.Message, null); }
            if (target.Native || UsesTestingPlatform(target.Folder)) return (null, "Not measured: coverage needs SDK-style .NET test projects (VSTest).", null);
            await System.Threading.Tasks.TaskScheduler.Default;
            var results = Path.Combine(Path.GetTempPath(), "claude-vs-coverage", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(results);
            try
            {
                var info = Redirected("dotnet.exe", new[] { "test", target.Path, "--collect", "Code Coverage;Format=cobertura", "--results-directory", results }, target.Folder);
                var (code, output) = await ExecuteAsync(info, ct);
                var files = Directory.GetFiles(results, "*.cobertura.xml", SearchOption.AllDirectories);
                if (files.Length == 0) return (null, "Not measured: the tests produced no coverage report (exit code " + code + ").", code == 0 ? (bool?)null : false);
                return (CoverageReport.Lines(files.Select(File.ReadAllText)), null, code == 0);
            }
            finally
            {
                try { Directory.Delete(results, true); }
                catch (IOException) { }
            }
        }

        private static JObject Merge(IEnumerable<JObject> reports)
        {
            var list = reports.ToList();
            var result = new JObject();
            foreach (var key in new[] { "total", "passed", "failed", "skipped" }) result[key] = list.Sum(r => (int)r[key]);
            result["failures"] = new JArray(list.SelectMany(r => (JArray)r["failures"]).Take(30));
            return result;
        }

        private async System.Threading.Tasks.Task<JToken> DebugTestAsync(string projectName, string filter, int waitSeconds, CancellationToken ct)
        {
            // Debugging the test again: the earlier session (still paused) ends first.
            var stopped = await EndDebuggingAsync(ct);
            return WithNote(await DebugTestOnlyAsync(projectName, filter, waitSeconds, ct), stopped);
        }

        private async System.Threading.Tasks.Task<JToken> DebugTestOnlyAsync(string projectName, string filter, int waitSeconds, CancellationToken ct)
        {
            var target = await TestTargetAsync(projectName);
            var inExplorer = await TestExplorerDebugAsync(projectName, filter, waitSeconds, ct);
            if (inExplorer != null) return inExplorer;
            // C++ (Google Test): the test executable under the native debugger, with only that test.
            if (target.Native || target.NativeProjects.Count > 0 && !target.SdkStyle)
                return await DebugGoogleTestAsync(target, projectName, filter, waitSeconds, ct);
            if (!target.SdkStyle) throw new NotSupportedException("debugTest needs an SDK-style project.");
            if (UsesTestingPlatform(target.Folder)) throw new NotSupportedException("debugTest is not supported with Microsoft.Testing.Platform; use debugStart.");
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) throw new InvalidOperationException("Already debugging.");

            var info = Redirected("dotnet.exe", new[] { "test", target.Path, "--filter", "FullyQualifiedName~" + filter }, target.Folder);
            info.EnvironmentVariables["VSTEST_HOST_DEBUG"] = "1";
            var process = Process.Start(info);
            var hostId = new System.Threading.Tasks.TaskCompletionSource<int>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new StringBuilder();
            DataReceivedEventHandler read = (s, e) =>
            {
                if (e.Data == null) return;
                lock (output) output.AppendLine(e.Data);
                var match = Regex.Match(e.Data, @"Process Id:\s*(\d+)", RegexOptions.IgnoreCase);
                if (match.Success) hostId.TrySetResult(int.Parse(match.Groups[1].Value));
            };
            process.OutputDataReceived += read;
            process.ErrorDataReceived += read;
            process.EnableRaisingEvents = true;
            process.Exited += (s, e) => hostId.TrySetResult(0);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using (ct.Register(() => Kill(process)))
            {
                var first = await System.Threading.Tasks.Task.WhenAny(hostId.Task, System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(5), ct));
                var id = first == hostId.Task ? await hostId.Task : 0;
                if (id == 0)
                {
                    Kill(process);
                    lock (output) throw new InvalidOperationException("The test host did not start:\n" + output);
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                Attach(id);
                // testhost stops when attached: continue until the breakpoints.
                for (var i = 0; i < 20 && _dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode; i++)
                {
                    await Task.Delay(250, ct);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                }
                if (_dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode) _dte.Debugger.Go(false);
                var state = (JObject)await WaitForDebuggerAsync(waitSeconds, false, ct);
                if ((string)state["mode"] == "paused") return state;

                // It ran to the end: what the test run said and what the tracepoints logged.
                await System.Threading.Tasks.Task.WhenAny(System.Threading.Tasks.Task.Run(() => process.WaitForExit(15000)), System.Threading.Tasks.Task.Delay(16000, ct));
                lock (output)
                {
                    var text = output.ToString();
                    state["testOutput"] = text.Length > 5000 ? text.Substring(text.Length - 5000) : text;
                }
                var debugOutput = await ReadOutputAsync("Debug", null, 80);
                if (debugOutput.Type == JTokenType.String) state["debugOutput"] = debugOutput;
                return state;
            }
        }
    }
}
