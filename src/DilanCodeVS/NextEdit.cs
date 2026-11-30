using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Threading;
using DilanCodeVS.Core.Cli;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>
    /// "Next edit" on request: from what was just changed in the file, it proposes what is missing
    /// and leaves it pending Keep or Undo.
    /// </summary>
    internal static class NextEdit
    {
        private static readonly object Baseline = new object();
        private static bool _running;

        /// <summary>Remembers how the document was when opened, to know what the user changed.</summary>
        public static void Track(ITextBuffer buffer)
        {
            if (!buffer.Properties.ContainsProperty(Baseline)) buffer.Properties[Baseline] = buffer.CurrentSnapshot.GetText();
        }

        public static async Task SuggestAsync(DilanCodePackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = package.Host.ActiveView();
            if (_running || view == null
                || !view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document)) return;
            var executable = QuickFix.Executable(package, out var folder);
            if (executable == null) return;

            var buffer = view.TextDataModel.DocumentBuffer;
            Track(buffer);
            var current = buffer.CurrentSnapshot.GetText();
            var prompt = EditBlocks.BuildNextEditPrompt(Path.GetFileName(document.FilePath), (string)buffer.Properties[Baseline], current);
            if (prompt == null)
            {
                package.Host.Status("Dilan: make an edit first; the suggestion is based on what you just changed.");
                return;
            }

            package.Host.Status("Dilan is looking for the next edit…");
            _running = true;
            try
            {
                string answer;
                using (var completer = new Completer(executable, folder, package.Options.CompletionModel, EditBlocks.SystemPrompt))
                using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                    answer = await completer.CompleteAsync(prompt, timeout.Token, keepWarm: false, raw: true);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (buffer.CurrentSnapshot.GetText() != current)
                {
                    package.Host.Status("Dilan: the file changed while it was thinking; try again.");
                    return;
                }
                if (answer.Trim() == "NONE")
                {
                    package.Host.Status("Dilan: no other edit seems necessary.");
                    return;
                }
                var after = EditBlocks.Apply(current, answer);
                ChangeReview.Instance.Remember(document.FilePath, current);
                ChangeReview.Replace(buffer, after);
                ChangeReview.Instance.Refresh();
                buffer.Properties[Baseline] = after;
                package.Host.Status("Dilan suggested an edit: review it with Keep or Undo.");
            }
            finally { _running = false; }
        }
    }

    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class NextEditListener : IWpfTextViewCreationListener
    {
        public void TextViewCreated(IWpfTextView textView) => NextEdit.Track(textView.TextDataModel.DocumentBuffer);
    }
}
