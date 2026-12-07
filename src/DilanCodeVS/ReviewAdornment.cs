using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DilanCodeVS.Core.Cli;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Utilities;

namespace DilanCodeVS
{
    /// <summary>
    /// Inside the editor: added lines on a green background, removed lines in red above,
    /// and Keep / Undo buttons on each block.
    /// </summary>
    internal sealed class ReviewAdornment : ILineTransformSource
    {
        internal const string BackgroundLayer = "ClaudeReviewBackground";
        internal const string ControlsLayer = "ClaudeReviewControls";
        private const int MaxRemovedLines = 30;

        private static readonly Brush AddedBrush = Frozen(Color.FromArgb(48, 80, 200, 90));
        private static readonly Brush RemovedBrush = Frozen(Color.FromArgb(48, 230, 80, 80));

        private readonly IWpfTextView _view;
        private readonly string _path;
        private IReadOnlyList<PendingHunk> _hunks = new PendingHunk[0];
        // Lines (0-based) that need space above for the removed text.
        private readonly Dictionary<int, PendingHunk> _gaps = new Dictionary<int, PendingHunk>();

        private ReviewAdornment(IWpfTextView view)
        {
            _view = view;
            if (view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document))
                _path = document.FilePath;
            ChangeReview.Instance.Changed += Update;
            view.TextBuffer.Changed += OnTextChanged;
            view.LayoutChanged += OnLayoutChanged;
            view.Closed += (s, e) =>
            {
                ChangeReview.Instance.Changed -= Update;
                view.TextBuffer.Changed -= OnTextChanged;
                view.LayoutChanged -= OnLayoutChanged;
            };
        }

        public static ReviewAdornment For(IWpfTextView view) =>
            view.Properties.GetOrCreateSingletonProperty(() => new ReviewAdornment(view));

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private void OnTextChanged(object sender, TextContentChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Update();
        }

        private void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Draw();
        }

        public void Update()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_path == null || _view.IsClosed) return;
            var hadHunks = _hunks.Count > 0;
            _hunks = ChangeReview.Instance.IsPending(_path)
                ? ChangeReview.Instance.Hunks(_path, _view.TextBuffer.CurrentSnapshot.GetText())
                : new PendingHunk[0];
            if (!hadHunks && _hunks.Count == 0) return;

            _gaps.Clear();
            var last = _view.TextSnapshot.LineCount - 1;
            foreach (var hunk in _hunks.Where(h => h.Removed.Count > 0)) _gaps[Math.Max(0, Math.Min(hunk.NewStart, last))] = hunk;
            Relayout();
        }

        // Showing the first visible line again forces the spaces to be recalculated.
        private void Relayout()
        {
#pragma warning disable VSTHRD001, VSTHRD110 // It can be called during a layout in progress: it is postponed.
            _view.VisualElement.Dispatcher.BeginInvoke((Action)(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (_view.IsClosed || _view.InLayout || _view.TextViewLines == null) return;
                var first = _view.TextViewLines.FirstVisibleLine;
                _view.DisplayTextLineContainingBufferPosition(first.Start, first.Top - _view.ViewportTop, ViewRelativePosition.Top);
                Draw();
            }));
