using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClaudeCodeVS.Core.Cli;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Pide una instrucción, cambia la selección y deja el cambio pendiente de revisar.</summary>
    internal static class InlineChat
    {
        public static async Task RunAsync(ClaudeCodePackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = package.Host.ActiveView();
            if (view == null || !view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document))
                return;

            var folder = package.Host.WorkspaceFolder;
            if (folder == null || !package.Options.TrustedFolders.Split('|').Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                package.Host.Status("Claude: open the panel and trust the folder before using inline chat.");
                return;
            }
            var executable = ClaudeLocator.Find(package.Options.ClaudePath)
                ?? throw new InvalidOperationException("claude.exe was not found.");

            var instruction = Ask(view);
            if (string.IsNullOrWhiteSpace(instruction)) return;

            // La región se amplía a líneas completas; sin selección es la línea del cursor.
            var snapshot = view.TextSnapshot;
            var selection = view.Selection.StreamSelectionSpan.SnapshotSpan.TranslateTo(snapshot, SpanTrackingMode.EdgeInclusive);
            var first = selection.Start.GetContainingLine();
            var end = selection.End;
            var last = end.GetContainingLine();
            if (!selection.IsEmpty && end == last.Start && last.LineNumber > first.LineNumber) last = snapshot.GetLineFromLineNumber(last.LineNumber - 1);
            var span = new SnapshotSpan(first.Start, last.EndIncludingLineBreak);
            var region = span.GetText();
            var tracked = snapshot.CreateTrackingSpan(span, SpanTrackingMode.EdgeExclusive);
            var newLine = first.GetLineBreakText().Length > 0 ? first.GetLineBreakText() : Environment.NewLine;
            var name = Path.GetFileName(document.FilePath);

            var prompt = InlineEdit.BuildPrompt(name, snapshot.GetText(0, span.Start.Position), region,
                snapshot.GetText(span.End.Position, snapshot.Length - span.End.Position), instruction);

            package.Host.Status("Claude is preparing the change…");
            string answer;
            using (var completer = new Completer(executable, folder, package.Options.Model, InlineEdit.SystemPrompt))
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
                answer = await completer.CompleteAsync(prompt, timeout.Token, keepWarm: false, raw: true);

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (view.IsClosed) return;
            var replacement = InlineEdit.Replacement(answer, region, newLine);
            var current = view.TextSnapshot.GetText();
            var target = tracked.GetSpan(view.TextSnapshot);
            if (target.GetText() != region)
            {
                package.Host.Status("Claude: the text changed while it was thinking; try again.");
                return;
            }
            var proposed = current.Substring(0, target.Start.Position) + replacement + current.Substring(target.End.Position);

            // Se aplica directamente y queda pendiente de revisar en el propio editor.
            ChangeReview.Instance.Remember(document.FilePath, current);
            ChangeReview.Replace(view.TextBuffer, proposed);
            ChangeReview.Instance.Refresh();
            package.Host.Status("Claude made the change: review it with Keep or Undo.");
        }

        private static string Ask(IWpfTextView view)
        {
            var box = new TextBox { MinWidth = 420, Padding = new Thickness(4), AcceptsReturn = false };
            var panel = new StackPanel { Margin = new Thickness(10) };
            panel.Children.Add(new TextBlock { Text = "What should change in the selection? (Enter sends, Esc cancels)", Margin = new Thickness(0, 0, 0, 6) });
            panel.Children.Add(box);
            var window = new DialogWindow
            {
                Title = "Claude",
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                HasMaximizeButton = false,
                HasMinimizeButton = false,
            };
            window.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            window.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            box.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) window.DialogResult = true;
                if (e.Key == Key.Escape) window.DialogResult = false;
            };
            window.Loaded += (s, e) => box.Focus();
            var accepted = window.ShowModal() == true;
            view.VisualElement.Focus();
            return accepted ? box.Text : null;
        }
    }
}
