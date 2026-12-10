using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Span = Microsoft.VisualStudio.Text.Span;

namespace DilanCodeVS
{
    /// <summary>
    /// Links in the information shown when hovering code: "Fix with Dilan" and "Explain with Dilan" on an error,
    /// warning or suggestion (a code smell), otherwise "Explain with Dilan" for the identifier.
    /// </summary>
    [Export(typeof(IAsyncQuickInfoSourceProvider))]
    [Name("ClaudeQuickInfo")]
    [ContentType("code")]
    [Order(After = "default")]
    internal sealed class QuickInfoExplainProvider : IAsyncQuickInfoSourceProvider
    {
        [Import]
        internal IBufferTagAggregatorFactoryService Aggregators = null;

        // Roslyn and the analyzers draw their squiggles with view taggers: a buffer aggregator does not see them.
        [Import]
        internal IViewTagAggregatorFactoryService ViewAggregators = null;

        public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer textBuffer) =>
            new Source(textBuffer, Aggregators.CreateTagAggregator<IErrorTag>(textBuffer), ViewAggregators);

        private sealed class Source : IAsyncQuickInfoSource
        {
            private readonly ITextBuffer _buffer;
            private readonly ITagAggregator<IErrorTag> _errors;
            private readonly IViewTagAggregatorFactoryService _viewAggregators;
            private readonly Dictionary<ITextView, ITagAggregator<IErrorTag>> _viewErrors = new Dictionary<ITextView, ITagAggregator<IErrorTag>>();

            public Source(ITextBuffer buffer, ITagAggregator<IErrorTag> errors, IViewTagAggregatorFactoryService viewAggregators)
            {
                _buffer = buffer;
                _errors = errors;
                _viewAggregators = viewAggregators;
            }

            private static ClassifiedTextRun Link(string text, Action action) =>
                new ClassifiedTextRun(PredefinedClassificationTypeNames.Text, text, action);

            private static ClassifiedTextRun Space() => new ClassifiedTextRun(PredefinedClassificationTypeNames.Text, "   ");

            public async Task<QuickInfoItem> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
            {
                var snapshot = _buffer.CurrentSnapshot;
                var point = session.GetTriggerPoint(snapshot);
                if (point == null) return null;
                var line = point.Value.GetContainingLine();
                var path = _buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) ? document.FilePath : null;
                var where = path ?? "the active file";

                var text = line.GetText();
                int start = point.Value.Position - line.Start.Position, end = start;
                bool Part(char c) => char.IsLetterOrDigit(c) || c == '_';
                while (start > 0 && start <= text.Length && Part(text[start - 1])) start--;
                while (end < text.Length && Part(text[end])) end++;

                // On an error or warning: fix and explain it. The squiggle, or else what the compiler and the Error List say of that place.
                var problem = ProblemAt(point.Value, session.TextView);
                if (!problem.span.HasValue || problem.message == null)
                {
                    var found = await ProblemsAtAsync(path, snapshot, point.Value, start, end, cancellationToken);
                    if (found.Count > 0)
                    {
                        problem.message = string.Join("; ", found.Select(f => f.message));
                        if (!problem.span.HasValue) problem.span = found[0].span;
                    }
                }
                // The agent knows where the mouse is (the <ide_state> block).
                IdeHover.Record(_buffer, point.Value, problem.message);

                if (problem.span.HasValue)
                {
                    var number = line.LineNumber;
                    var message = problem.message;
                    var view = session.TextView as IWpfTextView;
                    var explain = DilanCodeVS.Core.Prompts.DilanAction.ExplainProblem(where, number + 1, text, message);
                    var links = new ClassifiedTextElement(
                        Link("Fix with Dilan", () =>
                        {
                            var package = DilanCodePackage.Instance;
                            if (package != null && view != null) package.Run(() => QuickFix.FixAsync(package, view, number, message));
                        }),
                        Space(),
                        Link("Explain with Dilan", () =>
                        {
                            var package = DilanCodePackage.Instance;
                            package?.Run(() => package.AskAsync(explain));
                        }));
                    var problemSpan = snapshot.CreateTrackingSpan(problem.span.Value, SpanTrackingMode.EdgeInclusive);
                    return new QuickInfoItem(problemSpan, links);
                }

                // On an identifier: explain it.
                if (end - start < 2 || !(char.IsLetter(text[start]) || text[start] == '_')) return null;
                var word = text.Substring(start, end - start);
                var prompt = $"Explain '{word}' as used at line {line.LineNumber + 1} of {where}:\n{text.Trim()}";
                var link = new ClassifiedTextElement(Link("Explain with Dilan", () =>
                {
                    var package = DilanCodePackage.Instance;
                    package?.Run(() => package.AskAsync(prompt));
                }));
                var span = snapshot.CreateTrackingSpan(line.Start.Position + start, end - start, SpanTrackingMode.EdgeInclusive);
                return new QuickInfoItem(span, link);
            }

