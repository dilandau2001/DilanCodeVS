using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Cli;
using EnvDTE;
using EnvDTE80;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace DilanCodeVS
{
    /// <summary>
    /// "Fix with Dilan": asks only for the changes, applies them in the editor and they stay pending
    /// Keep or Undo, without going through the chat.
    /// </summary>
    internal static class QuickFix
    {
        private static bool _running;

        public static string Executable(DilanCodePackage package, out string folder)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            folder = package.Host.WorkspaceFolder;
            if (folder == null || !package.Options.TrustedFolders.Split('|').Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                package.Host.Status("Dilan: open the panel and trust the folder before asking for changes in the editor.");
                return null;
            }
            return ClaudeLocator.Find(package.Options.ClaudePath)
                ?? throw new InvalidOperationException("claude.exe was not found. Install Claude Code or set its path in Extensions > Dilan > Settings > Claude.");
        }

        /// <param name="line">0-based line with the problem.</param>
        /// <param name="hint">Message already known (Error List); can be null.</param>
        public static async Task FixAsync(DilanCodePackage package, IWpfTextView view, int line, string hint)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_running)
            {
                package.Host.Status("Dilan: a fix is already in progress.");
                return;
            }
            if (view == null || !view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document)) return;
            var executable = Executable(package, out var folder);
            if (executable == null) return;

            var buffer = view.TextDataModel.DocumentBuffer;
            var before = buffer.CurrentSnapshot.GetText();
            if (line >= buffer.CurrentSnapshot.LineCount) return;
            var lineText = buffer.CurrentSnapshot.GetLineFromLineNumber(line).GetText();
            var path = document.FilePath;
            var problems = await ProblemsAsync(package, path, line);
            if (hint != null && !problems.Any(p => p.Contains(hint))) problems.Insert(0, hint);
            var problem = problems.Count > 0 ? string.Join("; ", problems) : "the warning or error reported by the editor on this line";

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            package.Host.Status("Dilan is preparing the fix…");
            _running = true;
            try
            {
                string answer;
                using (var completer = new Completer(executable, folder, package.Options.Model, EditBlocks.SystemPrompt))
                using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
                    answer = await completer.CompleteAsync(EditBlocks.BuildPrompt(Path.GetFileName(path), before, line + 1, lineText, problem),
                        timeout.Token, keepWarm: false, raw: true);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (buffer.CurrentSnapshot.GetText() != before)
                {
                    package.Host.Status("Dilan: the file changed while it was thinking; try again.");
                    return;
                }
                var after = EditBlocks.Apply(before, answer);
                ChangeReview.Instance.Remember(path, before);
                ChangeReview.Replace(buffer, after);
                ChangeReview.Instance.Refresh();
                package.Host.Status("Dilan proposed a fix: review it with Keep or Undo.");
            }
            finally { _running = false; }
        }

        private static async System.Threading.Tasks.Task<List<string>> ProblemsAsync(DilanCodePackage package, string path, int line)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var problems = new List<string>();
            var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
            var items = dte.ToolWindows.ErrorList.ErrorItems;
            for (var i = 1; i <= Math.Min(items.Count, 500); i++)
            {
                var item = items.Item(i);
                if (item.Line - 1 == line && string.Equals(item.FileName, path, StringComparison.OrdinalIgnoreCase))
                    problems.Add(item.Description);
            }

            var components = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
            var solution = components.GetService<VisualStudioWorkspace>().CurrentSolution;
            await TaskScheduler.Default;
            var id = solution.GetDocumentIdsWithFilePath(path).FirstOrDefault();
            if (id != null)
            {
                var model = await solution.GetDocument(id).GetSemanticModelAsync();
                if (model != null)
                    problems.AddRange(model.GetDiagnostics()
                        .Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Location.GetLineSpan().StartLinePosition.Line == line)
                        .Select(d => d.Id + ": " + d.GetMessage()));
            }
            return problems.Distinct().Take(5).ToList();
        }

        /// <summary>Fixes the entry selected in the Error List.</summary>
        public static async Task FixSelectedErrorAsync(DilanCodePackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var table = (IErrorList)Package.GetGlobalService(typeof(SVsErrorList));
            var entry = table?.TableControl.SelectedEntries.FirstOrDefault();
            object document = null, number = null, text = null;
            entry?.TryGetValue(Microsoft.VisualStudio.Shell.TableManager.StandardTableKeyNames.DocumentName, out document);
            entry?.TryGetValue(Microsoft.VisualStudio.Shell.TableManager.StandardTableKeyNames.Line, out number);
            entry?.TryGetValue(Microsoft.VisualStudio.Shell.TableManager.StandardTableKeyNames.Text, out text);
            if (!(document is string path) || !(number is int line))
            {
                package.Host.Status("Dilan: select an Error List entry that has a file and line.");
                return;
            }
            var message = text as string;
            if (!File.Exists(path)) return;
            package.Host.OpenAtLine(path, line + 1);
            await FixAsync(package, package.Host.ActiveView(), line, message);
        }
    }
}
