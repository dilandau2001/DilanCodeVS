using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Utilities;

namespace ClaudeCodeVS
{
    /// <summary>Enlace "Explain with Claude" en la información que aparece al pasar el ratón por un identificador.</summary>
    [Export(typeof(IAsyncQuickInfoSourceProvider))]
    [Name("ClaudeQuickInfo")]
    [ContentType("code")]
    [Order(After = "default")]
    internal sealed class QuickInfoExplainProvider : IAsyncQuickInfoSourceProvider
    {
        public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer textBuffer) => new Source(textBuffer);

        private sealed class Source : IAsyncQuickInfoSource
        {
            private readonly ITextBuffer _buffer;
            public Source(ITextBuffer buffer) => _buffer = buffer;

            public Task<QuickInfoItem> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
            {
                var snapshot = _buffer.CurrentSnapshot;
                var point = session.GetTriggerPoint(snapshot);
                if (point == null) return Task.FromResult<QuickInfoItem>(null);

                var line = point.Value.GetContainingLine();
                var text = line.GetText();
                int start = point.Value.Position - line.Start.Position, end = start;
                bool Part(char c) => char.IsLetterOrDigit(c) || c == '_';
                while (start > 0 && Part(text[start - 1])) start--;
                while (end < text.Length && Part(text[end])) end++;
                if (end - start < 2 || !(char.IsLetter(text[start]) || text[start] == '_')) return Task.FromResult<QuickInfoItem>(null);

                var word = text.Substring(start, end - start);
                var path = _buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) ? document.FilePath : "the active file";
                var prompt = $"Explain '{word}' as used at line {line.LineNumber + 1} of {path}:\n{text.Trim()}";

                var link = new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.Text, "Explain with Claude", () =>
                {
                    var package = ClaudeCodePackage.Instance;
                    package?.Run(() => package.AskAsync(prompt));
                }));
                var span = snapshot.CreateTrackingSpan(line.Start.Position + start, end - start, SpanTrackingMode.EdgeInclusive);
                return Task.FromResult(new QuickInfoItem(span, link));
            }

            public void Dispose() { }
        }
    }
}
