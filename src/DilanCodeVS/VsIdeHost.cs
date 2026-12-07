using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Ide;
using EnvDTE;
using EnvDTE80;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Threading;
using Microsoft;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Task = System.Threading.Tasks.Task;
using Document = EnvDTE.Document;
using Diagnostic = DilanCodeVS.Core.Ide.Diagnostic;
using TextDocument = EnvDTE.TextDocument;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace DilanCodeVS
{
    internal sealed class VsIdeHost : IIdeHost
    {
        private DTE2 _dte;
        private IVsSolution _solution;
        private IVsTextManager _textManager;
        private IVsEditorAdaptersFactoryService _adapters;
        private DiffManager _diffs;
        private IWpfTextView _lastDocumentView;
        private VisualStudioWorkspace _workspace;

        public static async System.Threading.Tasks.Task<VsIdeHost> CreateAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var components = (IComponentModel)await package.GetServiceAsync(typeof(SComponentModel));
            var dte = (DTE2)await package.GetServiceAsync(typeof(DTE));
            var solution = (IVsSolution)await package.GetServiceAsync(typeof(SVsSolution));
            var textManager = (IVsTextManager)await package.GetServiceAsync(typeof(SVsTextManager));
            Assumes.Present(components);
            Assumes.Present(dte);
            Assumes.Present(solution);
            Assumes.Present(textManager);
            return new VsIdeHost
            {
                _dte = dte,
                _solution = solution,
                _textManager = textManager,
                _adapters = components.GetService<IVsEditorAdaptersFactoryService>(),
                _workspace = components.GetService<VisualStudioWorkspace>(),
                _diffs = await DiffManager.CreateAsync(package),
            };
        }

        /// <summary>Solution folder or open folder; null if there is none.</summary>
        public string WorkspaceFolder
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _solution.GetSolutionInfo(out var directory, out _, out _);
                return string.IsNullOrEmpty(directory) ? null : directory.TrimEnd('\\');
            }
        }

        public IWpfTextView ActiveView()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // fMustHaveFocus = 0: the last active editor, even if the focus is in the panel.
            if (_textManager.GetActiveView(0, null, out var viewAdapter) == 0 && viewAdapter != null)
            {
                // The Output window and others are editors too: only documents count.
                var active = _adapters.GetWpfTextView(viewAdapter);
                if (active != null && active.Roles.Contains(PredefinedTextViewRoles.Document)) _lastDocumentView = active;
            }
            return _lastDocumentView == null || _lastDocumentView.IsClosed ? null : _lastDocumentView;
        }

        public void Status(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _dte.StatusBar.Text = text;
        }

        public SelectionInfo ReadSelection()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = ActiveView();
            if (view == null) return null;
            if (!view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document)) return null;

            var span = view.Selection.StreamSelectionSpan.SnapshotSpan;
            var startLine = span.Start.GetContainingLine();
            var endLine = span.End.GetContainingLine();
            return new SelectionInfo
            {
                FilePath = document.FilePath,
                Text = span.GetText(),
                StartLine = startLine.LineNumber,
                StartCharacter = span.Start.Position - startLine.Start.Position,
                EndLine = endLine.LineNumber,
                EndCharacter = span.End.Position - endLine.Start.Position,
            };
        }

        public async System.Threading.Tasks.Task<IReadOnlyList<string>> GetWorkspaceFoldersAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var folder = WorkspaceFolder;
            return folder == null ? new string[0] : new[] { folder };
        }

        public async Task OpenFileAsync(string filePath, string startText, string endText, bool makeFrontmost)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!File.Exists(filePath)) throw new FileNotFoundException("File does not exist: " + filePath);
            var previous = _dte.ActiveDocument;
            var window = _dte.ItemOperations.OpenFile(filePath);

            if (!string.IsNullOrEmpty(startText) && window.Document?.Object("TextDocument") is TextDocument text)
            {
                var start = text.StartPoint.CreateEditPoint();
                EditPoint end = null;
                TextRanges ignored = null;
                if (start.FindPattern(startText, (int)vsFindOptions.vsFindOptionsMatchCase, ref end, ref ignored))
                {
                    var last = end;
                    EditPoint endMatch = null;
                    if (!string.IsNullOrEmpty(endText) && end.FindPattern(endText, (int)vsFindOptions.vsFindOptionsMatchCase, ref endMatch, ref ignored))
                        last = endMatch;
                    var selection = (TextSelection)window.Document.Selection;
                    selection.MoveToPoint(start);
                    selection.MoveToPoint(last, true);
                }
            }
            if (!makeFrontmost) previous?.Activate();
        }

        /// <summary>Opens the file and places the caret on a line (1-based).</summary>
        /// <summary>TFVC and similar leave files read-only until they are checked out.</summary>
        public void CheckOut(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReadOnly) == 0) return;
            var source = _dte.SourceControl;
            if (source != null && source.IsItemUnderSCC(path) && !source.IsItemCheckedOut(path)) source.CheckOutItem(path);
        }

        public void OpenAtLine(string filePath, int line)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(filePath)) return;
            var window = _dte.ItemOperations.OpenFile(filePath);
            if (line > 0 && window.Document?.Selection is TextSelection selection) selection.GotoLine(line);
        }

        public System.Threading.Tasks.Task<DiffResult> ShowDiffAsync(DiffRequest request, CancellationToken cancellationToken) =>
            _diffs.ShowAsync(request, cancellationToken);

        public Task CloseDiffAsync(string tabName) => _diffs.CloseAsync(tabName);

        public Task AcceptDiffAsync(string tabName) => _diffs.AcceptAsync(tabName);

        public System.Threading.Tasks.Task<int> CloseAllDiffsAsync() => _diffs.CloseAllAsync();

        public async System.Threading.Tasks.Task<SelectionInfo> GetSelectionAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            return ReadSelection();
        }

        public async System.Threading.Tasks.Task<IReadOnlyList<EditorTab>> GetOpenEditorsAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var active = _dte.ActiveDocument?.FullName;
            var tabs = new List<EditorTab>();
            foreach (Document document in _dte.Documents)
            {
                if (!File.Exists(document.FullName)) continue;
                tabs.Add(new EditorTab
                {
                    FilePath = document.FullName,
                    IsActive = string.Equals(document.FullName, active, StringComparison.OrdinalIgnoreCase),
                    IsDirty = !document.Saved,
                    LanguageId = document.Language,
                });
            }
            return tabs;
        }

        public async System.Threading.Tasks.Task<IReadOnlyList<FileDiagnostics>> GetDiagnosticsAsync(string filePath)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var files = new Dictionary<string, FileDiagnostics>(StringComparer.OrdinalIgnoreCase);
            var items = _dte.ToolWindows.ErrorList.ErrorItems;
            for (var i = 1; i <= Math.Min(items.Count, 500); i++)
            {
                var item = items.Item(i);
                var file = item.FileName ?? "";
                if (filePath != null && !string.Equals(file, filePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!files.TryGetValue(file, out var entry)) files[file] = entry = new FileDiagnostics { FilePath = file };
                entry.Diagnostics.Add(new Diagnostic
                {
                    Message = item.Description,
                    Severity = item.ErrorLevel == vsBuildErrorLevel.vsBuildErrorLevelHigh ? "Error"
                        : item.ErrorLevel == vsBuildErrorLevel.vsBuildErrorLevelMedium ? "Warning" : "Information",
                    Line = Math.Max(0, item.Line - 1),
                    Character = Math.Max(0, item.Column - 1),
                    Source = item.Project,
                });
            }
            await AddRoslynDiagnosticsAsync(files, filePath);
            return files.Values.Where(f => f.Diagnostics.Count > 0).ToList();
        }

        // The Error List can be empty after building; for C# and VB Roslyn is also asked.
        private async Task AddRoslynDiagnosticsAsync(Dictionary<string, FileDiagnostics> files, string filePath)
        {
            await TaskScheduler.Default;
            var found = 0;
            foreach (var project in _workspace.CurrentSolution.Projects)
            {
                if (filePath != null && !project.Documents.Any(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase))) continue;
                var compilation = await project.GetCompilationAsync();
                if (compilation == null) continue;
                foreach (var problem in compilation.GetDiagnostics()
                    .Where(d => d.Location.IsInSource && d.Severity >= DiagnosticSeverity.Warning)
                    .OrderByDescending(d => d.Severity))
                {
                    var span = problem.Location.GetLineSpan();
                    if (filePath != null && !string.Equals(span.Path, filePath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!files.TryGetValue(span.Path, out var entry)) files[span.Path] = entry = new FileDiagnostics { FilePath = span.Path };
                    var message = problem.Id + ": " + problem.GetMessage();
                    var line = span.StartLinePosition.Line;
                    if (entry.Diagnostics.Any(d => d.Line == line && message.EndsWith(d.Message, StringComparison.Ordinal))) continue;
                    entry.Diagnostics.Add(new Diagnostic
                    {
                        Message = message,
                        Severity = problem.Severity == DiagnosticSeverity.Error ? "Error" : "Warning",
                        Line = line,
                        Character = span.StartLinePosition.Character,
                        Source = project.Name,
                    });
                    if (++found >= 200) return;
                }
            }
        }

        private Document FindDocument(string filePath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (Document document in _dte.Documents)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (string.Equals(document.FullName, filePath, StringComparison.OrdinalIgnoreCase)) return document;
            }
            return null;
        }

        public async System.Threading.Tasks.Task<bool?> IsDirtyAsync(string filePath)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var document = FindDocument(filePath);
            return document == null ? (bool?)null : !document.Saved;
        }

        public async System.Threading.Tasks.Task<bool?> SaveAsync(string filePath)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var document = FindDocument(filePath);
            if (document == null) return null;
            return document.Save() == vsSaveStatus.vsSaveSucceeded;
        }

        /// <summary>The agent reads from disk: before a turn the pending changes are saved.</summary>
        public void SaveAll()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (Document document in _dte.Documents)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!document.Saved && File.Exists(document.FullName)) document.Save();
            }
        }
    }
}
