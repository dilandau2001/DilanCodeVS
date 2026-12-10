using System;
using System.Linq;
using System.Text;
using EnvDTE;
using EnvDTE90a;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>
    /// When the debugger stops on an exception it shows "Ask Dilan" and "Fix with Dilan" above the editor.
    /// The exception window of Visual Studio does not accept third-party buttons.
    /// </summary>
    internal sealed class ExceptionHelp : IVsInfoBarUIEvents
    {
        private readonly DilanCodePackage _package;
        private readonly DTE _dte;
        // The reference must be kept or COM stops notifying.
        private readonly DebuggerEvents _events;
        private IVsInfoBarUIElement _bar;
        private string _details;

        public ExceptionHelp(DilanCodePackage package, DTE dte)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package = package;
            _dte = dte;
            _events = dte.Events.DebuggerEvents;
            _events.OnEnterBreakMode += OnBreak;
            _events.OnEnterRunMode += OnRun;
            _events.OnEnterDesignMode += OnDesign;
        }

        private void OnRun(dbgEventReason reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Close();
        }

        private void OnDesign(dbgEventReason reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Close();
        }

        private void OnBreak(dbgEventReason reason, ref dbgExecutionAction action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (reason != dbgEventReason.dbgEventReasonExceptionThrown && reason != dbgEventReason.dbgEventReasonExceptionNotHandled) return;
            if (!_package.Options.OfferHelpOnException) return;
            // Outside the event: the debugger is still placing the caret.
            _package.Run(async () =>
            {
                await Task.Delay(500);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Show();
            });
        }

        private void Show()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode) return;
            Close();

            var exception = _dte.Debugger.GetExpression("$exception", false, 3000);
            var type = exception.IsValidValue ? exception.Type : "exception";
            var message = exception.IsValidValue ? _dte.Debugger.GetExpression("$exception.Message", false, 3000).Value : "";
            var frame = _dte.Debugger.CurrentStackFrame as StackFrame2;
            var file = frame?.FileName;

            var details = new StringBuilder();
            details.AppendLine($"Exception: {type}");
            if (!string.IsNullOrEmpty(message)) details.AppendLine("Message: " + message);
            if (!string.IsNullOrEmpty(file)) details.AppendLine($"Location: {file}:{frame.LineNumber}");
            details.AppendLine("Stack:");
            if (_dte.Debugger.CurrentThread != null)
                foreach (EnvDTE.StackFrame item in _dte.Debugger.CurrentThread.StackFrames.Cast<EnvDTE.StackFrame>().Take(10))
                    details.AppendLine("  " + item.FunctionName);
            _details = details.ToString();

            var model = new InfoBarModel(
                new[] { new InfoBarTextSpan($"{type}: {(message ?? "").Trim('"')}") },
                new[] { new InfoBarButton("Ask Dilan", false), new InfoBarButton("Fix with Dilan", true) },
                KnownMonikers.StatusError);
            var factory = (IVsInfoBarUIFactory)Package.GetGlobalService(typeof(SVsInfoBarUIFactory));
            var bar = factory.CreateInfoBar(model);
            var host = Host(file);
            if (host == null) return;
            bar.Advise(this, out _);
            host.AddInfoBar(bar);
            _bar = bar;
        }

        /// <summary>The bar of the document where it happened; without source code, the one of the main window.</summary>
        private static IVsInfoBarHost Host(string file)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!string.IsNullOrEmpty(file)
                && VsShellUtilities.IsDocumentOpen(ServiceProvider.GlobalProvider, file, Guid.Empty, out _, out _, out var window)
                && window.GetProperty((int)__VSFPROPID7.VSFPROPID_InfoBarHost, out var own) == 0 && own is IVsInfoBarHost documentHost)
                return documentHost;
            var shell = (IVsShell)Package.GetGlobalService(typeof(SVsShell));
            return shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var main) == 0 ? main as IVsInfoBarHost : null;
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
            // Taken now, while it is still stopped there: the stack, the locals and the code around.
            var evidence = Evidence() ?? "<exception>\n" + _details + "</exception>";
            Close();
            // Ask only investigates (no edits) and ends with Fix it, in the same conversation; Fix changes the code.
            _package.Run(() => fix
                ? _package.AskWithAsync(Core.Prompts.IdeRequests.FixException, evidence, false, null)
                : _package.AskWithAsync(Core.Prompts.IdeRequests.ExplainException, evidence, true, Core.Prompts.IdeRequests.FixAfterExplanation));
        }

        /// <summary>What the debugger shows where it stopped: the exception, the stack with files and lines, the locals, the code.</summary>
        private string Evidence()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var debugger = _dte.Debugger;
                if (debugger.CurrentMode != dbgDebugMode.dbgBreakMode) return null;
                var exception = debugger.GetExpression("$exception", false, 3000);
                var type = exception.IsValidValue ? exception.Type : null;
                var message = exception.IsValidValue ? debugger.GetExpression("$exception.Message", false, 3000).Value : null;
                var stack = new System.Collections.Generic.List<Core.Prompts.StoppedFrame>();
                if (debugger.CurrentThread != null)
                    foreach (EnvDTE.StackFrame frame in debugger.CurrentThread.StackFrames.Cast<EnvDTE.StackFrame>().Take(15))
                    {
                        var located = frame as StackFrame2;
                        stack.Add(new Core.Prompts.StoppedFrame { Function = frame.FunctionName, File = located?.FileName, Line = (int)(located?.LineNumber ?? 0) });
                    }
                var locals = new System.Collections.Generic.List<(string, string, string)>();
                var current = debugger.CurrentStackFrame;
                if (current != null)
                    foreach (Expression local in current.Locals.Cast<Expression>().Take(30))
                        locals.Add((local.Name, local.Type, local.Value));
                var here = debugger.CurrentStackFrame as StackFrame2;
                string code = null;
                if (!string.IsNullOrEmpty(here?.FileName) && System.IO.File.Exists(here.FileName))
                    code = Core.Prompts.IdeRequests.CodeAround(System.IO.File.ReadAllLines(here.FileName), (int)here.LineNumber);
                return Core.Prompts.IdeRequests.ExceptionEvidence(type, message, stack, locals, code);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                return null;
            }
        }
    }
}
