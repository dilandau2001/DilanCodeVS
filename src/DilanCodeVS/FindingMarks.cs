using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace DilanCodeVS
{
    /// <summary>A finding of a review (reportFindings), to mark it on its line.</summary>
    internal sealed class Finding
    {
        public string File { get; set; }
        public int Line { get; set; }
        public string Severity { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// The findings of the last review, underlined on their lines in the editor with the message as tooltip (the Error List
    /// shows them too). The marks follow the line while the user edits it; the next review replaces them.
    /// </summary>
    internal static class FindingMarks
    {
        private static Dictionary<string, List<Finding>> s_byFile = new Dictionary<string, List<Finding>>(StringComparer.OrdinalIgnoreCase);
        public static event Action Changed;

        public static void Set(IEnumerable<Finding> findings)
        {
            s_byFile = findings.Where(f => !string.IsNullOrEmpty(f.File))
                .GroupBy(f => Normalize(f.File), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            Changed?.Invoke();
        }

        public static List<Finding> Of(string path) =>
            path != null && s_byFile.TryGetValue(Normalize(path), out var list) ? list : null;

        private static string Normalize(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return path; }
        }
    }

    [Export(typeof(ITaggerProvider))]
    [ContentType("text")]
    [TagType(typeof(IErrorTag))]
    internal sealed class FindingTaggerProvider : ITaggerProvider
    {
        [Import] internal ITextDocumentFactoryService Documents = null;

        public ITagger<T> CreateTagger<T>(ITextBuffer buffer) where T : ITag =>
            buffer.Properties.GetOrCreateSingletonProperty(() => new FindingTagger(buffer, Documents)) as ITagger<T>;
    }

    internal sealed class FindingTagger : ITagger<IErrorTag>
    {
        private readonly ITextBuffer _buffer;
        private readonly ITextDocumentFactoryService _documents;
        private List<(ITrackingSpan Span, ErrorTag Tag)> _marks = new List<(ITrackingSpan, ErrorTag)>();

        public FindingTagger(ITextBuffer buffer, ITextDocumentFactoryService documents)
        {
            _buffer = buffer;
            _documents = documents;
            FindingMarks.Changed += Refresh;
            Refresh();
        }

        public event EventHandler<SnapshotSpanEventArgs> TagsChanged;

        /// <summary>The marks of this file, made on the text as it is now, so they move with the edits.</summary>
        private void Refresh()
        {
            var path = _documents.TryGetTextDocument(_buffer, out var document) ? document.FilePath : null;
            var snapshot = _buffer.CurrentSnapshot;
            var marks = new List<(ITrackingSpan, ErrorTag)>();
            foreach (var finding in FindingMarks.Of(path) ?? new List<Finding>())
            {
                if (finding.Line < 1 || finding.Line > snapshot.LineCount) continue;
                var line = snapshot.GetLineFromLineNumber(finding.Line - 1);
                var text = line.GetText();
                var start = line.Start + (text.Length - text.TrimStart().Length);
                var span = new SnapshotSpan(start, line.End);
                if (span.IsEmpty) span = new SnapshotSpan(line.Start, line.EndIncludingLineBreak);
                var type = finding.Severity == "error" ? PredefinedErrorTypeNames.SyntaxError
                    : finding.Severity == "info" ? PredefinedErrorTypeNames.HintedSuggestion : PredefinedErrorTypeNames.Warning;
                marks.Add((snapshot.CreateTrackingSpan(span, SpanTrackingMode.EdgeExclusive), new ErrorTag(type, "Dilan: " + finding.Message)));
            }
            if (marks.Count == 0 && _marks.Count == 0) return;
            _marks = marks;
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
        }

        public IEnumerable<ITagSpan<IErrorTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            if (_marks.Count == 0 || spans.Count == 0) yield break;
            var snapshot = spans[0].Snapshot;
            foreach (var (tracking, tag) in _marks)
            {
                var span = tracking.GetSpan(snapshot);
                if (spans.IntersectsWith(new NormalizedSnapshotSpanCollection(span))) yield return new TagSpan<IErrorTag>(span, tag);
            }
        }
    }
}
