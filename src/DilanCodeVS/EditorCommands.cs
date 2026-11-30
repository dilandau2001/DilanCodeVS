using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Cli;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>"Dilan" submenus of the editor and Solution Explorer.</summary>
    public sealed partial class DilanCodePackage
    {
        /// <summary>Extensions > Dilan > Settings.</summary>
        private async Task ShowSettingsAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            SettingsWindow.Show(this);
        }

        private void AddExtraCommands(OleMenuCommandService commands)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            AddCommand(commands, 0x0122, () => GoToChangeAsync(true));
            AddCommand(commands, 0x0123, () => GoToChangeAsync(false));
            AddCommand(commands, 0x0124, NewChatWindowAsync);
            AddCommand(commands, 0x0125, ShowSettingsAsync);
            AddCommand(commands, 0x0126, async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                AboutWindow.Show(this);
            });
            AddCommand(commands, 0x010B, () => InlineChat.RunAsync(this));
            AddCommand(commands, 0x010C, () => AskAsync("Add documentation comments to the selected code, following the style of the file."));
            AddCommand(commands, 0x010D, () => AskAsync("Simplify the selected code without changing its behaviour, and build to check."));
            AddCommand(commands, 0x010E, () => AskAsync("Review the selected code for bugs and risks. Do not change anything."));
            AddCommand(commands, 0x010F, () => AskAsync("Suggest better names for the identifiers in the selected code. Do not change anything yet."));
            AddCommand(commands, 0x0110, () => AskAsync("I pasted the selected code. Adapt it to the conventions, types and names of this project, and build."));
            AddCommand(commands, 0x0111, async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                var selection = Host.ReadSelection();
                if (selection == null) return;
                await AskAsync($"Set a conditional breakpoint (setBreakpoint with condition) at line {selection.StartLine + 1} of {selection.FilePath}. " +
                               "Ask me for the condition if the code does not make it obvious.");
            });
            AddCommand(commands, 0x0112, () => AboutSelectedItemsAsync(null));
            AddCommand(commands, 0x0113, () => AboutSelectedItemsAsync("Explain what these files do: "));
            AddCommand(commands, 0x0114, () => AboutSelectedItemsAsync("Review these files for bugs and risks without changing anything: "));
            AddCommand(commands, 0x0115, () => AboutSelectedItemsAsync("Write unit tests for these files and run them with runTests: "));
            AddCommand(commands, 0x0116, () => AskAsync("Read the Debug and Build panes of the Output window with readOutput and explain the relevant errors or warnings."));
            AddCommand(commands, 0x011B, () => NextEdit.SuggestAsync(this));
            AddCommand(commands, 0x011C, () => AskAsync("Run the tests with runTests and explain why the failing ones fail. Do not change anything."));
            AddCommand(commands, 0x011D, () => AskAsync("Run the tests with runTests and fix the failing ones until they all pass."));
            AddCommand(commands, 0x011E, () => AskAsync("Review the uncommitted changes (git diff). Report each problem with reportFindings and summarize at the end. Do not change anything."));
            AddCommand(commands, 0x011F, () => AskAsync("Find the merge conflicts (git status), resolve them keeping the intent of both sides, and build. Do not commit."));
            AddCommand(commands, 0x0120, () => AskAsync("Analyze git status and git diff, write a commit message and copy it to the clipboard with setClipboard. Do not commit."));
            AddCommand(commands, 0x0118, () => QuickFix.FixSelectedErrorAsync(this));
            AddCommand(commands, 0x0119, () => AskAsync("Review the uncommitted changes (git diff). Report each problem with reportFindings (file, line, severity and explanation) and summarize at the end. Do not change anything."));
            AddCommand(commands, 0x011A, () => AskAsync("Analyze git status and git diff, write a commit message and copy it to the clipboard with setClipboard. Do not commit."));
            AddCommand(commands, 0x0117, () => AskAsync("Run the tests with runTests and fix the failing ones until they all pass."));
        }

        /// <summary>Jumps between the agent's changes pending review.</summary>
        private async Task GoToChangeAsync(bool forward)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = Host.ActiveView();
            string path = null;
            var line = -1;
            if (view != null && view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(
                    typeof(Microsoft.VisualStudio.Text.ITextDocument), out Microsoft.VisualStudio.Text.ITextDocument document))
            {
                path = Path.GetFullPath(document.FilePath);
                line = view.Caret.Position.BufferPosition.GetContainingLine().LineNumber;
            }
            var next = ReviewSet.Step(ChangeReview.Instance.Positions(), path, line, forward);
            if (next == null) Host.Status("Dilan: no changes to review.");
            else Host.OpenAtLine(next.Value.path, next.Value.line + 1);
        }

        /// <summary>Another chat window, with independent conversations.</summary>
        private async Task NewChatWindowAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var id = 1;
            while (id < 20 && FindToolWindow(typeof(DilanToolWindow), id, false) != null) id++;
            var window = (DilanToolWindow)FindToolWindow(typeof(DilanToolWindow), id, true);
            window.Caption = DilanCodeVS.Core.Product.Name + " " + (id + 1);
            Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(((Microsoft.VisualStudio.Shell.Interop.IVsWindowFrame)window.Frame).Show());
        }

        /// <summary>With a null prompt it only mentions the items in the text box.</summary>
        private async Task AboutSelectedItemsAsync(string prompt)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var dte = (DTE2)await GetServiceAsync(typeof(DTE));
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var paths = new List<string>();
            foreach (SelectedItem item in dte.SelectedItems)
            {
                var path = item.ProjectItem != null ? item.ProjectItem.FileNames[1] : item.Project?.FullName;
                if (!string.IsNullOrEmpty(path)) paths.Add(path.TrimEnd('\\'));
            }
            if (paths.Count == 0) return;

            if (prompt != null)
            {
                await AskAsync(prompt + string.Join(", ", paths));
                return;
            }
            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            foreach (var path in paths.Take(20)) window.Chat.Mention(path, null, 0);
        }
    }
}
