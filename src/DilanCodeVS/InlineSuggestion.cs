using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DilanCodeVS.Core.Cli;
using Microsoft.VisualStudio.Commanding;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Editor.Commanding.Commands;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>Ghost text in the editor: Tab inserts it, Esc dismisses it.</summary>
    internal sealed class InlineSuggestion
    {
        internal const string LayerName = "ClaudeInlineSuggestion";
        private static DilanCodeVS.Core.Agent.ICompleter _completer;
        private static string _completerKey;

        private readonly IWpfTextView _view;
        private IAdornmentLayer _layer;
        private DispatcherTimer _typing;
        private CancellationTokenSource _request;
        private ITrackingPoint _position;
        private string _text;

        private InlineSuggestion(IWpfTextView view)
        {
            _view = view;
            view.Caret.PositionChanged += (s, e) => Dismiss();
            view.TextBuffer.Changed += OnTextChanged;
            view.LayoutChanged += (s, e) => Draw();
            view.Closed += (s, e) =>
            {
                view.TextBuffer.Changed -= OnTextChanged;
                _typing?.Stop();
                Dismiss();
            };
        }

        public bool IsVisible => _text != null;

        /// <summary>The suggestion shown, or null (for the remote control).</summary>
        internal string Text => _text;

        public static InlineSuggestion For(IWpfTextView view) =>
            view.Properties.GetOrCreateSingletonProperty(() => new InlineSuggestion(view));

        public static InlineSuggestion ForActiveView(VsIdeHost host)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = host.ActiveView();
            return view == null ? null : For(view);
        }

        internal static void Shutdown() => _completer?.Dispose();

        private void OnTextChanged(object sender, TextContentChangedEventArgs e)
        {
            Dismiss();
            var package = DilanCodePackage.Instance;
            if (package == null || !package.Options.AutomaticSuggestions || !_view.HasAggregateFocus) return;
            if (_typing == null)
            {
                _typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                _typing.Tick += (s, a) =>
                {
                    _typing.Stop();
                    Request();
                };
            }
            _typing.Stop();
            _typing.Start();
        }

        public void Request()
        {
            var package = DilanCodePackage.Instance;
            if (package?.Host == null || _view.IsClosed) return;
            package.Run(() => RequestAsync(package));
        }

        private async Task RequestAsync(DilanCodePackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Dismiss();
            var folder = package.Host.WorkspaceFolder;
            // Only in folders the user already trusted from the panel.
            if (folder == null || !package.Options.TrustedFolders.Split('|').Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                package.Host.Status("Dilan: open the panel and trust the folder before asking for suggestions.");
                return;
            }
            var builtIn = package.UsesBuiltInAgent;
            var executable = builtIn ? "built-in:" + DilanCodeVS.Core.Providers.ModelProvider.Current.Label : ClaudeLocator.Find(package.Options.ClaudePath);
            if (executable == null || builtIn && DilanCodeVS.Core.Providers.ModelProvider.Current.IsClaude) return;

            var snapshot = _view.TextSnapshot;
            var caret = _view.Caret.Position.BufferPosition;
            if (caret.Snapshot != snapshot) return;
            var name = _view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document)
                ? Path.GetFileName(document.FilePath) : "code";
            var prompt = Completer.BuildPrompt(name, snapshot.GetText(0, caret.Position), snapshot.GetText(caret.Position, snapshot.Length - caret.Position));

            var key = executable + "|" + folder + "|" + package.Options.CompletionModel;
            if (key != _completerKey)
            {
                _completer?.Dispose();
                _completer = package.CreateCompleter(folder, package.Options.CompletionModel);
                _completerKey = key;
            }

            _request = new CancellationTokenSource();
            var request = _request;
            // Typing or Esc cancels the request (Dismiss); running out of time is said in the status bar.
            var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, timeout.Token);
            var token = linked.Token;
            var position = snapshot.CreateTrackingPoint(caret.Position, PointTrackingMode.Negative);
            package.Host.Status("Dilan is thinking of a suggestion…");
            try
            {
                var text = await _completer.CompleteAsync(prompt, token, partial: soFar => package.Run(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    // It arrives out of order with the end: it is never replaced by something shorter.
                    if (token.IsCancellationRequested || _view.IsClosed || _view.TextSnapshot != snapshot
                        || soFar.Length <= (_text?.Length ?? 0)) return;
                    _text = soFar;
                    _position = position;
                    Draw();
                }));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                // If the user kept typing, the suggestion is no longer valid.
                if (token.IsCancellationRequested || _view.IsClosed || _view.TextSnapshot != snapshot) return;
                package.Host.Status(text.Length == 0 ? "Dilan has no suggestion here." : "Tab to accept, Esc to dismiss.");
                if (text.Length == 0)
                {
                    _text = null;
                    _layer?.RemoveAllAdornments();
                    return;
                }
                _text = text;
                _position = position;
                Draw();
            }
            catch (OperationCanceledException) when (!request.IsCancellationRequested)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                package.Host.Status("Dilan: the model took more than a minute for a suggestion. A thinking model on a remote server, or a slow local one, may be too slow for suggestions.");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.Net.Http.HttpRequestException || ex is DilanCodeVS.Core.Agent.ModelException || ex is System.IO.IOException)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                package.Host.Status("Dilan: no suggestion. " + ex.Message);
            }
            finally
            {
                linked.Dispose();
                timeout.Dispose();
            }
        }

        private void Draw()
        {
            if (_text == null || _view.IsClosed || _view.InLayout) return;
            _layer = _layer ?? _view.GetAdornmentLayer(LayerName);
            _layer.RemoveAllAdornments();
            var point = _position.GetPoint(_view.TextSnapshot);
            var line = _view.TextViewLines.GetTextViewLineContainingBufferPosition(point);
            if (line == null) return;

            var bounds = line.GetCharacterBounds(point);
            var properties = _view.FormattedLineSource.DefaultTextProperties;
            var block = new TextBlock
            {
                Text = _text,
                FontFamily = properties.Typeface.FontFamily,
                FontSize = properties.FontRenderingEmSize,
                Foreground = Brushes.Gray,
                Background = _view.Background,
                Opacity = 0.85,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(block, bounds.Left);
            Canvas.SetTop(block, bounds.TextTop);
            _layer.AddAdornment(AdornmentPositioningBehavior.TextRelative, new SnapshotSpan(point, 0), null, block, null);
        }

        public void Dismiss()
        {
            _request?.Cancel();
            _text = null;
            _layer?.RemoveAllAdornments();
        }

        public void Accept()
        {
            if (_text == null) return;
            var text = _text;
            var position = _position.GetPoint(_view.TextBuffer.CurrentSnapshot).Position;
            Dismiss();
            var lineBreak = _view.TextBuffer.CurrentSnapshot.GetLineFromPosition(position).GetLineBreakText();
            var newLine = lineBreak.Length > 0 ? lineBreak : Environment.NewLine;
            _view.TextBuffer.Insert(position, text.Replace("\n", newLine));
        }
    }

    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class InlineSuggestionListener : IWpfTextViewCreationListener
    {
        [Export(typeof(AdornmentLayerDefinition))]
        [Name(InlineSuggestion.LayerName)]
        [Order(After = PredefinedAdornmentLayers.Text)]
        internal AdornmentLayerDefinition Layer = null;

        public void TextViewCreated(IWpfTextView textView) => InlineSuggestion.For(textView);
    }

    /// <summary>
    /// Tab and Esc while a suggestion is shown, ahead of everything else: a command filter of the text view runs before
    /// the editor's command handlers, where Roslyn, IntelliCode or Copilot took Tab first and it moved the code instead.
    /// </summary>
    [Export(typeof(IVsTextViewCreationListener))]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class SuggestionKeyFilterListener : IVsTextViewCreationListener
    {
        [Import] internal IVsEditorAdaptersFactoryService Adapters = null;

        public void VsTextViewCreated(IVsTextView textViewAdapter)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = Adapters.GetWpfTextView(textViewAdapter);
            if (view == null) return;
            var filter = new SuggestionKeyFilter(view);
            if (textViewAdapter.AddCommandFilter(filter, out var next) == Microsoft.VisualStudio.VSConstants.S_OK) filter.Next = next;
        }
    }

    internal sealed class SuggestionKeyFilter : Microsoft.VisualStudio.OLE.Interop.IOleCommandTarget
    {
        private readonly IWpfTextView _view;
        internal Microsoft.VisualStudio.OLE.Interop.IOleCommandTarget Next;

        public SuggestionKeyFilter(IWpfTextView view) => _view = view;

        public int Exec(ref Guid group, uint id, uint options, IntPtr input, IntPtr output)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (group == Microsoft.VisualStudio.VSConstants.VSStd2K)
            {
                var suggestion = InlineSuggestion.For(_view);
                if (suggestion.IsVisible && id == (uint)Microsoft.VisualStudio.VSConstants.VSStd2KCmdID.TAB)
                {
                    suggestion.Accept();
                    return Microsoft.VisualStudio.VSConstants.S_OK;
                }
                if (suggestion.IsVisible && id == (uint)Microsoft.VisualStudio.VSConstants.VSStd2KCmdID.CANCEL)
                {
                    suggestion.Dismiss();
                    return Microsoft.VisualStudio.VSConstants.S_OK;
                }
            }
            return Next?.Exec(ref group, id, options, input, output) ?? (int)Microsoft.VisualStudio.OLE.Interop.Constants.OLECMDERR_E_NOTSUPPORTED;
        }

        public int QueryStatus(ref Guid group, uint count, Microsoft.VisualStudio.OLE.Interop.OLECMD[] commands, IntPtr text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Next?.QueryStatus(ref group, count, commands, text) ?? (int)Microsoft.VisualStudio.OLE.Interop.Constants.OLECMDERR_E_NOTSUPPORTED;
        }
    }

    [Export(typeof(ICommandHandler))]
    [Name("ClaudeSuggestionKeys")]
    [ContentType("code")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    // Before IntelliSense only when a suggestion is visible.
    [Order(Before = "default")]
    internal sealed class SuggestionKeys : ICommandHandler<TabKeyCommandArgs>, ICommandHandler<EscapeKeyCommandArgs>
    {
        public string DisplayName => DilanCodeVS.Core.Product.Name;

        public CommandState GetCommandState(TabKeyCommandArgs args) => CommandState.Unspecified;
        public CommandState GetCommandState(EscapeKeyCommandArgs args) => CommandState.Unspecified;

        public bool ExecuteCommand(TabKeyCommandArgs args, CommandExecutionContext executionContext)
        {
            if (!(args.TextView is IWpfTextView view)) return false;
            var suggestion = InlineSuggestion.For(view);
            if (!suggestion.IsVisible) return false;
            suggestion.Accept();
            return true;
        }

        public bool ExecuteCommand(EscapeKeyCommandArgs args, CommandExecutionContext executionContext)
        {
            if (!(args.TextView is IWpfTextView view)) return false;
            var suggestion = InlineSuggestion.For(view);
            if (!suggestion.IsVisible) return false;
            suggestion.Dismiss();
            return true;
        }
    }
}
