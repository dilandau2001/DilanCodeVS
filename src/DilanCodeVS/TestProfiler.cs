using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Agent;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using StackFrame = DilanCodeVS.Core.Agent.StackFrame;

namespace DilanCodeVS
{
    /// <summary>
    /// Profile with Dilan: runs the tests alone under Visual Studio's own CPU profiler (VSDiagnostics, the collector of the
    /// Performance Profiler: C++ and .NET, the test host's child processes too) and reads the samples with TraceEvent (both
    /// come with Visual Studio) into a call tree with the time of each function, as a profiler shows it. No model is asked:
    /// the agent only comes in if the user asks it to explain the result.
    /// </summary>
    internal sealed partial class AgentTools
    {
        internal async System.Threading.Tasks.Task<JObject> ProfileTestsAsync(IReadOnlyList<string> names, Action<string> progress, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var ide = Path.GetDirectoryName(_dte.FullName);
            var collector = Path.GetFullPath(Path.Combine(ide, @"..\..\Team Tools\DiagnosticsHub\Collector"));
            var tool = Path.Combine(collector, "VSDiagnostics.exe");
            if (!File.Exists(tool))
                return new JObject
                {
                    ["error"] = "Visual Studio's CPU profiler is not installed (Team Tools\\DiagnosticsHub\\Collector\\VSDiagnostics.exe). Install it from " +
                                "the Visual Studio Installer: Modify > Individual components > \"Profiling tools\" (C++ profiling tools / .NET profiling tools), " +
                                "then profile again.",
                };
            // Visual Studio 2026 ships a configuration that also profiles the child processes (the .NET test host). Before it, the
            // same agent with that option is written here, and the children are added to the session as they start.
            var config = Path.Combine(collector, @"AgentConfigs\CpuUsageWithChildren.json");
            var attachChildren = !File.Exists(config);

            progress("Building…");
            var build = (JObject)await BuildAsync(null, false, ct);
            if (!(bool)build["succeeded"]) return new JObject { ["error"] = "The build failed, so the tests were not profiled. Fix the build first.", ["build"] = build };
            var target = await TestTargetAsync(null);
            var launch = await TestCommandAsync(names, target, ct);
            if (launch == null) return new JObject { ["error"] = "The executable or assembly of the tests was not found (run them once in Test Explorer)." };
            // What the profiler launches must exist, or it only says that an executable does not exist without naming it.
            if (!File.Exists(launch.Value.File))
                return new JObject { ["error"] = "The program that runs the tests was not found: " + launch.Value.File +
                                                 (launch.Value.File.EndsWith("vstest.console.exe", StringComparison.OrdinalIgnoreCase)
                                                     ? ". It comes with Visual Studio's testing tools: install them from the Visual Studio Installer (Modify > Individual components > \"Testing tools core features\")."
                                                     : ". Build the tests and run them once in Test Explorer.") };

            var folder = Path.Combine(Path.GetTempPath(), "Dilan", "profiles");
            Directory.CreateDirectory(folder);
            if (attachChildren)
            {
                config = Path.Combine(folder, "CpuUsageWithChildren.json");
                File.WriteAllText(config, "{ \"Agents\": [ { \"CLSID\": \"4EA90761-2248-496C-B854-3C0399A591A4\", \"Name\": \"DiagnosticsHub.CpuAgent.dll\", " +
                                          "\"Config\": { \"attachToChildProcesses\": true } } ] }");
            }
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var label = Safe(names.Count == 1 ? names[0] : names.Count + " tests");
            var session = Path.Combine(folder, $"{label}-{stamp}.diagsession");
            var id = (new Random().Next(1, 255)).ToString();

            progress("Running the tests under the profiler…");
            var started = DateTime.Now.AddSeconds(-1);
            var start = await RunCollectorAsync(tool, $"start {id} \"/launch:{launch.Value.File}\" \"/launchArgs:{launch.Value.Arguments.Replace("\"", "\\\"")}\" \"/loadConfig:{config}\"", ct);
            if (start.Exit != 0) return new JObject { ["error"] = "The profiler did not start: " + start.Output.Trim() };
            try
            {
                var attached = new HashSet<int>();
                await WaitForExitAsync(launch.Value.File, started, TimeSpan.FromMinutes(10), ct, !attachChildren ? (Func<int, System.Threading.Tasks.Task>)null : async pid =>
                {
                    // The test host and its children, added to the session once each (an agent that attaches them itself ignores it).
                    var fresh = ProcessTree.Descendants(pid).Where(attached.Add).ToList();
                    if (fresh.Count > 0) await RunCollectorAsync(tool, $"update {id} /attach:{string.Join(";", fresh)}", CancellationToken.None);
                });
            }
            finally
            {
                var stop = await RunCollectorAsync(tool, $"stop {id} \"/output:{session}\"", CancellationToken.None);
                if (stop.Exit != 0 && !File.Exists(session)) throw new InvalidOperationException("The profiler did not stop: " + stop.Output.Trim());
            }

