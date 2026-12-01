using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using DilanCodeVS.Core;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>Extensions > Dilan > About: what the extension is, its version and where its code is.</summary>
    internal sealed class AboutWindow : DialogWindow
    {
        internal const string Repository = "https://github.com/dilandau2001/ClaudeCodeVS";

        private AboutWindow()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Title = "About " + Product.FullName;
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            HasMinimizeButton = false;
            HasMaximizeButton = false;
            ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(this, true);
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

            var root = new Grid { Margin = new Thickness(20) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = Icon128();
            if (icon != null) root.Children.Add(new Image { Source = icon, Width = 72, Height = 72, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 18, 0) });

            var text = new StackPanel();
            Grid.SetColumn(text, 1);
            text.Children.Add(new TextBlock { Text = Product.FullName + " for Visual Studio", FontSize = 20, FontWeight = FontWeights.SemiBold });
            var version = new TextBlock { Text = "Version " + Version(), Margin = new Thickness(0, 2, 0, 12) };
            version.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.SystemGrayTextBrushKey);
            text.Children.Add(version);
            Paragraph(text, "An AI coding agent inside Visual Studio: chat panel, change review in the editor, inline suggestions, voice and agent tools that build, test and debug your solution.");
            Paragraph(text, "It works with your Claude account or with other providers and local models (LM Studio, Ollama, OpenAI, Gemini and more).");
            Paragraph(text, "Requirement: the Claude Code command line tool (claude.exe, free to install). It is the agent engine that reads files, runs tools and edits code, also when the model comes from another provider. A Claude account or subscription is only needed for the Claude provider; Claude Desktop is not needed.");
            Paragraph(text, "Unofficial community project, not affiliated with or endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic.");

            var links = new TextBlock { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            AddLink(links, "Source code, documentation and issues on GitHub", Repository);
            links.Inlines.Add(new LineBreak());
            AddLink(links, "Report a problem or suggest an idea", Repository + "/issues");
            text.Children.Add(links);

            var close = new Button { Content = "Close", MinWidth = 86, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true, IsCancel = true };
            close.Click += (s, e) => Close();
            text.Children.Add(close);
            root.Children.Add(text);
            Content = root;
        }

        internal static void Show(DilanCodePackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            new AboutWindow().ShowModal();
        }

        private static void Paragraph(Panel panel, string text) =>
            panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });

        private static void AddLink(TextBlock block, string text, string url)
        {
            var link = new Hyperlink(new Run(text)) { NavigateUri = new Uri(url), ToolTip = url };
            link.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
            link.RequestNavigate += (s, e) =>
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
                e.Handled = true;
            };
            block.Inlines.Add(link);
        }

        private static string Folder => Path.GetDirectoryName(typeof(AboutWindow).Assembly.Location);

        /// <summary>The version of the installed VSIX, from its manifest; the assembly version otherwise.</summary>
        private static string Version()
        {
            try
            {
                var manifest = XDocument.Load(Path.Combine(Folder, "extension.vsixmanifest"));
                var identity = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity");
                var value = (string)identity?.Attribute("Version");
                if (!string.IsNullOrEmpty(value)) return value;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Xml.XmlException) { }
            return typeof(AboutWindow).Assembly.GetName().Version.ToString(3);
        }

        private static BitmapImage Icon128()
        {
            var path = Path.Combine(Folder, "Resources", "Dilan128.png");
            if (!File.Exists(path)) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            return image;
        }
    }
}
