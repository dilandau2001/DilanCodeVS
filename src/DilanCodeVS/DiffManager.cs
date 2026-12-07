using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Ide;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Imaging;
using Microsoft;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>Native diff windows with an Accept / Reject bar.</summary>
    internal sealed class DiffManager : IVsWindowFrameEvents
    {
        private readonly Dictionary<string, PendingDiff> _open = new Dictionary<string, PendingDiff>();
        private IVsDifferenceService _differences;
        private IVsInfoBarUIFactory _infoBars;
        private IVsEditorAdaptersFactoryService _adapters;

        public static async Task<DiffManager> CreateAsync(AsyncPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var components = (IComponentModel)await package.GetServiceAsync(typeof(SComponentModel));
            Assumes.Present(components);
            var manager = new DiffManager
            {
                _adapters = components.GetService<IVsEditorAdaptersFactoryService>(),
                _differences = (IVsDifferenceService)await package.GetServiceAsync(typeof(SVsDifferenceService)),
                _infoBars = (IVsInfoBarUIFactory)await package.GetServiceAsync(typeof(SVsInfoBarUIFactory)),
            };
            var shell = (IVsUIShell7)await package.GetServiceAsync(typeof(SVsUIShell));
            Assumes.Present(manager._differences);
            Assumes.Present(manager._infoBars);
            Assumes.Present(shell);
            shell.AdviseWindowFrameEvents(manager);
            return manager;
        }

        public async Task<DiffResult> ShowAsync(DiffRequest request, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Complete(request.TabName, false);

            var temp = Path.Combine(Path.GetTempPath(), "claude-vs-diff", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            var name = Path.GetFileName(request.NewFilePath);
            var proposed = Path.Combine(temp, name);
            File.WriteAllText(proposed, MatchLineEndings(request.NewContents, request.OldFilePath), EncodingOf(request.OldFilePath));
            var original = request.OldFilePath;
            if (!File.Exists(original))
            {
                original = Path.Combine(temp, "new-" + name);
                File.WriteAllText(original, "");
            }

            var options = (uint)__VSDIFFSERVICEOPTIONS.VSDIFFOPT_RightFileIsTemporary;
            var frame = _differences.OpenComparisonWindow2(original, proposed, "Dilan: " + name, request.NewFilePath,
                "Current", "Dilan's proposal", null, null, options);

            var pending = new PendingDiff { Frame = frame, Proposed = proposed, Directory = temp };
            _open[request.TabName] = pending;
            AddInfoBar(request.TabName, pending);
            frame.Show();

            using (cancellationToken.Register(() => _ = CloseAsync(request.TabName)))
#pragma warning disable VSTHRD003 // Completed by the info bar or by closing the diff: nothing runs on it.
                return await pending.Completion.Task;
#pragma warning restore VSTHRD003
        }

        public async Task CloseAsync(string tabName)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Complete(tabName, false);
        }

        /// <summary>Accepts from outside the window, keeping what the user edited in it.</summary>
        public async Task AcceptAsync(string tabName)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Complete(tabName, true);
        }

        public async Task<int> CloseAllAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var names = _open.Keys.ToList();
            foreach (var name in names) Complete(name, false);
            return names.Count;
        }

        private void Complete(string tabName, bool accepted)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!_open.TryGetValue(tabName, out var pending)) return;
            _open.Remove(tabName);

            var contents = accepted ? ReadProposed(pending) : null;
            // Do not ask whether to save the temporary copy.
            pending.Frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
            try { System.IO.Directory.Delete(pending.Directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            pending.Completion.TrySetResult(new DiffResult { Accepted = accepted, FinalContents = contents });
        }

        /// <summary>The text of the right editor, including the user's unsaved changes.</summary>
        private string ReadProposed(PendingDiff pending)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // The temporary copy is in the Running Document Table while the window stays open.
            var docData = new RunningDocumentTable(ServiceProvider.GlobalProvider).FindDocument(pending.Proposed);
            if (docData is IVsTextBuffer adapter && _adapters.GetDocumentBuffer(adapter) is ITextBuffer buffer)
                return buffer.CurrentSnapshot.GetText();
            return File.ReadAllText(pending.Proposed);
        }

        // With mixed line endings Visual Studio opens a modal dialog that blocks the agent.
        private static string MatchLineEndings(string contents, string originalPath)
        {
            var unix = contents.Replace("\r\n", "\n");
            var windows = !File.Exists(originalPath) || File.ReadAllText(originalPath).Contains("\r\n");
            return windows ? unix.Replace("\n", "\r\n") : unix;
        }

        private static Encoding EncodingOf(string path)
        {
            var bom = new byte[3];
            if (File.Exists(path))
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    stream.Read(bom, 0, 3);
            return new UTF8Encoding(bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF);
        }

        private void AddInfoBar(string tabName, PendingDiff pending)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (pending.Frame.GetProperty((int)__VSFPROPID7.VSFPROPID_InfoBarHost, out var host) != 0 || !(host is IVsInfoBarHost infoBarHost))
                return;
            var model = new InfoBarModel(
                new[] { new InfoBarTextSpan("Dilan proposes these changes. You can edit the proposal before accepting.") },
                new[] { new InfoBarButton("Accept", true), new InfoBarButton("Reject", false) },
                KnownMonikers.StatusInformation,
                isCloseButtonVisible: false);
            var element = _infoBars.CreateInfoBar(model);
            element.Advise(new InfoBarHandler(accepted => Complete(tabName, accepted)), out _);
            infoBarHost.AddInfoBar(element);
        }

        // Closing the diff window is the same as rejecting.
        public void OnFrameDestroyed(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var entry = _open.FirstOrDefault(p => ReferenceEquals(p.Value.Frame, frame));
            if (entry.Key == null) return;
            _open.Remove(entry.Key);
            entry.Value.Completion.TrySetResult(new DiffResult { Accepted = false });
        }

        public void OnFrameCreated(IVsWindowFrame frame) { }
        public void OnFrameIsVisibleChanged(IVsWindowFrame frame, bool newIsVisible) { }
        public void OnFrameIsOnScreenChanged(IVsWindowFrame frame, bool newIsOnScreen) { }
        public void OnActiveFrameChanged(IVsWindowFrame oldFrame, IVsWindowFrame newFrame) { }

        private sealed class PendingDiff
        {
            public IVsWindowFrame Frame;
            public string Proposed;
            public string Directory;
            public readonly TaskCompletionSource<DiffResult> Completion =
                new TaskCompletionSource<DiffResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class InfoBarHandler : IVsInfoBarUIEvents
        {
            private readonly Action<bool> _decide;
            public InfoBarHandler(Action<bool> decide) => _decide = decide;
            public void OnClosed(IVsInfoBarUIElement element) { }
            public void OnActionItemClicked(IVsInfoBarUIElement element, IVsInfoBarActionItem item)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _decide((bool)item.ActionContext);
            }
        }
    }
}
