using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Prompts;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>
    /// When a build the user started fails, a bar above the editor offers "Fix with Dilan" and "Ask Dilan" with all its errors
    /// and the line of code each one points at. Nothing goes to the model until a click. The agent's own builds (any conversation
    /// working) are left alone: it reads their errors itself.
    /// </summary>
    internal sealed class BuildHelp : IVsInfoBarUIEvents
    {
        private readonly DilanCodePackage _package;
        private readonly DTE _dte;
        // The reference must be kept or COM stops notifying.
        private readonly BuildEvents _events;
        private IVsInfoBarUIElement _bar;
        private string _evidence;

        public BuildHelp(DilanCodePackage package, DTE dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package = package;
            _dte = dte;
            _events = dte.Events.BuildEvents;
            _events.OnBuildBegin += (scope, action) => Close();
            _events.OnBuildDone += OnBuildDone;
        }

        private void OnBuildDone(vsBuildScope scope, vsBuildAction action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (action != vsBuildAction.vsBuildActionBuild && action != vsBuildAction.vsBuildActionRebuildAll) return;
            if (!_package.Options.OfferHelpOnBuildFailure || Conversation.AnyBusy) return;
            if (_dte.Solution?.SolutionBuild?.LastBuildInfo == 0) return;
            // The Error List fills a moment after the event.
            _package.Run(async () =>
            {
                await Task.Delay(1500);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (Conversation.AnyBusy || _dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateInProgress) return;
                Show();
            });
        }

        private void Show()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Close();
            var (errors, total) = Errors();
            if (total == 0) return;
            _evidence = IdeRequests.BuildEvidence(errors, total);

            var model = new InfoBarModel(
                new[] { new InfoBarTextSpan(IdeRequests.BuildFailedSummary(errors, total)) },
                new[] { new InfoBarButton("Fix with Dilan", true), new InfoBarButton("Ask Dilan", false) },
                KnownMonikers.StatusError);
            var factory = (IVsInfoBarUIFactory)Package.GetGlobalService(typeof(SVsInfoBarUIFactory));
            var shell = (IVsShell)Package.GetGlobalService(typeof(SVsShell));
            if (factory == null || shell == null || shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var main) != 0
                || !(main is IVsInfoBarHost host)) return;
            var bar = factory.CreateInfoBar(model);
            bar.Advise(this, out _);
            host.AddInfoBar(bar);
            _bar = bar;
        }

        /// <summary>The errors of the Error List, each with the line of code it points at.</summary>
        private (List<BuildError> Errors, int Total) Errors()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var found = new List<BuildError>();
            var total = 0;
            var files = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var items = ((DTE2)_dte).ToolWindows.ErrorList.ErrorItems;
                for (var i = 1; i <= Math.Min(items.Count, 500); i++)
                {
                    var item = items.Item(i);
                    if (item.ErrorLevel != vsBuildErrorLevel.vsBuildErrorLevelHigh) continue;
                    total++;
                    if (found.Count >= IdeRequests.MaxErrors) continue;
                    var error = new BuildError { File = item.FileName, Line = item.Line, Message = item.Description, Project = item.Project };
                    if (!string.IsNullOrEmpty(error.File) && error.Line > 0)
                    {
                        if (!files.TryGetValue(error.File, out var lines))
                        {
                            try { lines = File.Exists(error.File) ? File.ReadAllLines(error.File) : null; }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { lines = null; }
                            files[error.File] = lines;
                        }
                        if (lines != null && error.Line <= lines.Length) error.SourceLine = lines[error.Line - 1];
                    }
                    found.Add(error);
                }
            }
            catch (System.Runtime.InteropServices.COMException) { }
            return (found, total);
        }

        private void Close()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var bar = _bar;
            _bar = null;
            bar?.Close();
        }

        public void OnClosed(IVsInfoBarUIElement element)
        {
            if (ReferenceEquals(element, _bar)) _bar = null;
        }

        public void OnActionItemClicked(IVsInfoBarUIElement element, IVsInfoBarActionItem item)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var fix = (bool)item.ActionContext;
            var evidence = _evidence;
            Close();
            if (evidence == null) return;
            _package.Run(() => fix
                ? _package.AskWithAsync(IdeRequests.FixBuild, evidence, false, null)
                : _package.AskWithAsync(IdeRequests.ExplainBuild, evidence, true, IdeRequests.FixBuildAfterExplanation));
        }
    }
}
