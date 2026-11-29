using System;
using System.Linq;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.CommandBars;
using Microsoft.VisualStudio.Shell;

namespace ClaudeCodeVS
{
    /// <summary>
    /// Añade botones de Claude a menús de Git Changes y del Explorador de pruebas. Esos menús no tienen un
    /// identificador publicado, así que se buscan por nombre al arrancar.
    /// </summary>
    internal static class NativeMenus
    {
        private static readonly (string bar, int command)[] Placements =
        {
            ("Test Explorer", 0x011C),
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
            foreach (var (barName, id) in Placements)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    var command = dte.Commands.Item(commandSet.ToString("B"), id);
                    foreach (var bar in bars.Where(b => b.Name == barName))
                    {
                        ThreadHelper.ThrowIfNotOnUIThread();
                        // Visual Studio conserva los controles entre sesiones: no duplicarlos.
                        if (bar.Controls.Cast<CommandBarControl>().Any(c =>
                        {
                            ThreadHelper.ThrowIfNotOnUIThread();
                            return c.Caption.IndexOf("Claude", StringComparison.Ordinal) >= 0 && Same(c.Caption, Captions(id));
                        })) continue;
                        var control = (CommandBarControl)command.AddControl(bar, bar.Controls.Count + 1);
                        control.Caption = Captions(id);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.COMException)
                {
                    // Un menú que no exista en esta versión no debe impedir que cargue la extensión.
                    System.Diagnostics.Debug.WriteLine($"[Claude Code] menu {barName}: {ex.Message}");
                }
            }
        }

        private static bool Same(string a, string b) => a.Replace("&", "") == b;

        internal static string Captions(int id)
        {
            switch (id)
            {
                case 0x011C: return "Explain failures with Claude";
                case 0x011D: return "Fix failing tests with Claude";
                case 0x011E: return "Review with Claude";
                case 0x011F: return "Resolve conflicts with Claude";
                default: return "Commit message with Claude";
            }
        }
    }
}
