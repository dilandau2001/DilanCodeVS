using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Prompts;
using EnvDTE;
using EnvDTE80;
using Microsoft;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;

using Act = DilanCodeVS.Core.Prompts.DilanAction;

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
            AddCommand(commands, 0x010C, () => AskAboutSelectionAsync(Act.Document));
            AddCommand(commands, 0x010D, () => AskAboutSelectionAsync(Act.Simplify));
            AddCommand(commands, 0x010E, () => AskAboutSelectionAsync(Act.FindBugs));
            AddCommand(commands, 0x010F, () => AskAboutSelectionAsync(Act.BetterNames));
            AddCommand(commands, 0x0110, () => AskAboutSelectionAsync(Act.AdaptPasted));
            AddCommand(commands, 0x0111, async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                var selection = Host.ReadSelection();
                if (selection == null) return;
                await AskAsync($"Set a conditional breakpoint (setBreakpoint with condition) at line {selection.StartLine + 1} of {selection.FilePath}. " +
                               "Ask me for the condition if the code does not make it obvious.");
            });
            AddCommand(commands, 0x0112, () => AboutSelectedItemsAsync(null));
            AddCommand(commands, 0x0113, () => AboutSelectedItemsAsync(Act.Explain));
            AddCommand(commands, 0x0114, () => AboutSelectedItemsAsync(Act.FindBugs));
            AddCommand(commands, 0x0115, () => AboutSelectedItemsAsync(Act.WriteTests));
            AddCommand(commands, 0x0116, () => AskAsync("Read the Debug and Build panes of the Output window with readOutput and explain the relevant errors or warnings."));
            AddCommand(commands, 0x011B, () => NextEdit.SuggestAsync(this));
            AddTestCommand(commands, 0x011C, TestAction.Explain);
            AddTestCommand(commands, 0x0127, TestAction.Debug);
            AddTestCommand(commands, 0x0128, TestAction.Profile);
            AddTestCommand(commands, 0x011D, TestAction.Fix);
            AddCommand(commands, 0x011E, () => AskAsync(Act.ReviewChanges.Prompt()));
            AddCommand(commands, 0x011F, () => AskAsync(Act.ResolveConflicts.Prompt()));
            AddCommand(commands, 0x0120, () => AskAsync(Act.WriteCommitMessage.Prompt()));
            AddCommand(commands, 0x0118, () => QuickFix.FixSelectedErrorAsync(this));
            AddCommand(commands, 0x0117, () => TestExplorerActionAsync(TestAction.Fix));
        }

        /// <summary>
        /// An action of the Test Explorer context menu. It is enabled when it applies to the selection: Explain and Fix
        /// to failed tests, Debug and Profile to any test (with nothing selected, Explain and Fix take the failing ones).
        /// </summary>
        private void AddTestCommand(OleMenuCommandService commands, int id, TestAction action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var command = new OleMenuCommand((s, e) => Run(() => TestExplorerActionAsync(action)), new CommandID(CommandSet, id));
            command.BeforeQueryStatus += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var nodes = TestExplorerSelection.Read();
                // Unknown selection (Test Explorer closed or changed): enabled, the action says what it found.
                command.Enabled = nodes == null || TestRequests.Applies(action, nodes.Count > 0, nodes.Any(n => n.Failed));
                // Debug is not offered for a failure (Explain is): hidden rather than greyed out.
                if (action == TestAction.Debug) command.Visible = command.Enabled;
            };
            commands.AddCommand(command);
        }

        /// <summary>
        /// Asks the agent about the selected tests, or the failing ones when nothing is selected, naming them with their
        /// last result so it runs only those (never the whole suite).
        /// </summary>
        private async Task TestExplorerActionAsync(TestAction action)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var nodes = TestExplorerSelection.Read() ?? new List<SelectedTestNode>();
            var explorer = TestExplorerBridge.TryCreate();
            await System.Threading.Tasks.TaskScheduler.Default;
            var known = new List<KnownTest>();
            if (explorer != null)
                foreach (var test in await explorer.TestsAsync())
                {
                    var failed = test.State == "Failed";
                    known.Add(new KnownTest
                    {
                        Name = test.FullyQualifiedName,
                        Project = Path.GetFileNameWithoutExtension(test.Source),
                        Failed = failed,
                        Message = failed ? test.LastResult().Message : null,
                    });
                }

            // For diagnosing: with DILAN_DUMP set to a folder, what was selected and what Test Explorer knew.
            var dump = Environment.GetEnvironmentVariable("DILAN_DUMP");
            if (!string.IsNullOrEmpty(dump) && Directory.Exists(dump))
                File.WriteAllText(Path.Combine(dump, $"{DateTime.Now:HHmmss}.test-selection.json"),
                    Newtonsoft.Json.JsonConvert.SerializeObject(new { action = action.ToString(), nodes, known }, Newtonsoft.Json.Formatting.Indented));

            var subject = TestRequests.Subject(action, TestRequests.Expand(nodes, known));
            var prompt = TestRequests.Prompt(action, subject);
            if (prompt == null && explorer == null && (action == TestAction.Explain || action == TestAction.Fix))
                prompt = (action == TestAction.Explain ? Act.ExplainFailures : Act.FixFailingTests).Prompt();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            if (prompt == null)
            {
                Host.Status(action == TestAction.Explain || action == TestAction.Fix
                    ? "Dilan: no failed test in Test Explorer. Run the tests first, or select the ones to look at."
                    : "Dilan: select one or more tests in Test Explorer.");
                return;
            }
            // Explain, Debug and Fix of named tests: Dilan runs them first and gives the agent the result. Profile asks no model.
            if (subject.Count > 0)
            {
                var window = await ShowPanelAsync();
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                if (action == TestAction.Profile) window.Chat.ProfileTests(subject);
                else window.Chat.TestAction(action, subject);
                return;
            }
            await AskAsync(prompt);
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

        /// <summary>An action about the selection of the editor, described with its lines and file.</summary>
        /// <summary>Write Unit Tests from the editor: the selected lines, or the whole file when nothing is selected.</summary>
        private async Task WriteTestsForSelectionAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var selection = Host.ReadSelection();
            if (selection == null || string.IsNullOrEmpty(selection.FilePath)) return;
            var scope = new DilanCodeVS.Core.Prompts.UncoveredCode.Scope { File = selection.FilePath };
            string about;
            if (selection.IsEmpty) about = "the file " + selection.FilePath;
            else
            {
                var end = selection.EndCharacter == 0 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
                scope.FirstLine = selection.StartLine + 1;
                scope.LastLine = end + 1;
                about = $"the selected code (lines {scope.FirstLine}-{scope.LastLine} of {selection.FilePath})";
            }
            scope.About = about;
            await WriteTestsAsync(new List<DilanCodeVS.Core.Prompts.UncoveredCode.Scope> { scope }, about);
        }

        private async Task AskAboutSelectionAsync(Act action)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            await AskAsync(action.Prompt(AboutSelection()));
        }

        /// <summary>"the selected code (lines 10-20 of C:\...\Checkout.cs)", or the line of the caret when nothing is selected.</summary>
        internal string AboutSelection()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var selection = Host.ReadSelection();
            if (selection == null) return "the selected code";
            if (selection.IsEmpty) return $"the code at line {selection.StartLine + 1} of {selection.FilePath}";
            var end = selection.EndCharacter == 0 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
            return $"the selected code (lines {selection.StartLine + 1}-{end + 1} of {selection.FilePath})";
        }

        /// <summary>With a null action it only mentions the items in the text box.</summary>
        private async Task AboutSelectedItemsAsync(Act action)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var dte = (DTE2)await GetServiceAsync(typeof(DTE));
            Assumes.Present(dte);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var paths = new List<string>();
            foreach (SelectedItem item in dte.SelectedItems)
            {
                var path = item.ProjectItem != null ? item.ProjectItem.FileNames[1] : item.Project?.FullName;
                if (!string.IsNullOrEmpty(path)) paths.Add(path.TrimEnd('\\'));
            }
            if (paths.Count == 0) return;

            if (action == Act.WriteTests)
            {
                await WriteTestsAsync(DilanCodeVS.Core.Prompts.UncoveredCode.ScopesFor(paths), (paths.Count == 1 ? "this file: " : "these files: ") + string.Join(", ", paths));
                return;
            }
            if (action != null)
            {
                await AskAsync(action.Prompt((paths.Count == 1 ? "this file: " : "these files: ") + string.Join(", ", paths)));
                return;
            }
            var window = await ShowPanelAsync();
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            foreach (var path in paths.Take(20)) window.Chat.Mention(path, null, 0);
        }
    }
}
