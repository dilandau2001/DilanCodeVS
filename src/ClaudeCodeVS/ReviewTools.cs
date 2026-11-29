using System;
using System.IO;
using System.Linq;
using System.Windows;
using ClaudeCodeVS.Core.Ide;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;

namespace ClaudeCodeVS
{
    /// <summary>Hallazgos de una revisión en la Lista de errores y portapapeles.</summary>
    internal sealed partial class AgentTools
    {
        private ErrorListProvider _findings;

        private IdeTool[] ReviewTools() => new[]
        {
            new IdeTool("reportFindings",
                "Show code review findings in the Visual Studio Error List, replacing earlier ones. findings is a JSON array of " +
                "{\"file\": absolute path, \"line\": 1-based, \"severity\": \"error\"|\"warning\"|\"info\", \"message\": text}.",
                true, (a, ct) => ReportAsync(a["findings"]), "findings:array!"),
            new IdeTool("setClipboard", "Copy text to the user's clipboard, e.g. a commit message to paste in Git Changes.", false,
                async (a, ct) =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    Clipboard.SetText((string)a["text"]);
                    return "Copied to the clipboard.";
                }, "text:string!"),
        };

        private async System.Threading.Tasks.Task<JToken> ReportAsync(JToken findings)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            // Algunos modelos envían la lista como texto.
            var list = findings as JArray ?? JArray.Parse((string)findings);
            if (_findings == null)
                _findings = new ErrorListProvider(ServiceProvider.GlobalProvider) { ProviderName = "Claude", ProviderGuid = new Guid("7d0b5a3e-2f7a-4a0c-9a8b-4f6d2c9e1b55") };
            _findings.Tasks.Clear();
            foreach (var finding in list.Take(200))
            {
                var path = (string)finding["file"] ?? "";
                if (path.Length > 0 && !Path.IsPathRooted(path) && _host.WorkspaceFolder != null) path = Path.Combine(_host.WorkspaceFolder, path);
                var line = Math.Max(1, (int?)finding["line"] ?? 1);
                var severity = (string)finding["severity"];
                var task = new ErrorTask
                {
                    Text = "Claude: " + (string)finding["message"],
                    Document = path,
                    Line = line - 1,
                    Column = 0,
                    Category = TaskCategory.CodeSense,
                    ErrorCategory = severity == "error" ? TaskErrorCategory.Error : severity == "info" ? TaskErrorCategory.Message : TaskErrorCategory.Warning,
                };
                task.Navigate += (s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    _host.OpenAtLine(path, line);
                };
                _findings.Tasks.Add(task);
            }
            _findings.Show();
            return $"Shown {_findings.Tasks.Count} finding(s) in the Error List.";
        }
    }
}