#pragma warning restore VSTHRD001, VSTHRD110
        }

        public LineTransform GetLineTransform(ITextViewLine line, double yPosition, ViewRelativePosition placement)
        {
            var transform = line.DefaultLineTransform;
            if (_gaps.Count == 0 || !line.IsFirstTextViewLineForSnapshotLine) return transform;
            if (!_gaps.TryGetValue(line.Start.GetContainingLine().LineNumber, out var hunk)) return transform;
            var height = Math.Min(hunk.Removed.Count, MaxRemovedLines) * _view.LineHeight;
            return new LineTransform(transform.TopSpace + height, transform.BottomSpace, transform.VerticalScale);
        }

        private void Draw()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_view.IsClosed || _view.InLayout || _view.TextViewLines == null) return;
            var background = _view.GetAdornmentLayer(BackgroundLayer);
            var controls = _view.GetAdornmentLayer(ControlsLayer);
            background.RemoveAllAdornments();
            controls.RemoveAllAdornments();

            var snapshot = _view.TextSnapshot;
            var font = _view.FormattedLineSource?.DefaultTextProperties;
            if (font == null) return;
            var explained = new HashSet<string>();
            foreach (var hunk in _hunks)
            {
                var number = Math.Max(0, Math.Min(hunk.NewStart, snapshot.LineCount - 1));
                for (var i = number; i < Math.Min(hunk.NewStart + hunk.AddedCount, snapshot.LineCount); i++)
                {
                    var added = snapshot.GetLineFromLineNumber(i);
                    var visible = _view.TextViewLines.GetTextViewLineContainingBufferPosition(added.Start);
                    if (visible == null) continue;
                    var rect = new Rectangle { Width = Math.Max(_view.ViewportWidth, _view.MaxTextRightCoordinate), Height = visible.TextHeight, Fill = AddedBrush };
                    Canvas.SetLeft(rect, _view.ViewportLeft);
                    Canvas.SetTop(rect, visible.TextTop);
                    background.AddAdornment(AdornmentPositioningBehavior.TextRelative, visible.Extent, null, rect, null);
                }

                var line = _view.TextViewLines.GetTextViewLineContainingBufferPosition(snapshot.GetLineFromLineNumber(number).Start);
                if (line == null) continue;

                if (hunk.Removed.Count > 0)
                {
                    var shown = hunk.Removed.Take(MaxRemovedLines).ToList();
                    var block = new TextBlock
                    {
                        Text = string.Join("\n", shown.Select(l => l.Replace("\t", "    "))),
                        FontFamily = font.Typeface.FontFamily,
                        FontSize = font.FontRenderingEmSize,
                        LineHeight = _view.LineHeight,
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        Foreground = font.ForegroundBrush,
                        Background = RemovedBrush,
                        Width = Math.Max(_view.ViewportWidth, _view.MaxTextRightCoordinate),
                        Height = shown.Count * _view.LineHeight,
                        ToolTip = hunk.Removed.Count > MaxRemovedLines ? $"{hunk.Removed.Count} lines removed" : null,
                    };
                    Canvas.SetLeft(block, _view.ViewportLeft);
                    Canvas.SetTop(block, line.TextTop - block.Height);
                    controls.AddAdornment(AdornmentPositioningBehavior.TextRelative, line.Extent, null, block, null);
                }

                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                var addedLines = Enumerable.Range(hunk.NewStart, Math.Max(0, Math.Min(hunk.AddedCount, snapshot.LineCount - hunk.NewStart)))
                    .Select(i => snapshot.GetLineFromLineNumber(i).GetText()).ToList();
                var reason = ChangeReview.Instance.Reasons.For(_path, addedLines);
                // The whole reason the first time; on the other blocks of the same change, only the icon (hover shows it).
                if (reason != null) buttons.Children.Add(Reason(reason, explained.Add(reason)));
                buttons.Children.Add(Button("✓ Keep", "Accept this change", hunk.Index, keep: true));
                buttons.Children.Add(Button("✗ Undo", "Restore the previous text", hunk.Index, keep: false));
                buttons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(buttons, _view.ViewportRight - buttons.DesiredSize.Width - 8);
                Canvas.SetTop(buttons, line.TextTop - (hunk.Removed.Count > 0 ? _view.LineHeight : 0));
                controls.AddAdornment(AdornmentPositioningBehavior.TextRelative, line.Extent, null, buttons, null);
            }
        }

        /// <summary>Why the agent made the change: a short text (the whole one on hover).</summary>
        private FrameworkElement Reason(string reason, bool full)
        {
            var text = new TextBlock
            {
                Text = full ? "\U0001F4A1 " + reason : "\U0001F4A1",
                FontSize = 11,
                FontStyle = FontStyles.Italic,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = Math.Max(160, _view.ViewportWidth * 0.45),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.White,
            };
            var tip = new TextBlock { Text = "Why Dilan made this change:\n" + reason, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
            return new Border
            {
                Child = text,
                ToolTip = tip,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(0, 0, 2, 0),
                Background = Frozen(Color.FromArgb(220, 60, 70, 110)),
                CornerRadius = new CornerRadius(2),
            };
        }

        private Button Button(string text, string tip, int index, bool keep)
        {
            var button = new Button
            {
                Content = text,
                ToolTip = tip,
                FontSize = 11,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(2, 0, 0, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Focusable = false,
                Background = keep ? Frozen(Color.FromRgb(46, 125, 50)) : Frozen(Color.FromRgb(90, 90, 96)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
            };
            button.Click += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (keep) ChangeReview.Instance.Keep(_path, index);
                else ChangeReview.Instance.Undo(_path, index);
            };
            return button;
        }
    }

    [Export(typeof(IWpfTextViewCreationListener))]
    [Export(typeof(ILineTransformSourceProvider))]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class ReviewAdornmentProvider : IWpfTextViewCreationListener, ILineTransformSourceProvider
    {
        [Export(typeof(AdornmentLayerDefinition))]
        [Name(ReviewAdornment.BackgroundLayer)]
        [Order(Before = PredefinedAdornmentLayers.Selection)]
        internal AdornmentLayerDefinition Background = null;

        [Export(typeof(AdornmentLayerDefinition))]
        [Name(ReviewAdornment.ControlsLayer)]
        [Order(After = PredefinedAdornmentLayers.Caret)]
        internal AdornmentLayerDefinition Controls = null;

        public void TextViewCreated(IWpfTextView textView)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ReviewAdornment.For(textView).Update();
        }

        public ILineTransformSource Create(IWpfTextView textView) => ReviewAdornment.For(textView);
    }
}
