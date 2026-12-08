using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using DilanCodeVS.Core.Ide;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Process = System.Diagnostics.Process;

namespace DilanCodeVS
{
    /// <summary>Output window and screenshots of the application.</summary>
    internal sealed partial class AgentTools
    {
        private IdeTool[] InfoTools() => new[]
        {
            new IdeTool("readOutput",
                "Read the Visual Studio Output window (pane 'Build', 'Debug', 'Tests'...). Debug has Trace output and first-chance exceptions. Returns the last lines, optionally filtered.",
                true, (a, ct) => ReadOutputAsync((string)a["pane"] ?? "Debug", (string)a["contains"], (int?)a["lines"] ?? 200),
                "pane:string", "contains:string", "lines:integer"),
            new IdeTool("captureWindow",
                "Take a screenshot of a window (title fragment), e.g. the app being developed. Returns the PNG path; open it with the Read tool to see it.",
                false, (a, ct) => CaptureAsync((string)a["title"]), "title:string!"),
        };

        private async System.Threading.Tasks.Task<JToken> ReadOutputAsync(string pane, string contains, int lines)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var names = new JArray();
            var panes = _dte.ToolWindows.OutputWindow.OutputWindowPanes;
            var build = string.Equals(pane, "Build", StringComparison.OrdinalIgnoreCase);
            var debug = string.Equals(pane, "Debug", StringComparison.OrdinalIgnoreCase);
            foreach (OutputWindowPane candidate in panes)
            {
                names.Add(candidate.Name);
                // Names change with the language: Build and Debug are recognised by their GUID.
                Guid.TryParse(candidate.Guid, out var id);
                if (!(build && id == BuildPane) && !(debug && id == DebugPane)
                    && candidate.Name.IndexOf(pane, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var document = candidate.TextDocument;
                var all = Core.Agent.DebuggerText.WithoutStackTraceWarnings(document.StartPoint.CreateEditPoint().GetText(document.EndPoint)
                        .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                    .Where(l => contains == null || l.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
                    // Module loads and thread exits fill the Debug pane and say nothing about the bug.
                    .Where(l => !debug || contains != null || !Core.Agent.DebuggerText.IsNoise(l))
                    .ToArray();
                var count = Math.Max(1, Math.Min(lines, 1000));
                return string.Join("\n", all.Skip(Math.Max(0, all.Length - count)));
            }
            return new JObject { ["error"] = "Pane not found", ["panes"] = names };
        }

        private static readonly Guid DebugPane = new Guid("FC076020-078A-11D1-A7DF-00A0C9110051");

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out Rect rect);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr window, IntPtr hdc, uint flags);

        private async System.Threading.Tasks.Task<JToken> CaptureAsync(string title)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var processes = Process.GetProcesses();
            var match = processes.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero
                && p.MainWindowTitle.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0);
            if (match == null)
                throw new ArgumentException("No window title contains '" + title + "'. Open windows: "
                    + string.Join(" | ", processes.Select(p => p.MainWindowTitle).Where(t => t.Length > 0).Take(30)));

            if (!GetWindowRect(match.MainWindowHandle, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
                throw new InvalidOperationException("The window has no visible area (is it minimized?).");
            using (var bitmap = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top))
            {
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    var hdc = graphics.GetHdc();
                    var printed = PrintWindow(match.MainWindowHandle, hdc, 2 /* PW_RENDERFULLCONTENT */);
                    graphics.ReleaseHdc(hdc);
                    if (!printed) throw new InvalidOperationException("Windows could not capture that window.");
                }
                var folder = Path.Combine(Path.GetTempPath(), "claude-vs-captures");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".png");
                bitmap.Save(path, ImageFormat.Png);
                return new JObject { ["path"] = path, ["window"] = match.MainWindowTitle };
            }
        }
    }
}
