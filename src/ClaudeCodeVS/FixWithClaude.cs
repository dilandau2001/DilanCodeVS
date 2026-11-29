using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace ClaudeCodeVS
{
    /// <summary>Opción "Fix with Claude" en la bombilla de las líneas con errores o advertencias.</summary>
    [Export(typeof(ISuggestedActionsSourceProvider))]
    [Name("Claude: fix")]
    [ContentType("code")]
    internal sealed class FixWithClaudeProvider : ISuggestedActionsSourceProvider
    {
        [Import]
        internal IViewTagAggregatorFactoryService Aggregators = null;

        public ISuggestedActionsSource CreateSuggestedActionsSource(ITextView textView, ITextBuffer textBuffer) =>
            textView == null ? null : new Source(Aggregators.CreateTagAggregator<IErrorTag>(textView), textView);

        private sealed class Source : ISuggestedActionsSource
        {
            private readonly ITagAggregator<IErrorTag> _errors;
            private readonly ITextView _view;

            public Source(ITagAggregator<IErrorTag> errors, ITextView view)
            {
                _errors = errors;
                _view = view;
            }

            public event EventHandler<EventArgs> SuggestedActionsChanged { add { } remove { } }

            private bool HasProblem(SnapshotSpan range)
            {
                var line = range.Start.GetContainingLine();
                return _errors.GetTags(line.Extent).Any(t => t.Tag.ErrorType != PredefinedErrorTypeNames.Suggestion
                    && t.Tag.ErrorType != PredefinedErrorTypeNames.HintedSuggestion);
            }

            public Task<bool> HasSuggestedActionsAsync(ISuggestedActionCategorySet requestedActionCategories, SnapshotSpan range,
                CancellationToken cancellationToken) => Task.FromResult(HasProblem(range));

            public IEnumerable<SuggestedActionSet> GetSuggestedActions(ISuggestedActionCategorySet requestedActionCategories,
                SnapshotSpan range, CancellationToken cancellationToken)
            {
                if (!HasProblem(range)) yield break;
                var line = range.Start.GetContainingLine();
                var number = line.LineNumber;
                var path = _view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document)
                    ? document.FilePath : "the active file";
                var explain = $"Explain the error or warning at line {number + 1} of {path} and how to fix it, without changing anything:\n{line.GetText().Trim()}";
                yield return new SuggestedActionSet(PredefinedSuggestedActionCategoryNames.Any, new ISuggestedAction[]
                {
                    new ClaudeAction("Fix with Claude", () =>
                    {
                        var package = ClaudeCodePackage.Instance;
                        if (package != null && _view is IWpfTextView view) package.Run(() => QuickFix.FixAsync(package, view, number, null));
                    }),
                    new ClaudeAction("Explain with Claude", () =>
                    {
                        var package = ClaudeCodePackage.Instance;
                        package?.Run(() => package.AskAsync(explain));
                    }),
                }, null, SuggestedActionSetPriority.Medium);
            }

            public bool TryGetTelemetryId(out Guid telemetryId)
            {
                telemetryId = Guid.Empty;
                return false;
            }

            public void Dispose() => _errors.Dispose();
        }

        private sealed class ClaudeAction : ISuggestedAction
        {
            private readonly Action _invoke;

            public ClaudeAction(string text, Action invoke)
            {
                DisplayText = text;
                _invoke = invoke;
            }

            public string DisplayText { get; }
            public string IconAutomationText => null;
            public string InputGestureText => null;
            public ImageMoniker IconMoniker => default;
            public bool HasActionSets => false;
            public bool HasPreview => false;

            public Task<IEnumerable<SuggestedActionSet>> GetActionSetsAsync(CancellationToken cancellationToken) =>
                Task.FromResult(Enumerable.Empty<SuggestedActionSet>());

            public Task<object> GetPreviewAsync(CancellationToken cancellationToken) => Task.FromResult<object>(null);

            public void Invoke(CancellationToken cancellationToken) => _invoke();

            public bool TryGetTelemetryId(out Guid telemetryId)
            {
                telemetryId = Guid.Empty;
                return false;
            }

            public void Dispose() { }
        }
    }
}
