using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace DilanCodeVS
{
    /// <summary>
    /// Links in the information shown when hovering code: "Fix with Dilan" and "Explain with Dilan" on an error or
    /// warning (its squiggle), otherwise "Explain with Dilan" for the identifier.
    /// </summary>
    [Export(typeof(IAsyncQuickInfoSourceProvider))]
    [Name("ClaudeQuickInfo")]
    [ContentType("code")]
    [Order(After = "default")]
    internal sealed class QuickInfoExplainProvider : IAsyncQuickInfoSourceProvider
    {
        [Import]
        internal IBufferTagAggregatorFactoryService Aggregators = null;

        public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer textBuffer) =>
            new Source(textBuffer, Aggregators.CreateTagAggregator<IErrorTag>(textBuffer));

        private sealed class Source : IAsyncQuickInfoSource
        {
            private readonly ITextBuffer _buffer;
            private readonly ITagAggregator<IErrorTag> _errors;

            public Source(ITextBuffer buffer, ITagAggregator<IErrorTag> errors)
            {
                _buffer = buffer;
                _errors = errors;
            }

            private static ClassifiedTextRun Link(string text, System.Action action) =>
                new ClassifiedTextRun(PredefinedClassificationTypeNames.Text, text, action);

            public Task<QuickInfoItem> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
            {
                var snapshot = _buffer.CurrentSnapshot;
                var point = session.GetTriggerPoint(snapshot);
                if (point == null) return Task.FromResult<QuickInfoItem>(null);
                var line = point.Value.GetContainingLine();
                var path = _buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) ? document.FilePath : "the active file";

                // On an error or warning: fix and explain it.
                var problem = ProblemAt(point.Value);
                // The agent knows where the mouse is (the <ide_state> block).
                IdeHover.Record(_buffer, point.Value, problem.message);
                if (problem.span.HasValue)
                {
                    var number = line.LineNumber;
                    var message = problem.message;
                    var view = session.TextView as IWpfTextView;
                    var explain = $"Explain the {(message == null ? "error or warning" : "problem \"" + message + "\"")} at line {number + 1} of {path} and how to fix it, without changing anything:\n{line.GetText().Trim()}";
                    var links = new ClassifiedTextElement(
                        Link("Fix with Dilan", () =>
                        {
                            var package = DilanCodePackage.Instance;
                            if (package != null && view != null) package.Run(() => QuickFix.FixAsync(package, view, number, message));
                        }),
                        new ClassifiedTextRun(PredefinedClassificationTypeNames.Text, "   "),
                        Link("Explain with Dilan", () =>
                        {
                            var package = DilanCodePackage.Instance;
                            package?.Run(() => package.AskAsync(explain));
                        }));
                    var problemSpan = snapshot.CreateTrackingSpan(problem.span.Value, SpanTrackingMode.EdgeInclusive);
                    return Task.FromResult(new QuickInfoItem(problemSpan, links));
                }

                // On an identifier: explain it.
                var text = line.GetText();
                int start = point.Value.Position - line.Start.Position, end = start;
                bool Part(char c) => char.IsLetterOrDigit(c) || c == '_';
                while (start > 0 && Part(text[start - 1])) start--;
                while (end < text.Length && Part(text[end])) end++;
                if (end - start < 2 || !(char.IsLetter(text[start]) || text[start] == '_')) return Task.FromResult<QuickInfoItem>(null);

                var word = text.Substring(start, end - start);
                var prompt = $"Explain '{word}' as used at line {line.LineNumber + 1} of {path}:\n{text.Trim()}";
                var link = new ClassifiedTextElement(Link("Explain with Dilan", () =>
                {
                    var package = DilanCodePackage.Instance;
                    package?.Run(() => package.AskAsync(prompt));
                }));
                var span = snapshot.CreateTrackingSpan(line.Start.Position + start, end - start, SpanTrackingMode.EdgeInclusive);
                return Task.FromResult(new QuickInfoItem(span, link));
            }

            /// <summary>The error or warning squiggle under the point (not suggestions) and its message, if any.</summary>
            private (Span? span, string message) ProblemAt(SnapshotPoint point)
            {
                var around = new SnapshotSpan(point.Snapshot, point.Position, point.Position < point.Snapshot.Length ? 1 : 0);
                foreach (var tag in _errors.GetTags(around))
                {
                    var type = tag.Tag.ErrorType;
                    if (type == PredefinedErrorTypeNames.Suggestion || type == PredefinedErrorTypeNames.HintedSuggestion) continue;
                    var spans = tag.Span.GetSpans(point.Snapshot);
                    if (spans.Count == 0) continue;
                    return (spans[0].Span, Text(tag.Tag.ToolTipContent));
                }
                return (null, null);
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

            public void Dispose() => _errors.Dispose();
        }
    }
}
