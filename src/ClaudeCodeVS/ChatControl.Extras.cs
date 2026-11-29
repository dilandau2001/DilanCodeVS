using System;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Peticiones de control al CLI y acciones sobre el editor pedidas desde el panel.</summary>
    internal sealed partial class ChatControl
    {
        private async Task ControlRequestAsync(string tab, JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var key = (string)message["key"];
            var request = (string)message["request"];
            var arguments = message["args"] as JObject;
            try
            {
                switch (request)
                {
                    case "side_question":
                    case "get_usage":
                    case "list_permission_rules":
                    case "get_hooks_listing":
                    case "get_memory_dialog":
                    case "get_skills_dialog":
                    case "remote_control":
                    case "stop_task":
                        break;
                    case "set_output_style":
                        // La página solo puede cambiar este ajuste, no cualquiera.
                        request = "update_settings";
                        arguments = new JObject
                        {
                            ["source"] = "userSettings",
                            ["settings"] = new JObject { ["outputStyle"] = (string)arguments?["style"] },
                        };
                        break;
                    default:
                        throw new InvalidOperationException("Request not allowed: " + request);
                }
                var result = await For(tab).RequestAsync(request, arguments);
                PostTo(tab, "control", new { key, result });
            }
            catch (Exception ex) { PostTo(tab, "control", new { key, error = ex.Message }); }
        }

        /// <summary>Inserta un bloque de código del chat en el editor activo, sustituyendo la selección.</summary>
        private void InsertCode(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = _package.Host.ActiveView();
            if (view == null)
            {
                _package.Host.Status("Claude: open a file to insert the code.");
                return;
            }
            var newLine = view.Options.GetOptionValue(Microsoft.VisualStudio.Text.Editor.DefaultOptions.NewLineCharacterOptionId);
            var span = view.Selection.StreamSelectionSpan.SnapshotSpan;
            view.TextBuffer.Replace(span.TranslateTo(view.TextBuffer.CurrentSnapshot, SpanTrackingMode.EdgeInclusive), text.Replace("\r\n", "\n").Replace("\n", newLine));
            view.VisualElement.Focus();
        }
    }
}
