using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Act = DilanCodeVS.Core.Prompts.DilanAction;

namespace DilanCodeVS
{
    /// <summary>
    /// "Dilan" in the light bulb (Ctrl+.) on any code: on the member or type at the caret (C#, VB) or on the selection
    /// (any language), with explain, edit, document, tests, simplify, review, names and add to chat.
    /// </summary>
    [Export(typeof(ISuggestedActionsSourceProvider))]
    [Name("Dilan: code actions")]
    [ContentType("code")]
    internal sealed class DilanCodeActionsProvider : ISuggestedActionsSourceProvider
    {
        public ISuggestedActionsSource CreateSuggestedActionsSource(ITextView textView, ITextBuffer textBuffer) =>
            textView is IWpfTextView view ? new Source(view) : null;

        /// <summary>What the actions are about: lines start..end (0-based) of a file, described for the menu and the prompt.</summary>
        internal sealed class Target
        {
            public string Path { get; set; }
            public int StartLine { get; set; }
            public int EndLine { get; set; }
            /// <summary>For the menu: "Main", "class Program" or "selection".</summary>
            public string Label { get; set; }
            /// <summary>For the prompt: "the method Main (lines 10-20 of C:\...\Program.cs)".</summary>
            public string Description { get; set; }
            public Span Span { get; set; }
            /// <summary>The full name of the test method or test class, if it is one.</summary>
            public string Test { get; set; }
        }

        private sealed class Source : ISuggestedActionsSource
        {
            private readonly IWpfTextView _view;
            private (int version, int start, int end, Target target) _cache;

            public Source(IWpfTextView view) => _view = view;

            public event EventHandler<EventArgs> SuggestedActionsChanged { add { } remove { } }

            private string FilePath =>
                _view.TextDataModel.DocumentBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document) ? document.FilePath : null;

            public async Task<bool> HasSuggestedActionsAsync(ISuggestedActionCategorySet requestedActionCategories, SnapshotSpan range, CancellationToken cancellationToken)
            {
                if (DilanCodePackage.Instance == null || FilePath == null) return false;
                var target = await FindTargetAsync(range, cancellationToken).ConfigureAwait(false);
                _cache = (range.Snapshot.Version.VersionNumber, range.Start.Position, range.End.Position, target);
                return target != null;
            }

            public IEnumerable<SuggestedActionSet> GetSuggestedActions(ISuggestedActionCategorySet requestedActionCategories, SnapshotSpan range, CancellationToken cancellationToken)
            {
                var cached = _cache;
                var target = cached.version == range.Snapshot.Version.VersionNumber && cached.start == range.Start.Position && cached.end == range.End.Position
                    ? cached.target
                    : ThreadHelper.JoinableTaskFactory.Run(() => FindTargetAsync(range, cancellationToken));
                if (target == null) return Enumerable.Empty<SuggestedActionSet>();
                var menu = new DilanAction("Dilan: " + target.Label, null, Actions(target));
                return new[] { new SuggestedActionSet(PredefinedSuggestedActionCategoryNames.Refactoring, new ISuggestedAction[] { menu }, null, SuggestedActionSetPriority.Low) };
            }

            private IEnumerable<ISuggestedAction> Actions(Target target)
            {
                var about = target.Description;
                void Ask(string prompt)
                {
                    var package = DilanCodePackage.Instance;
                    package?.Run(() => package.AskAsync(prompt));
                }
                if (target.Test != null)
                {
                    // One test: find out why it fails (running and debugging it, without changing anything), or fix it.
                    var test = $"{target.Test} ({about})";
                    foreach (var action in new[] { Act.InvestigateTest, Act.FixTest })
                        yield return new DilanAction(action.Name, () => Ask(action.Prompt(test)));
                }
                yield return new DilanAction(Act.Explain.Name, () => Ask(Act.Explain.Prompt(about)));
                yield return new DilanAction("Edit with Instructions…", () =>
                {
                    // Inline chat works on the selection: select the target first.
                    var snapshot = _view.TextSnapshot;
                    if (target.Span.End <= snapshot.Length)
                        _view.Selection.Select(new SnapshotSpan(snapshot, target.Span), false);
                    var package = DilanCodePackage.Instance;
                    package?.Run(() => InlineChat.RunAsync(package));
                });
                foreach (var action in new[] { Act.Document, Act.WriteTests, Act.Simplify, Act.FindBugs, Act.FindAndFixBugs, Act.BetterNames })
                {
                    if (action == Act.WriteTests)
                    {
                        // Starting from the lines of it that no test runs (Dilan measures them first).
                        var scope = new DilanCodeVS.Core.Prompts.UncoveredCode.Scope { File = target.Path, FirstLine = target.StartLine + 1, LastLine = target.EndLine + 1, About = about };
                        yield return new DilanAction(action.Name, () =>
                        {
                            var package = DilanCodePackage.Instance;
                            package?.Run(() => package.WriteTestsAsync(new List<DilanCodeVS.Core.Prompts.UncoveredCode.Scope> { scope }, about));
                        });
                        continue;
                    }
                    yield return new DilanAction(action.Name, () => Ask(action.Prompt(about)));
                }
                yield return new DilanAction("Add to Chat", () =>
                {
                    var package = DilanCodePackage.Instance;
                    package?.Run(() => package.MentionAsync(target.Path, target.StartLine, target.EndLine));
                });
            }

