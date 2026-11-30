using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>
    /// Strip to drop Solution Explorer items on: the web page does not receive Visual Studio drags.
    /// </summary>
    internal sealed partial class ChatControl
    {
        private UIElement Layout()
        {
            var text = new TextBlock
            {
                Text = "⤓ Drop Solution Explorer items or selected code here",
                HorizontalAlignment = HorizontalAlignment.Center,
                Opacity = 0.6,
                FontSize = 11,
                Margin = new Thickness(4, 2, 4, 2),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            var strip = new Border { Child = text, AllowDrop = true };
            strip.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            strip.DragOver += (s, e) =>
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            };
            strip.Drop += (s, e) =>
            {
                e.Handled = true;
                ThreadHelper.ThrowIfNotOnUIThread();
                Dropped(e.Data);
            };

            var panel = new DockPanel();
            DockPanel.SetDock(strip, Dock.Bottom);
            panel.Children.Add(strip);
            panel.Children.Add(_web);
            return panel;
        }

        private void Dropped(IDataObject data)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var paths = new List<string>();
            if (data.GetData(DataFormats.FileDrop) is string[] files) paths.AddRange(files);
            else if (data.GetFormats().Any(f => f.Contains("PROJECTITEMS")))
            {
                // What is dragged from Solution Explorer is what is selected in it.
                var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
                foreach (SelectedItem item in dte.SelectedItems)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    var path = item.ProjectItem != null ? item.ProjectItem.FileNames[1] : item.Project?.FullName;
                    if (!string.IsNullOrEmpty(path)) paths.Add(path.TrimEnd('\\'));
                }
            }

            if (paths.Count > 0)
                foreach (var path in paths.Take(20)) Mention(path, null, 0);
            else if (data.GetData(DataFormats.UnicodeText) is string code && code.Length > 0)
                Post("insert", new { text = "\n```\n" + code + "\n```\n" });
        }
    }
}
