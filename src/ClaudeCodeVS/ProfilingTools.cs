using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ClaudeCodeVS.Core.Ide;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Perfilado por muestreo con el depurador y apertura de volcados.</summary>
    internal sealed partial class AgentTools
    {
        private IdeTool[] ProfilingTools() => new[]
        {
            new IdeTool("profileSample",
                "Find where a running debugged program spends time: pauses it repeatedly and aggregates the stacks. " +
                "Start it first (debugStart). Results are approximate and include waiting threads.",
                false, (a, ct) => SampleAsync((int?)a["seconds"] ?? 10, (int?)a["intervalMs"] ?? 250, ct),
                "seconds:integer", "intervalMs:integer"),
            new IdeTool("openDump",
                "Open a crash or hang dump (.dmp) in Visual Studio. The user then clicks 'Debug with Managed Only' (or Mixed) on the summary page; " +
                "after that use debugState and debugThreads.",
                false, async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    var path = (string)a["dumpPath"];
                    if (!File.Exists(path)) throw new FileNotFoundException("File not found: " + path);
                    _dte.ItemOperations.OpenFile(path);
                    return "Dump opened. Ask the user to start debugging it from the summary page, then call debugState and debugThreads.";
                }, "dumpPath:string!"),
        };

        private async System.Threading.Tasks.Task<JToken> SampleAsync(int seconds, int intervalMs, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var debugger = _dte.Debugger;
            if (debugger.CurrentMode != dbgDebugMode.dbgRunMode)
                throw new InvalidOperationException("The program must be running under the debugger (debugStart, and not paused).");

            var end = DateTime.UtcNow.AddSeconds(Math.Max(1, Math.Min(seconds, 120)));
            var self = new Dictionary<string, int>();
            var total = new Dictionary<string, int>();
            var samples = 0;
            // Solo interesan los hilos que están ejecutando código de la solución.
            var modules = new HashSet<string>(_workspace.CurrentSolution.Projects.Select(p => p.AssemblyName), StringComparer.OrdinalIgnoreCase);
            while (DateTime.UtcNow < end)
            {
                await Task.Delay(Math.Max(50, intervalMs), ct);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                if (debugger.CurrentMode != dbgDebugMode.dbgRunMode) break;
                debugger.Break(true);
                if (debugger.CurrentMode != dbgDebugMode.dbgBreakMode) break;
                try
                {
                    foreach (EnvDTE.Thread thread in debugger.CurrentProgram.Threads)
                    {
                        var frames = Frames(thread, modules);
                        if (frames.Count == 0) continue;
                        self[frames[0]] = self.TryGetValue(frames[0], out var n) ? n + 1 : 1;
                        foreach (var frame in frames.Distinct()) total[frame] = total.TryGetValue(frame, out var m) ? m + 1 : 1;
                    }
                    samples++;
                }
                finally
                {
                    // Nunca dejar el programa parado por el muestreo.
                    if (debugger.CurrentMode == dbgDebugMode.dbgBreakMode) debugger.Go(false);
                }
            }

            JArray Top(Dictionary<string, int> counts) => new JArray(counts.OrderByDescending(p => p.Value).Take(25)
                .Select(p => new JObject { ["function"] = p.Key, ["samples"] = p.Value }));
            return new JObject { ["samples"] = samples, ["onTopOfStack"] = Top(self), ["anywhereInStack"] = Top(total) };
        }

        /// <summary>La pila sin marcos ficticios; vacía si el hilo no pasa por código de la solución.</summary>
        private static List<string> Frames(EnvDTE.Thread thread, ICollection<string> modules)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var frames = new List<string>();
            var own = false;
            try
            {
                foreach (EnvDTE.StackFrame frame in thread.StackFrames)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (frame.FunctionName.StartsWith("[", StringComparison.Ordinal)) continue;
                    own |= modules.Contains(Path.GetFileNameWithoutExtension(frame.Module ?? ""));
                    frames.Add(frame.FunctionName);
                    if (frames.Count >= 30) break;
                }
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is NotImplementedException || ex is NotSupportedException) { }
            return own ? frames : new List<string>();
        }
    }
}
