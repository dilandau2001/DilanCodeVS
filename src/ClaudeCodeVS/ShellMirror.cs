using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Copia en la ventana de Salida las órdenes que ejecuta Claude y lo que responden.</summary>
    internal sealed class ShellMirror
    {
        private static readonly Guid PaneId = new Guid("8a3b6f0e-2d4c-4f1a-b7e9-5c0d9a1e7f22");
        private readonly HashSet<string> _commands = new HashSet<string>();

        public async Task ShowAsync(JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!(message["message"]?["content"] is JArray content)) return;
            foreach (var block in content.OfType<JObject>())
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var type = (string)block["type"];
                var name = (string)block["name"];
                if (type == "tool_use" && (name == "Bash" || name == "PowerShell"))
                {
                    _commands.Add((string)block["id"]);
                    Write("> " + (string)block["input"]?["command"]);
                }
                else if (type == "tool_result" && _commands.Remove((string)block["tool_use_id"] ?? ""))
                {
                    var result = block["content"];
                    Write(result is JArray parts
                        ? string.Join("\n", parts.Select(p => (string)p["text"]))
                        : (string)result);
                }
            }
        }

        private static void Write(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Package.GetGlobalService(typeof(SVsOutputWindow)) is IVsOutputWindow window)) return;
            var id = PaneId;
            if (window.GetPane(ref id, out var pane) != 0 || pane == null)
            {
                window.CreatePane(ref id, "Claude Shell", 1, 0);
                window.GetPane(ref id, out pane);
            }
            pane?.OutputStringThreadSafe(text + "\n");
        }
    }
}