            /// <summary>
            /// The squiggle under the point and its message, if any: an error or warning first, else a suggestion (the dotted
            /// code smells of the analyzers).
            /// </summary>
            private (Span? span, string message) ProblemAt(SnapshotPoint point, ITextView view)
            {
                var around = new SnapshotSpan(point.Snapshot, point.Position, point.Position < point.Snapshot.Length ? 1 : 0);
                var aggregators = new List<ITagAggregator<IErrorTag>>();
                try
                {
                    if (view != null && !view.IsClosed)
                    {
                        lock (_viewErrors)
                        {
                            if (!_viewErrors.TryGetValue(view, out var aggregator))
                            {
                                _viewErrors[view] = aggregator = _viewAggregators.CreateTagAggregator<IErrorTag>(view);
                                view.Closed += (s, e) =>
                                {
                                    lock (_viewErrors)
                                    {
                                        if (_viewErrors.TryGetValue(view, out var closed)) closed.Dispose();
                                        _viewErrors.Remove(view);
                                    }
                                };
                            }
                            aggregators.Add(aggregator);
                        }
                    }
                }
                catch (Exception) { /* the buffer aggregator below */ }
                aggregators.Add(_errors);

                (Span? span, string message) best = (null, null), suggestion = (null, null);
                foreach (var aggregator in aggregators)
                {
                    IEnumerable<IMappingTagSpan<IErrorTag>> tags;
                    try { tags = aggregator.GetTags(around).ToList(); }
                    catch (Exception) { continue; }
                    foreach (var tag in tags)
                    {
                        var type = tag.Tag.ErrorType;
                        var weak = type == PredefinedErrorTypeNames.Suggestion || type == PredefinedErrorTypeNames.HintedSuggestion;
                        var spans = tag.Span.GetSpans(point.Snapshot);
                        if (spans.Count == 0) continue;
                        var message = Text(tag.Tag.ToolTipContent);
                        if (weak)
                        {
                            if (!suggestion.span.HasValue || (suggestion.message == null && message != null)) suggestion = (spans[0].Span, message);
                            continue;
                        }
                        if (message != null) return (spans[0].Span, message);
                        if (!best.span.HasValue) best = (spans[0].Span, null);
                    }
                }
                return best.span.HasValue ? best : suggestion;
            }

            /// <summary>
            /// The compiler diagnostics (Roslyn) and the Error List entries (analyzers too) at the hovered word, when
            /// the squiggle itself is not available or has no text.
            /// </summary>
            private static async Task<List<(Span span, string message)>> ProblemsAtAsync(string path, ITextSnapshot snapshot, SnapshotPoint point, int start, int end,
                CancellationToken ct)
            {
                var found = new List<(Span, string)>();
                var line = point.GetContainingLine();
                try
                {
                    var document = snapshot.GetOpenDocumentInCurrentContextWithChanges();
                    var model = document == null ? null : await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model != null)
                        foreach (var diagnostic in model.GetDiagnostics(new TextSpan(line.Start.Position, line.Length), ct))
                        {
                            // Info too: the suggestions (code smells) can be fixed as well; hidden ones have no squiggle.
                            if (diagnostic.Severity < DiagnosticSeverity.Info || !diagnostic.Location.IsInSource) continue;
                            var span = diagnostic.Location.SourceSpan;
                            if (point.Position < span.Start || point.Position > span.End) continue;
                            found.Add((new Span(span.Start, Math.Max(1, span.Length)), diagnostic.Id + ": " + diagnostic.GetMessage()));
                        }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { }
                if (found.Count > 0 || path == null) return found;

                // Analyzer warnings (CA, IDE, third party) are only in the Error List: the entries of this line whose column is in the word.
                try
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
                    var items = dte?.ToolWindows.ErrorList.ErrorItems;
                    for (var i = 1; items != null && i <= Math.Min(items.Count, 500); i++)
                    {
                        var item = items.Item(i);
                        if (item.Line - 1 != line.LineNumber || !string.Equals(item.FileName, path, StringComparison.OrdinalIgnoreCase)) continue;
                        var column = item.Column - 1;
                        var inWord = column >= start && column <= Math.Max(start, end);
                        var wordLength = Math.Max(1, end - start);
                        if (!inWord && found.Count > 0) continue;
                        // A message (a suggestion) only where its column is: it must not take every hover of its line.
                        if (!inWord && item.ErrorLevel == vsBuildErrorLevel.vsBuildErrorLevelLow) continue;
                        // Without a column in the word the whole line is a fair guess when the mouse is on it.
                        found.Add((inWord ? new Span(line.Start.Position + start, wordLength) : new Span(line.Start.Position, Math.Max(1, line.Length)), item.Description));
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { }
                return found.Take(3).ToList();
            }

            /// <summary>The plain text of a tooltip (a string or classified/container elements), shortened.</summary>
            private static string Text(object content)
            {
                var parts = new List<string>();
                void Walk(object item)
                {
                    switch (item)
                    {
                        case null: return;
                        case string s: parts.Add(s); return;
                        case ClassifiedTextElement classified: parts.Add(string.Concat(classified.Runs.Select(r => r.Text))); return;
                        case ContainerElement container: foreach (var element in container.Elements) Walk(element); return;
                        case ClassifiedTextRun run: parts.Add(run.Text); return;
                    }
                }
                Walk(content);
                var text = string.Join(" ", parts).Trim();
                if (text.Length == 0) return null;
                return text.Length > 300 ? text.Substring(0, 300) + "..." : text;
            }

            public void Dispose()
            {
                _errors.Dispose();
                lock (_viewErrors)
                {
                    foreach (var aggregator in _viewErrors.Values) aggregator.Dispose();
                    _viewErrors.Clear();
                }
            }
        }
    }
}
