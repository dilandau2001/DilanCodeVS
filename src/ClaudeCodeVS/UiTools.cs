using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using ClaudeCodeVS.Core.Ide;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Condition = System.Windows.Automation.Condition;

namespace ClaudeCodeVS
{
    /// <summary>Ver y manejar la interfaz de la aplicación que se está depurando (UI Automation).</summary>
    internal sealed partial class AgentTools
    {
        private IdeTool[] UiTools() => new[]
        {
            new IdeTool("uiTree", "List the controls (type, name, automationId, value) of the windows of the app being debugged.", true,
                (a, ct) => UiTreeAsync((string)a["filter"], ct), "filter:string"),
            new IdeTool("uiAction",
                "Act on a control of the app being debugged. action: invoke, setValue, toggle, select or focus. Identify it with automationId or name (see uiTree).",
                false, (a, ct) => UiActionAsync((string)a["action"], (string)a["automationId"], (string)a["name"], (string)a["value"], ct),
                "action:string!", "automationId:string", "name:string", "value:string"),
        };

        /// <summary>Solo se tocan los procesos que Visual Studio está depurando.</summary>
        private async System.Threading.Tasks.Task<List<AutomationElement>> DebuggedWindowsAsync(CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var ids = DebuggedProcessIds();
            if (ids.Count == 0) throw new InvalidOperationException("No application is being debugged (see debugStart).");
            if (_dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode)
                throw new InvalidOperationException("The app is paused in the debugger, so its windows do not respond. Continue first.");
            await System.Threading.Tasks.TaskScheduler.Default;
            return AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition)
                .Cast<AutomationElement>()
                .Where(w => ids.Contains(w.Current.ProcessId))
                .ToList();
        }

        private HashSet<int> DebuggedProcessIds()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var ids = new HashSet<int>();
            foreach (Process process in _dte.Debugger.DebuggedProcesses)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ids.Add(process.ProcessID);
            }
            return ids;
        }

        private static IEnumerable<AutomationElement> Controls(IEnumerable<AutomationElement> windows, CancellationToken ct)
        {
            var walker = TreeWalker.ControlViewWalker;
            var pending = new Stack<AutomationElement>(windows.Reverse());
            var seen = 0;
            while (pending.Count > 0 && seen++ < 2000)
            {
                ct.ThrowIfCancellationRequested();
                var element = pending.Pop();
                yield return element;
                var children = new List<AutomationElement>();
                for (var child = walker.GetFirstChild(element); child != null && children.Count < 200; child = walker.GetNextSibling(child))
                    children.Add(child);
                children.Reverse();
                foreach (var child in children) pending.Push(child);
            }
        }

        private static JObject Control(AutomationElement element)
        {
            var current = element.Current;
            var item = new JObject { ["type"] = current.ControlType.ProgrammaticName.Replace("ControlType.", "") };
            if (current.Name?.Length > 0) item["name"] = current.Name.Length > 120 ? current.Name.Substring(0, 120) + "…" : current.Name;
            if (current.AutomationId?.Length > 0) item["automationId"] = current.AutomationId;
            if (!current.IsEnabled) item["enabled"] = false;
            // Las contraseñas no se leen.
            if (!current.IsPassword && element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
                item["value"] = ((ValuePattern)value).Current.Value;
            return item;
        }

        private async System.Threading.Tasks.Task<JToken> UiTreeAsync(string filter, CancellationToken ct)
        {
            var windows = await DebuggedWindowsAsync(ct);
            var result = new JArray();
            foreach (var element in Controls(windows, ct))
            {
                var item = Control(element);
                if (filter != null && item.ToString().IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Add(item);
                if (result.Count >= 300) break;
            }
            return result;
        }

        private async System.Threading.Tasks.Task<JToken> UiActionAsync(string action, string automationId, string name, string value, CancellationToken ct)
        {
            if (automationId == null && name == null) throw new ArgumentException("Pass automationId or name.");
            var windows = await DebuggedWindowsAsync(ct);
            var target = Controls(windows, ct).FirstOrDefault(e =>
                    (automationId == null || e.Current.AutomationId == automationId) && (name == null || e.Current.Name == name))
                ?? throw new ArgumentException("Control not found (see uiTree).");
            object pattern;
            switch (action)
            {
                case "invoke" when target.TryGetCurrentPattern(InvokePattern.Pattern, out pattern):
                    ((InvokePattern)pattern).Invoke();
                    break;
                case "setValue" when target.TryGetCurrentPattern(ValuePattern.Pattern, out pattern):
                    ((ValuePattern)pattern).SetValue(value ?? "");
                    break;
                case "toggle" when target.TryGetCurrentPattern(TogglePattern.Pattern, out pattern):
                    ((TogglePattern)pattern).Toggle();
                    break;
                case "select" when target.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern):
                    ((SelectionItemPattern)pattern).Select();
                    break;
                case "focus":
                    target.SetFocus();
                    break;
                default:
                    throw new InvalidOperationException("The control does not support the action " + action);
            }
            return new JObject { ["done"] = action, ["control"] = Control(target) };
        }
    }
}
