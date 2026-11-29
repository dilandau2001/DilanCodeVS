using System;
using System.Linq;
using System.Text;
using EnvDTE;
using EnvDTE90a;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>
    /// Al detenerse en una excepción muestra sobre el editor "Preguntar a Claude" y "Corregir con Claude".
    /// La ventana de excepción de Visual Studio no admite botones de terceros.
    /// </summary>
    internal sealed class ExceptionHelp : IVsInfoBarUIEvents
    {
        private readonly ClaudeCodePackage _package;
        private readonly DTE _dte;
        // Hay que conservar la referencia o COM deja de notificar.
        private readonly DebuggerEvents _events;
        private IVsInfoBarUIElement _bar;
        private string _details;

        public ExceptionHelp(ClaudeCodePackage package, DTE dte)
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
            // Fuera del evento: el depurador aún está colocando el cursor.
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
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    details.AppendLine("  " + item.FunctionName);
                }
            _details = details.ToString();

            var model = new InfoBarModel(
                new[] { new InfoBarTextSpan($"{type}: {(message ?? "").Trim('"')}") },
                new[] { new InfoBarButton("Ask Claude", false), new InfoBarButton("Fix with Claude", true) },
                KnownMonikers.StatusError);
            var factory = (IVsInfoBarUIFactory)Package.GetGlobalService(typeof(SVsInfoBarUIFactory));
            var bar = factory.CreateInfoBar(model);
            var host = Host(file);
            if (host == null) return;
            bar.Advise(this, out _);
            host.AddInfoBar(bar);
            _bar = bar;
        }

        /// <summary>La barra del documento donde ocurrió; si no hay código fuente, la de la ventana principal.</summary>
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
            var prompt = "The debugger is stopped on an exception.\n" + _details +
                         "Use debugState to inspect the variables and find the root cause. " +
                         (fix ? "Stop debugging, fix the code and build." : "Explain it and propose a fix without changing anything yet.");
            _package.Run(() => _package.AskAsync(prompt));
        }
    }
}
