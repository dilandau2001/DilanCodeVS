using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeCodeVS.Core.Ide;
using EnvDTE;
using EnvDTE90;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Process = EnvDTE.Process;

namespace ClaudeCodeVS
{
    /// <summary>Depuración avanzada: adjuntarse, hilos (bloqueos) y parar al lanzarse una excepción.</summary>
    internal sealed partial class AgentTools
    {
        private IdeTool[] DebuggerTools() => new[]
        {
            new IdeTool("debugProcesses", "List local processes that the debugger can attach to, filtered by name.", true,
                async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    return Processes((string)a["filter"]);
                }, "filter:string"),
            new IdeTool("debugAttach", "Attach the debugger to a running local process by id (see debugProcesses).", false,
                async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    Attach((int)a["processId"]);
                    return "Attached. Use debugControl with action 'pause' to stop it, or set breakpoints.";
                }, "processId:integer!"),
            new IdeTool("debugThreads", "While paused, get every thread with its call stack. Use it to diagnose hangs and deadlocks.", true,
                async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    return Threads();
                }),
            new IdeTool("breakOnException", "Make the debugger stop (or not) when a .NET exception type is thrown, e.g. System.NullReferenceException.", false,
                async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    return BreakOnException((string)a["exceptionType"], (bool?)a["enabled"] ?? true);
                }, "exceptionType:string!", "enabled:boolean"),
        };

        private JArray Processes(string filter)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new JArray();
            foreach (Process process in _dte.Debugger.LocalProcesses)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (filter != null && process.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Add(new JObject { ["processId"] = process.ProcessID, ["name"] = process.Name });
                if (result.Count >= 100) break;
            }
            return result;
        }

        private void Attach(int processId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (Process process in _dte.Debugger.LocalProcesses)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (process.ProcessID != processId) continue;
                process.Attach();
                return;
            }
            throw new ArgumentException("No process with id " + processId);
        }

        private void SelectFrame(int index)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode) return;
            var i = 0;
            foreach (EnvDTE.StackFrame frame in _dte.Debugger.CurrentThread.StackFrames)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (i++ != index) continue;
                _dte.Debugger.CurrentStackFrame = frame;
                return;
            }
        }

        private static void Read(JObject item, string key, Func<object> read)
        {
            try
            {
                var value = read();
                if (value != null) item[key] = JToken.FromObject(value);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is NotImplementedException || ex is NotSupportedException) { }
        }

        private JArray Threads()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                throw new InvalidOperationException("The debugger is not paused (debugControl action 'pause').");
            var result = new JArray();
            foreach (Thread thread in _dte.Debugger.CurrentProgram.Threads)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var item = new JObject();
                // Los hilos nativos o del sistema no admiten todas las propiedades.
                Read(item, "id", () => { ThreadHelper.ThrowIfNotOnUIThread(); return thread.ID; });
                Read(item, "name", () => { ThreadHelper.ThrowIfNotOnUIThread(); return thread.Name; });
                Read(item, "location", () => { ThreadHelper.ThrowIfNotOnUIThread(); return thread.Location; });
                var frames = new JArray();
                try
                {
                    foreach (EnvDTE.StackFrame frame in thread.StackFrames)
                    {
                        ThreadHelper.ThrowIfNotOnUIThread();
                        frames.Add(frame.FunctionName);
                        if (frames.Count >= 15) break;
                    }
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is NotImplementedException || ex is NotSupportedException) { }
                item["frames"] = frames;
                result.Add(item);
                if (result.Count >= 60) break;
            }
            return result;
        }

        private JToken BreakOnException(string type, bool enabled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var group = ((Debugger3)_dte.Debugger).ExceptionGroups.Item("Common Language Runtime Exceptions");
            ExceptionSetting setting;
            try { setting = group.Item(type); }
            catch (Exception) { setting = group.NewException(type, 0); }
            group.SetBreakWhenThrown(enabled, setting);
            return $"Break when thrown {(enabled ? "enabled" : "disabled")} for {type}";
        }
    }
}