            /// <summary>The selection, or else the member or type declared around the caret (Roslyn languages).</summary>
            private async Task<Target> FindTargetAsync(SnapshotSpan range, CancellationToken ct)
            {
                var path = FilePath;
                if (path == null) return null;
                var snapshot = range.Snapshot;
                var selection = _view.Selection.StreamSelectionSpan.SnapshotSpan;
                if (!selection.IsEmpty && selection.Snapshot == snapshot && selection.Length > 1)
                {
                    var first = selection.Start.GetContainingLine().LineNumber;
                    var endPoint = selection.End;
                    var last = endPoint.GetContainingLine();
                    var lastNumber = endPoint == last.Start && last.LineNumber > first ? last.LineNumber - 1 : last.LineNumber;
                    return new Target
                    {
                        Path = path, StartLine = first, EndLine = lastNumber, Label = "selection", Span = selection.Span,
                        Description = $"the selected code (lines {first + 1}-{lastNumber + 1} of {path})",
                    };
                }

                var document = snapshot.GetOpenDocumentInCurrentContextWithChanges();
                if (document == null) return null;
                SemanticModel model;
                try { model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }
                if (model == null) return null;
                var root = await model.SyntaxTree.GetRootAsync(ct).ConfigureAwait(false);
                var position = Math.Min(range.Start.Position, Math.Max(0, root.FullSpan.End - 1));
                var token = root.FindToken(position);
                // Only on code, not on blank lines or comments far from a declaration.
                if (!token.Span.IntersectsWith(position) && !token.Span.IntersectsWith(Math.Max(0, position - 1))) return null;
                foreach (var node in token.Parent?.AncestorsAndSelf() ?? Enumerable.Empty<SyntaxNode>())
                {
                    ISymbol symbol;
                    try { symbol = model.GetDeclaredSymbol(node, ct); }
                    catch (ArgumentException) { continue; }
                    if (symbol == null || symbol.IsImplicitlyDeclared) continue;
                    var kind = Kind(symbol);
                    if (kind == null) continue;
                    var lines = node.SyntaxTree.GetLineSpan(node.Span, ct);
                    var name = symbol.Name == ".ctor" ? symbol.ContainingType?.Name : symbol.Name;
                    return new Target
                    {
                        Path = path,
                        StartLine = lines.StartLinePosition.Line,
                        EndLine = lines.EndLinePosition.Line,
                        Label = (symbol is INamedTypeSymbol ? kind + " " : "") + name,
                        Description = $"the {kind} {symbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)} " +
                                      $"(lines {lines.StartLinePosition.Line + 1}-{lines.EndLinePosition.Line + 1} of {path})",
                        Span = new Span(node.Span.Start, node.Span.Length),
                        Test = TestName(symbol),
                    };
                }
                return null;
            }

            private static readonly string[] TestAttributes =
                { "FactAttribute", "TheoryAttribute", "TestAttribute", "TestCaseAttribute", "TestCaseSourceAttribute", "TestMethodAttribute", "DataTestMethodAttribute" };

            /// <summary>"Namespace.Class.Method" of a test method (xUnit, NUnit, MSTest), or of a test class; otherwise null.</summary>
            private static string TestName(ISymbol symbol)
            {
                bool IsTest(IMethodSymbol method) => method.GetAttributes().Any(a => TestAttributes.Contains(a.AttributeClass?.Name));
                if (symbol is IMethodSymbol test && IsTest(test)) return test.ContainingType.ToDisplayString() + "." + test.Name;
                if (symbol is INamedTypeSymbol type && type.GetMembers().OfType<IMethodSymbol>().Any(IsTest)) return type.ToDisplayString();
                return null;
            }

            private static string Kind(ISymbol symbol)
            {
                switch (symbol)
                {
                    case IMethodSymbol method when method.MethodKind == MethodKind.Constructor: return "constructor";
                    case IMethodSymbol method when method.MethodKind == MethodKind.Ordinary || method.MethodKind == MethodKind.UserDefinedOperator
                                                   || method.MethodKind == MethodKind.LocalFunction || method.MethodKind == MethodKind.Conversion: return "method";
                    case IPropertySymbol _: return "property";
                    case IEventSymbol _: return "event";
                    case INamedTypeSymbol type:
                        switch (type.TypeKind)
                        {
                            case TypeKind.Interface: return "interface";
                            case TypeKind.Struct: return type.IsRecord ? "record struct" : "struct";
                            case TypeKind.Enum: return "enum";
                            case TypeKind.Delegate: return "delegate";
                            default: return type.IsRecord ? "record" : "class";
                        }
                    default: return null;
                }
            }

            public bool TryGetTelemetryId(out Guid telemetryId)
            {
                telemetryId = Guid.Empty;
                return false;
            }

            public void Dispose() { }
        }

        private sealed class DilanAction : ISuggestedAction
        {
            private readonly Action _invoke;
            private readonly IEnumerable<ISuggestedAction> _children;

            public DilanAction(string text, Action invoke, IEnumerable<ISuggestedAction> children = null)
            {
                DisplayText = text;
                _invoke = invoke;
                _children = children;
            }

            public string DisplayText { get; }
            public string IconAutomationText => null;
            public string InputGestureText => null;
            public ImageMoniker IconMoniker => default;
            public bool HasActionSets => _children != null;
            public bool HasPreview => false;

            public Task<IEnumerable<SuggestedActionSet>> GetActionSetsAsync(CancellationToken cancellationToken) =>
                Task.FromResult(_children == null ? Enumerable.Empty<SuggestedActionSet>()
                    : new[] { new SuggestedActionSet(PredefinedSuggestedActionCategoryNames.Refactoring, _children.ToList()) });

            public Task<object> GetPreviewAsync(CancellationToken cancellationToken) => Task.FromResult<object>(null);

            public void Invoke(CancellationToken cancellationToken) => _invoke?.Invoke();

            public bool TryGetTelemetryId(out Guid telemetryId)
            {
                telemetryId = Guid.Empty;
                return false;
            }

            public void Dispose() { }
        }
    }
}
