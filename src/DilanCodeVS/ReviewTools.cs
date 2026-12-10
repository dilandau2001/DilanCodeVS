using System;
using System.IO;
using System.Linq;
using System.Windows;
using DilanCodeVS.Core.Ide;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS
{
    /// <summary>Findings of a review in the Error List and the clipboard.</summary>
    internal sealed partial class AgentTools
    {
        private ErrorListProvider _findings;

        /// <summary>A convention the agent proposes to save (suggestConvention): the panel offers it to the user.</summary>
        internal static event Action<string> ConventionSuggested;

        private IdeTool[] ReviewTools() => new[]
        {
            new IdeTool("reportFindings",
                "Show code review findings in the Visual Studio Error List, replacing earlier ones. findings is a JSON array of " +
                "{\"file\": absolute path, \"line\": 1-based, \"severity\": \"error\"|\"warning\"|\"info\", \"message\": text}.",
                true, (a, ct) => ReportAsync(a["findings"]), "findings:array!"),
            new IdeTool("suggestConvention",
                "Offer the user to save a convention of this project that they just taught you (in one short sentence, e.g. \"Return " +
                "Result<T> instead of throwing exceptions in the services\"), so later conversations follow it without being told. The user " +
                "chooses whether to save it in the project's CLAUDE.md (shared) or CLAUDE.local.md (only theirs). It does not stop your work.",
                true, (a, ct) =>
                {
                    var rule = DilanCodeVS.Core.Prompts.Conventions.Clean((string)a["rule"]);
                    if (rule.Length == 0) return System.Threading.Tasks.Task.FromResult<JToken>("rule is required: the convention in one sentence.");
                    ConventionSuggested?.Invoke(rule);
                    return System.Threading.Tasks.Task.FromResult<JToken>("Offered to the user, who decides whether to save it. Go on with the task, following it.");
                }, "rule:string!"),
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
            // Some models send the list as text.
            var list = findings as JArray ?? JArray.Parse((string)findings);
            if (_findings == null)
                _findings = new ErrorListProvider(ServiceProvider.GlobalProvider) { ProviderName = "Claude", ProviderGuid = new Guid("7d0b5a3e-2f7a-4a0c-9a8b-4f6d2c9e1b55") };
            _findings.Tasks.Clear();
            var marks = new System.Collections.Generic.List<Finding>();
            foreach (var finding in list.Take(200))
            {
                var path = (string)finding["file"] ?? "";
                if (path.Length > 0 && !Path.IsPathRooted(path) && _host.WorkspaceFolder != null) path = Path.Combine(_host.WorkspaceFolder, path);
                var line = Math.Max(1, (int?)finding["line"] ?? 1);
                var severity = (string)finding["severity"];
                var task = new ErrorTask
                {
                    Text = "Dilan: " + (string)finding["message"],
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
                marks.Add(new Finding { File = path, Line = line, Severity = severity, Message = (string)finding["message"] });
            }
            // Next to the line too, where the user reads the code.
            FindingMarks.Set(marks);
            _findings.Show();
            return $"Shown {_findings.Tasks.Count} finding(s) in the Error List and underlined on their lines.";
        }
    }
}