            progress("Reading the samples…");
            await RunCollectorAsync(tool, $"expandDiagSession \"{session}\"", ct);
            var expanded = Path.Combine(folder, Path.GetFileNameWithoutExtension(session));
            var etl = Directory.Exists(expanded) ? Directory.GetFiles(expanded, "*.etl", SearchOption.AllDirectories).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault() : null;
            if (etl == null) return new JObject { ["error"] = "The profile has no samples.", ["diagsession"] = session };

            var symbolFolders = new[] { Path.GetDirectoryName(launch.Value.Source), Path.GetDirectoryName(launch.Value.File) }
                .Where(f => f != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // The solution's own binaries: those next to the tests with their symbols (.pdb), as the build leaves them. The
            // packages copied there too (the test platform, xunit, gtest) come without one and are external code.
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(launch.Value.Source), "*.*")
                         .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                         .Where(f => File.Exists(Path.ChangeExtension(f, ".pdb"))))
                own.Add(Path.GetFileNameWithoutExtension(file));
            // Without any symbols, everything next to the tests, as before.
            if (own.Count == 0)
                foreach (var file in Directory.GetFiles(Path.GetDirectoryName(launch.Value.Source), "*.*").Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                    own.Add(Path.GetFileNameWithoutExtension(file));
            CallTree tree;
            try
            {
                tree = await System.Threading.Tasks.Task.Run(() => Read(etl, Path.GetFileNameWithoutExtension(launch.Value.File), symbolFolders, own, ct), ct);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is OutOfMemoryException))
            {
                // The reader of the samples (TraceEvent, part of Visual Studio) is missing or older here: the profile is still
                // there, and Visual Studio's own report shows it.
                return new JObject { ["error"] = "The samples could not be read here (" + ex.Message + "). Open the profile in Visual Studio's profiler.", ["diagsession"] = session };
            }
            try { Directory.Delete(expanded, true); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }

            bool Own(string name) => name.IndexOf('!') > 0 && own.Contains(name.Substring(0, name.IndexOf('!')));
            return new JObject
            {
                ["tests"] = new JArray(names),
                ["diagsession"] = session,
                ["samples"] = tree.Samples,
                ["cpuMs"] = Math.Round(tree.Root.Total * tree.MsPerSample, 1),
                ["tree"] = tree.ToJson(),
                ["functions"] = new JArray(tree.Functions().Where(f => Own(f.Name) || f.Self * 20 >= tree.Root.Total).Take(60).Select(f => new JObject
                {
                    ["name"] = f.Name, ["self"] = Math.Round(f.Self * tree.MsPerSample, 1), ["total"] = Math.Round(f.Total * tree.MsPerSample, 1),
                    ["file"] = f.File, ["line"] = f.Line,
                })),
                ["summary"] = tree.Summary(Own),
            };
        }

        private static string Safe(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Length > 60 ? name.Substring(0, 60) : name;
        }

        private static async System.Threading.Tasks.Task<(int Exit, string Output)> RunCollectorAsync(string tool, string arguments, CancellationToken ct)
        {
            var info = new ProcessStartInfo(tool, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                while (!process.HasExited)
                {
                    if (ct.IsCancellationRequested) { try { process.Kill(); } catch (InvalidOperationException) { } ct.ThrowIfCancellationRequested(); }
                    await System.Threading.Tasks.Task.Delay(100, CancellationToken.None);
                }
                return (process.ExitCode, await output + await error);
            }
        }

        /// <summary>Waits until the program the collector launched has ended (it starts it itself, so it is found by its path).</summary>
        private static async System.Threading.Tasks.Task WaitForExitAsync(string file, DateTime started, TimeSpan limit, CancellationToken ct,
            Func<int, System.Threading.Tasks.Task> whileRunning = null)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var end = DateTime.Now + limit;
            Process launched = null;
            for (var tries = 0; launched == null && tries < 100; tries++)
            {
                var candidates = Process.GetProcessesByName(name);
                launched = candidates.FirstOrDefault(p =>
                {
                    try { return p.StartTime >= started && string.Equals(p.MainModule?.FileName, file, StringComparison.OrdinalIgnoreCase); }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) { return false; }
                });
                foreach (var other in candidates) if (other != launched) other.Dispose();
                if (launched == null) await System.Threading.Tasks.Task.Delay(100, ct);
            }
            // Not found: it already ended (a short test).
            if (launched == null) return;
            using (launched)
                while (!launched.HasExited)
                {
                    if (DateTime.Now > end) { try { launched.Kill(); } catch (InvalidOperationException) { } return; }
                    if (whileRunning != null)
                        try { await whileRunning(launched.Id); }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) { Debug.WriteLine("[Dilan] attach: " + ex.Message); }
                    await System.Threading.Tasks.Task.Delay(200, ct);
                }
        }

        /// <summary>The CPU samples of the launched program and its child processes (the test host), with their stacks, as a call tree.</summary>
        private static CallTree Read(string etl, string program, IReadOnlyList<string> symbolFolders, ICollection<string> own, CancellationToken ct)
        {
            var etlx = Path.ChangeExtension(etl, ".etlx");
            TraceLog.CreateFromEventTraceLogFile(etl, etlx);
            // Just My Code: the modules next to the tests (the test executable or assembly and the program's libraries).
            var tree = new CallTree { Own = module => own.Contains(module) };
            using (var log = new TraceLog(etlx))
            {
                var roots = log.Processes.Where(p => string.Equals(p.Name, program, StringComparison.OrdinalIgnoreCase)).ToList();
                var ids = new HashSet<int>(roots.Select(p => p.ProcessID));
                // Their children (the .NET test host), and theirs.
                for (var grew = true; grew;)
                {
                    grew = false;
                    foreach (var p in log.Processes)
                        // conhost is the console window of a console program, not part of it.
                        if (!ids.Contains(p.ProcessID) && ids.Contains(p.ParentID) && !string.Equals(p.Name, "conhost", StringComparison.OrdinalIgnoreCase))
                        { ids.Add(p.ProcessID); grew = true; }
                }
                var processes = log.Processes.Where(p => ids.Contains(p.ProcessID)).ToList();
                // Local symbols only (the build folders): nothing is downloaded.
                using (var reader = new SymbolReader(TextWriter.Null, string.Join(";", symbolFolders)) { SecurityCheck = path => true })
                {
                    foreach (var process in processes)
                        foreach (var module in process.LoadedModules)
                        {
                            ct.ThrowIfCancellationRequested();
                            var path = module.ModuleFile?.FilePath ?? "";
                            if (path.IndexOf(@"\Windows\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            try { log.CodeAddresses.LookupSymbolsForModule(reader, module.ModuleFile); }
                            catch (Exception ex) when (!(ex is OperationCanceledException)) { Debug.WriteLine("[Dilan] symbols of " + path + ": " + ex.Message); }
                        }
                    var lines = new Dictionary<CodeAddressIndex, (string, int)>();
                    (string File, int Line) SourceOf(TraceCallStack frame)
                    {
                        var address = frame.CodeAddress.CodeAddressIndex;
                        if (lines.TryGetValue(address, out var known)) return known;
                        (string, int) found = (null, 0);
                        try
                        {
                            if (!string.IsNullOrEmpty(frame.CodeAddress.FullMethodName))
                            {
                                var source = log.CodeAddresses.GetSourceLine(reader, address);
                                if (source?.SourceFile != null) found = (source.SourceFile.BuildTimeFilePath, source.LineNumber);
                            }
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) { Debug.WriteLine("[Dilan] source line: " + ex.Message); }
                        return lines[address] = found;
                    }

                    double first = double.MaxValue, last = 0;
                    foreach (var process in processes)
                        foreach (var sample in process.EventsInProcess.ByEventType<SampledProfileTraceData>())
                        {
                            ct.ThrowIfCancellationRequested();
                            var stack = sample.CallStack();
                            if (stack == null) continue;
                            first = Math.Min(first, sample.TimeStampRelativeMSec);
                            last = Math.Max(last, sample.TimeStampRelativeMSec);
                            var frames = new List<StackFrame>();
                            for (var frame = stack; frame != null; frame = frame.Caller)
                            {
                                var (file, line) = SourceOf(frame);
                                frames.Add(new StackFrame { Module = frame.CodeAddress.ModuleName, Function = frame.CodeAddress.FullMethodName, File = file, Line = line });
                            }
                            frames.Reverse();
                            tree.Add(frames);
                        }
                    // The sampling interval: the CPU agent samples at 1 kHz by default.
                    tree.MsPerSample = 1;
                }
            }
            try { File.Delete(etlx); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return tree;
        }
    }
}
