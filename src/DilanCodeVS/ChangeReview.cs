using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Cli;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>The agent's changes waiting to be kept or undone.</summary>
    internal sealed class ChangeReview
    {
        private readonly ReviewSet _set = new ReviewSet();

        public static ChangeReview Instance { get; } = new ChangeReview();

        /// <summary>Why the agent made each pending change, shown next to it.</summary>
        public EditReasons Reasons { get; } = new EditReasons();

        /// <summary>Raised on the UI thread when what is pending changes.</summary>
        public event Action Changed;

        /// <summary>Saves the state of a file before it is modified.</summary>
        public async Task CaptureAsync(string path)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            path = Path.GetFullPath(path);
            var buffer = Buffer(path);
            var contents = buffer != null ? buffer.CurrentSnapshot.GetText() : File.Exists(path) ? File.ReadAllText(path) : null;
            _set.Remember(path, contents);
        }

        /// <summary>For changes the extension applies itself, which already knows the previous text.</summary>
        public void Remember(string path, string contents)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _set.Remember(Path.GetFullPath(path), contents);
        }

        public bool IsPending(string path) => _set.Contains(path);

        private void RaiseChanged()
        {
            Reasons.Retain(_set.Contains);
            Changed?.Invoke();
        }

        public IReadOnlyList<PendingHunk> Hunks(string path, string current) => _set.Hunks(path, current);

        public void Refresh()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Without forgetting reasons: one may arrive just before its file is captured.
            Changed?.Invoke();
        }

        /// <summary>When a turn ends, files that did not change in the end are forgotten.</summary>
        public void TrimUnchanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var path in _set.Files) _set.Trim(path, Current(path));
            RaiseChanged();
        }

        public IReadOnlyList<(string path, int added, int removed)> Pending()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return _set.Files.Select(path =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var (added, removed) = LineDiff.Count(_set.Baseline(path), Current(path));
                return (path, added, removed);
            }).Where(f => f.added + f.removed > 0).ToList();
        }

        /// <summary>First line (0-based) of each pending block of every file.</summary>
        public IEnumerable<(string path, int line)> Positions()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<(string, int)>();
            foreach (var path in _set.Files)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                result.AddRange(_set.Hunks(path, Current(path)).Select(h => (path, h.NewStart)));
            }
            return result;
        }

        public void Clear()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var path in _set.Files) _set.Forget(path);
            RaiseChanged();
        }

        public void Keep(string path, int index)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _set.Keep(path, Current(path), index);
            RaiseChanged();
        }

        public void Undo(string path, int index)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var current = Current(path);
            Write(path, _set.Undo(path, current, index));
            _set.Trim(path, Current(path));
            RaiseChanged();
        }

        /// <summary>path null: every pending file.</summary>
        public void KeepAll(string path = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var file in path == null ? _set.Files : new[] { path }) _set.Forget(file);
            RaiseChanged();
        }

        public void UndoAll(string path = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var file in path == null ? _set.Files : new[] { path })
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!_set.Contains(file)) continue;
                if (_set.WasCreated(file)) Remove(file);
                else Write(file, _set.Baseline(file));
                _set.Forget(file);
            }
            RaiseChanged();
        }

        // A file the agent created is moved to a temporary folder instead of being deleted.
        private static void Remove(string path)
        {
            if (!File.Exists(path)) return;
            var folder = Path.Combine(Path.GetTempPath(), "claude-vs-undone", Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(folder);
            File.Move(path, Path.Combine(folder, Path.GetFileName(path)));
        }

        private static ITextBuffer Buffer(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var docData = new RunningDocumentTable(ServiceProvider.GlobalProvider).FindDocument(path);
            if (!(docData is IVsTextBuffer adapter)) return null;
            var components = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
            return components.GetService<IVsEditorAdaptersFactoryService>().GetDocumentBuffer(adapter);
        }

        private static string Current(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var buffer = Buffer(path);
            return buffer != null ? buffer.CurrentSnapshot.GetText() : File.Exists(path) ? File.ReadAllText(path) : "";
        }

        private static void Write(string path, string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var buffer = Buffer(path);
            if (buffer == null)
            {
                var bom = false;
                if (File.Exists(path))
                {
                    var head = File.ReadAllBytes(path);
                    bom = head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
                }
                File.WriteAllText(path, text, new System.Text.UTF8Encoding(bom));
                return;
            }
            Replace(buffer, text);
            new RunningDocumentTable(ServiceProvider.GlobalProvider).SaveFileIfDirty(path);
        }

        /// <summary>Replaces only what differs so the caret and the scroll do not move.</summary>
        public static void Replace(ITextBuffer buffer, string text)
        {
            var old = buffer.CurrentSnapshot.GetText();
            var start = 0;
            while (start < old.Length && start < text.Length && old[start] == text[start]) start++;
            var end = 0;
            while (end < old.Length - start && end < text.Length - start && old[old.Length - 1 - end] == text[text.Length - 1 - end]) end++;
            // Do not split a \r\n.
            if (start > 0 && old[start - 1] == '\r') start--;
            if (end > 0 && old[old.Length - end] == '\n') end--;
            buffer.Replace(new Span(start, old.Length - start - end), text.Substring(start, text.Length - start - end));
        }
    }
}
