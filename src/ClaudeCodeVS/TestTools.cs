using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ClaudeCodeVS.Core.Cli;
using ClaudeCodeVS.Core.Ide;
using EnvDTE;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Process = System.Diagnostics.Process;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Descubrir, ejecutar y depurar pruebas (dotnet test o vstest.console).</summary>
    internal sealed partial class AgentTools
    {
        private static readonly string[] TestAttributes =
            { "FactAttribute", "TheoryAttribute", "TestAttribute", "TestCaseAttribute", "TestCaseSourceAttribute", "TestMethodAttribute", "DataTestMethodAttribute" };

        private IdeTool[] TestTools() => new[]
        {
            new IdeTool("listTests", "List the unit tests of the solution (xUnit, NUnit, MSTest) found in source.", true,
                (a, ct) => ListTestsAsync((string)a["filter"], ct), "filter:string"),
            new IdeTool("runTests",
                "Run unit tests and return per-failure messages and stack traces. filter is a test name fragment. repeat runs them up to N times and stops at the first failure (flaky tests).",
                false, (a, ct) => RunTestsAsync((string)a["projectName"], (string)a["filter"], (int?)a["repeat"] ?? 1, ct),
                "projectName:string", "filter:string", "repeat:integer"),
            new IdeTool("testCoverage",
                "Run the tests collecting code coverage. Returns the files with most uncovered lines; fileFilter (part of a path) also lists the uncovered line numbers. Needs SDK-style test projects.",
                false, (a, ct) => CoverageAsync((string)a["projectName"], (string)a["fileFilter"], ct),
                "projectName:string", "fileFilter:string"),
            new IdeTool("debugTest",
                "Run one test under the Visual Studio debugger (SDK-style projects). Set breakpoints or breakOnException first; returns the state when it stops.",
                false, (a, ct) => DebugTestAsync((string)a["projectName"], (string)a["filter"], (int?)a["waitSeconds"] ?? 60, ct),
                "projectName:string!", "filter:string!", "waitSeconds:integer"),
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
            return result;
        }

        private sealed class TestTarget
        {
            public string Path;
            public string Folder;
            public bool SdkStyle;
            public string Assembly;
        }

        private async System.Threading.Tasks.Task<TestTarget> TestTargetAsync(string projectName)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _host.SaveAll();
            var folder = _host.WorkspaceFolder ?? throw new InvalidOperationException("No solution or folder is open.");
            if (string.IsNullOrEmpty(projectName))
                return new TestTarget { Path = _dte.Solution.IsOpen ? _dte.Solution.FullName : folder, Folder = folder, SdkStyle = true };

            var project = _workspace.CurrentSolution.Projects
                .FirstOrDefault(p => p.Name == projectName || p.Name.StartsWith(projectName + " (", StringComparison.Ordinal))
                ?? throw new ArgumentException("Project not found: " + projectName);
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
                // Con sus hijos (testhost).
                Process.Start(new ProcessStartInfo("taskkill.exe", "/t /f /pid " + process.Id) { CreateNoWindow = true, UseShellExecute = false })?.Dispose();
            }
            catch (InvalidOperationException) { }
        }

        private async System.Threading.Tasks.Task<JToken> RunTestsAsync(string projectName, string filter, int repeat, CancellationToken ct)
        {
            var target = await TestTargetAsync(projectName);
            if (!target.SdkStyle)
            {
                // vstest.console necesita el ensamblado ya compilado.
                var build = await BuildAsync(projectName, false, ct);
                if (!(bool)build["succeeded"]) return build;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var ide = Path.GetDirectoryName(_dte.FullName);
            await System.Threading.Tasks.TaskScheduler.Default;

            var runs = Math.Max(1, Math.Min(repeat, 100));
            JObject report = null;
            for (var run = 1; run <= runs; run++)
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
                        if (UsesTestingPlatform(target.Folder))
                        {
                            args.AddRange(new[] { target.Path.EndsWith("proj", StringComparison.OrdinalIgnoreCase) ? "--project" : "--solution", target.Path,
                                "--report-trx", "--results-directory", results });
                            if (filter != null) args.AddRange(new[] { "--filter", "FullyQualifiedName~" + filter });
                        }
                        else
                        {
                            args.AddRange(new[] { target.Path, "--logger", "trx", "--results-directory", results });
                            if (filter != null) args.AddRange(new[] { "--filter", "FullyQualifiedName~" + filter });
                        }
                        info = Redirected("dotnet.exe", args, target.Folder);
                    }
                    else
                    {
                        args.AddRange(new[] { target.Assembly, "/Logger:trx", "/ResultsDirectory:" + results });
                        if (filter != null) args.Add("/TestCaseFilter:FullyQualifiedName~" + filter);
                        info = Redirected(Path.Combine(ide, @"CommonExtensions\Microsoft\TestWindow\vstest.console.exe"), args, target.Folder);
                    }

                    var (code, output) = await ExecuteAsync(info, ct);
                    var files = Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories);
                    report = Merge(files.Select(f => TrxReport.Parse(File.ReadAllText(f))));
                    report["exitCode"] = code;
                    report["run"] = run;
                    // Sin informe suele ser un fallo de compilación o de argumentos: se devuelve la salida.
                    if (files.Length == 0 || (code != 0 && (int)report["failed"] == 0))
                        report["outputTail"] = output.Length > 6000 ? output.Substring(output.Length - 6000) : output;
                    if (code != 0) break;
                }
                finally
                {
                    try { Directory.Delete(results, true); }
                    catch (IOException) { }
                }
            }
            return report;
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
                // El recolector viene con Microsoft.NET.Test.Sdk.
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
            var target = await TestTargetAsync(projectName);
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
                // testhost se detiene al adjuntarse: continuar hasta los puntos de interrupción.
                for (var i = 0; i < 20 && _dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode; i++)
                {
                    await Task.Delay(250, ct);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                }
                if (_dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode) _dte.Debugger.Go(false);
                return await WaitForDebuggerAsync(waitSeconds, false, ct);
            }
        }
    }
}
