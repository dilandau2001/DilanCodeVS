using System;
using System.Linq;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.CommandBars;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>
    /// Adds Dilan buttons to the menus of Git Changes and Test Explorer. Those menus have no published
    /// identifier, so they are found by name when the extension starts.
    /// </summary>
    internal static class NativeMenus
    {
        private const string Tag = "DilanCodeVS";

        private static readonly (string bar, int command)[] Placements =
        {
            ("Test Explorer", 0x011C),
            ("Test Explorer", 0x0127),
            ("Test Explorer", 0x0128),
            ("Test Explorer", 0x011D),
            ("Git Changes Context Menu", 0x011E),
            ("Git Changes Actions Menu", 0x011E),
            ("Git Changes Unmerged Context Menu", 0x011F),
            ("Git Commit Menu", 0x0120),
        };

        public static void Add(DTE2 dte, Guid commandSet)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var bars = ((CommandBars)dte.CommandBars).Cast<CommandBar>().ToList();
            foreach (var bar in bars.Where(b => Placements.Any(p => p.bar == b.Name)))
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    // Visual Studio keeps these controls between sessions. Earlier versions added them again
                    // when the caption changed (Claude → Dilan), so all of ours are removed and added once.
                    foreach (var old in bar.Controls.Cast<CommandBarControl>().Where(IsOurs).ToList())
                    {
                        ThreadHelper.ThrowIfNotOnUIThread();
                        old.Delete();
                    }

                    foreach (var (_, id) in Placements.Where(p => p.bar == bar.Name))
                    {
                        ThreadHelper.ThrowIfNotOnUIThread();
                        // One item that cannot be added (a command without a name, for example) must not leave out the others.
                        try
                        {
                            var command = dte.Commands.Item(commandSet.ToString("B"), id);
                            // Right after an install Visual Studio sometimes starts with no name for some commands (until
                            // the next start), and AddControl needs one: then a button of ours raises the command by its id.
                            if (string.IsNullOrEmpty(command.Name))
                            {
                                AddRaisingButton(dte, bar, commandSet, id);
                                continue;
                            }
                            var control = (CommandBarControl)command.AddControl(bar, bar.Controls.Count + 1);
                            control.Caption = Captions(id);
                            control.Tag = Tag;
                            // With the icon of the command (the Dilan icon), like the other menus of the extension.
                            if (control is CommandBarButton button) button.Style = MsoButtonStyle.msoButtonIconAndCaption;
                        }
                        catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.COMException)
                        {
                            System.Diagnostics.Debug.WriteLine($"[Dilan] menu {bar.Name}, command 0x{id:X}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.COMException)
                {
                    // A menu that does not exist in this version must not stop the extension from loading.
                    System.Diagnostics.Debug.WriteLine($"[Dilan] menu {bar.Name}: {ex.Message}");
                }
            }
        }

        // The buttons must stay referenced: their Click handler lives as long as they do.
        private static readonly System.Collections.Generic.List<CommandBarButton> Raising = new System.Collections.Generic.List<CommandBarButton>();

        /// <summary>
        /// A button that runs the command through DTE by its guid and id, for a command Visual Studio left without a
        /// name. It is temporary (not kept between sessions) and always enabled: the action says when there is nothing to do.
        /// </summary>
        private static void AddRaisingButton(DTE2 dte, CommandBar bar, Guid commandSet, int id)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var button = (CommandBarButton)bar.Controls.Add(MsoControlType.msoControlButton, Type.Missing, Type.Missing, bar.Controls.Count + 1, true);
            button.Caption = Captions(id);
            button.Tag = Tag;
            // Text only: Visual Studio does not implement Picture on these buttons (it throws E_NOTIMPL).
            button.Style = MsoButtonStyle.msoButtonCaption;
            button.Click += (CommandBarButton control, ref bool cancel) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                object customIn = null, customOut = null;
                dte.Commands.Raise(commandSet.ToString("B"), id, ref customIn, ref customOut);
            };
            Raising.Add(button);
        }

        /// <summary>A control added by this extension, now or by a version before the rename.</summary>
        private static bool IsOurs(CommandBarControl control)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (control.Tag == Tag) return true;
            var caption = control.Caption.Replace("&", "");
            return OldCaptions.Contains(caption) || new[] { 0x011C, 0x011D, 0x011E, 0x011F, 0x0120, 0x0127, 0x0128 }.Any(id => Captions(id) == caption);
        }

        private static readonly string[] OldCaptions =
        {
            "Explain failures with Claude", "Fix failing tests with Claude", "Review with Claude",
            "Resolve conflicts with Claude", "Commit message with Claude",
            "Explain failures with Dilan", "Fix failing tests with Dilan", "Review with Dilan",
            "Resolve conflicts with Dilan", "Commit message with Dilan",
            "Dilan: Explain Failures", "Dilan: Fix Failing Tests",
        };

        internal static string Captions(int id)
        {
            switch (id)
            {
                case 0x011C: return Core.Prompts.TestRequests.Caption(Core.Prompts.TestAction.Explain);
                case 0x0127: return Core.Prompts.TestRequests.Caption(Core.Prompts.TestAction.Debug);
                case 0x0128: return Core.Prompts.TestRequests.Caption(Core.Prompts.TestAction.Profile);
                case 0x011D: return Core.Prompts.TestRequests.Caption(Core.Prompts.TestAction.Fix);
                case 0x011E: return "Dilan: Review";
                case 0x011F: return "Dilan: Resolve Conflicts";
                default: return "Dilan: Commit Message";
            }
        }
    }
}
