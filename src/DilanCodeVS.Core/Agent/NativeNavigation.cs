using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Find All References (Shift+F12) and Go To Implementation (Ctrl+F12) for C and C++, which Roslyn does not see: the
    /// solution's sources are searched for the name as code (comments and strings left out), and each hit says what it is
    /// (a call, a definition, a declaration) and the function it is in, as the results of Visual Studio do. One call gives
    /// what a model otherwise looks for with many Grep and Read calls.
    /// </summary>
    public static class NativeNavigation
    {
        public sealed class Hit
        {
            public string File { get; set; }
            public int Line { get; set; }
            public string Text { get; set; }
            /// <summary>call, definition, declaration, override, derived class or reference.</summary>
            public string Kind { get; set; }
            /// <summary>The function the hit is in, if any.</summary>
            public string In { get; set; }
            /// <summary>The class, struct or namespace the hit is in, if any.</summary>
            public string Container { get; set; }
        }

        private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "if", "for", "while", "switch", "catch", "return", "sizeof", "decltype", "alignof", "static_assert", "do", "else",
            "new", "delete", "throw", "case", "typeid", "noexcept", "requires", "co_await", "co_return", "co_yield", "defined",
        };

        private static readonly Regex FunctionHead = new Regex(
            @"(?<name>~?[A-Za-z_]\w*(?:\s*<[^<>()]*>)?(?:\s*::\s*~?[A-Za-z_]\w*(?:\s*<[^<>()]*>)?)*|operator\s*[^\s(]+)\s*\((?<args>[^;{}]*)\)\s*(?:const|noexcept(?:\([^)]*\))?|override|final|volatile|&|&&|\s|->[^{;]*|:[^;{]*)*$",
            RegexOptions.Compiled);
        private static readonly Regex ContainerHead = new Regex(@"\b(?<kind>namespace|class|struct|union|enum(?:\s+class)?)\s+(?<name>[A-Za-z_][\w:]*)?[^;{]*$", RegexOptions.Compiled);
        private static readonly Regex Derived = new Regex(@"\b(?:class|struct)\s+(?<name>[A-Za-z_]\w*)[^;{]*?:\s*(?<bases>[^;{]+)", RegexOptions.Compiled);

        /// <summary>The files of these that are C or C++ sources and headers.</summary>
        public static IEnumerable<string> NativeFiles(IEnumerable<string> files) =>
            (files ?? Enumerable.Empty<string>()).Where(f => SolutionIndex.NativeExtensions.Contains(Path.GetExtension(f) ?? ""));

        /// <summary>"Type::name" or "Type.name" as (name, type).</summary>
        public static (string Name, string Type) Split(string symbol, string containingType)
        {
            symbol = (symbol ?? "").Trim();
            var cut = Math.Max(symbol.LastIndexOf("::", StringComparison.Ordinal), symbol.LastIndexOf('.'));
            if (cut < 0) return (symbol, string.IsNullOrWhiteSpace(containingType) ? null : containingType.Trim());
            var separator = symbol[cut] == '.' ? 1 : 2;
            var type = symbol.Substring(0, cut);
            type = type.Contains("::") ? type.Substring(type.LastIndexOf("::", StringComparison.Ordinal) + 2) : type;
            return (symbol.Substring(cut + separator), string.IsNullOrWhiteSpace(containingType) ? type : containingType.Trim());
        }

        /// <summary>Every use of the name in the files, definitions first, then by file and line.</summary>
        public static List<Hit> References(IEnumerable<string> files, string symbol, string containingType, int max = 150, CancellationToken ct = default)
        {
            var (name, type) = Split(symbol, containingType);
            if (name.Length == 0) return new List<Hit>();
            var word = new Regex(@"(?<![\w~])" + Regex.Escape(name) + @"\b", RegexOptions.Compiled);
            var hits = new List<Hit>();
            foreach (var file in NativeFiles(files))
            {
                ct.ThrowIfCancellationRequested();
                var lines = ReadLines(file);
                if (lines == null || !lines.Any(l => l.IndexOf(name, StringComparison.Ordinal) >= 0)) continue;
                var outline = new Outline(lines);
                for (var i = 0; i < lines.Length; i++)
                {
                    foreach (Match m in word.Matches(outline.Code[i]))
                    {
                        var qualifier = Qualifier(outline.Code[i], m.Index);
                        if (type != null && qualifier != null && !SameType(qualifier, type)) continue;
                        hits.Add(new Hit
                        {
                            File = file,
                            Line = i + 1,
                            Text = lines[i].Trim(),
                            Kind = KindOf(outline, i, m.Index + m.Length),
                            In = outline.FunctionAt(i),
                            Container = outline.ContainerAt(i),
                        });
                        break;
                    }
                }
            }
            return hits.OrderBy(h => h.Kind == "definition" ? 0 : h.Kind == "declaration" ? 1 : 2).ThenBy(h => h.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Line).Take(max).ToList();
        }

        /// <summary>
        /// The bodies of a function (its definitions, out of the class or inline, and the overrides in other classes), or
        /// the classes derived from a class.
        /// </summary>
        public static List<Hit> Implementations(IEnumerable<string> files, string symbol, string containingType, int max = 60, CancellationToken ct = default)
        {
            var (name, type) = Split(symbol, containingType);
            var list = NativeFiles(files).ToList();
            var result = new List<Hit>();
            // A class: the classes derived from it.
            var baseClass = new Regex(@"(?:^|,)\s*(?:(?:public|protected|private|virtual)\s+)*(?:[\w:]+::)?" + Regex.Escape(name) + @"\s*(?:<[^>]*>)?\s*(?:,|$)", RegexOptions.Compiled);
            foreach (var file in list)
            {
                ct.ThrowIfCancellationRequested();
                var lines = ReadLines(file);
                if (lines == null || !lines.Any(l => l.IndexOf(name, StringComparison.Ordinal) >= 0)) continue;
                var outline = new Outline(lines);
                for (var i = 0; i < lines.Length; i++)
                {
                    var code = outline.Code[i];
                    var derived = Derived.Match(code);
                    if (type == null && derived.Success && baseClass.IsMatch(derived.Groups["bases"].Value.Trim()))
                        result.Add(new Hit { File = file, Line = i + 1, Text = lines[i].Trim(), Kind = "derived class", Container = outline.ContainerAt(i) });
                    var at = Regex.Match(code, @"(?<![\w~])" + Regex.Escape(name) + @"\s*\(");
                    if (!at.Success || outline.FunctionAt(i) != null && !outline.OpensFunction(i)) continue;
                    var qualifier = Qualifier(code, at.Index);
                    if (type != null && qualifier != null && !SameType(qualifier, type)) continue;
                    if (!outline.HasBody(i)) continue;
                    var container = outline.ContainerAt(i);
                    // An override in another class, or the function itself (out of the class, or inline in it).
                    var isOverride = type != null && qualifier == null && container != null && !SameType(container, type)
                                     && Regex.IsMatch(Statement(outline, i), @"\boverride\b|\bvirtual\b");
                    if (type != null && qualifier == null && container != null && !SameType(container, type) && !isOverride) continue;
                    result.Add(new Hit
                    {
                        File = file, Line = i + 1, Text = lines[i].Trim(), Kind = isOverride ? "override" : "definition",
                        In = qualifier != null ? qualifier + "::" + name : name, Container = container,
                    });
                }
            }
            return result.Take(max).ToList();
        }

        /// <summary>The functions that call the name, with the lines of the calls.</summary>
        public static List<(string Function, List<Hit> Calls)> Callers(IEnumerable<string> files, string symbol, string containingType, CancellationToken ct = default) =>
            References(files, symbol, containingType, 400, ct).Where(h => h.Kind == "call" && h.In != null)
                .GroupBy(h => h.In).Select(g => (g.Key, g.ToList())).ToList();

        private static string[] ReadLines(string file)
        {
            try
            {
                if (!File.Exists(file) || new FileInfo(file).Length > 3_000_000) return null;
                return File.ReadAllLines(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
        }

        private static bool SameType(string qualifier, string type)
        {
            var last = qualifier.Contains("::") ? qualifier.Substring(qualifier.LastIndexOf("::", StringComparison.Ordinal) + 2) : qualifier;
            last = Regex.Replace(last, @"<.*$", "").Trim();
            return string.Equals(last, type, StringComparison.Ordinal);
        }

        /// <summary>"Type" in "Type::name" just before the position, else null.</summary>
        private static string Qualifier(string code, int index)
        {
            var before = code.Substring(0, index).TrimEnd();
            if (!before.EndsWith("::", StringComparison.Ordinal)) return null;
            var m = Regex.Match(before.Substring(0, before.Length - 2), @"([A-Za-z_][\w]*(?:\s*<[^<>]*>)?)\s*$");
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string KindOf(Outline outline, int line, int end)
        {
            var rest = outline.Code[line].Substring(end).TrimStart();
            var inFunction = outline.FunctionAt(line) != null && !outline.OpensFunction(line);
            if (!rest.StartsWith("(", StringComparison.Ordinal)) return "reference";
            if (inFunction) return "call";
            return outline.HasBody(line) ? "definition" : "declaration";
        }

        /// <summary>The code from this line until the next ; or { (a declaration or the head of a definition).</summary>
        private static string Statement(Outline outline, int line)
        {
            var text = new StringBuilder();
            for (var i = line; i < outline.Code.Length && i < line + 8; i++)
            {
                var code = outline.Code[i];
                var stop = code.IndexOfAny(new[] { ';', '{' });
                if (stop >= 0) return text.Append(code, 0, stop + 1).ToString();
                text.Append(code).Append(' ');
            }
            return text.ToString();
        }

        /// <summary>
        /// The code of a file without comments and literals, and which function and class each line is in (by its braces
        /// and the text before each opening brace).
        /// </summary>
        private sealed class Outline
        {
            public string[] Code { get; }
            private readonly string[] _function;
            private readonly string[] _container;
            private readonly bool[] _opens;
            private readonly bool[] _body;

            public Outline(string[] lines)
            {
                Code = StripComments(lines);
                _function = new string[lines.Length];
                _container = new string[lines.Length];
                _opens = new bool[lines.Length];
                _body = new bool[lines.Length];
                var stack = new List<(string Kind, string Name)>();
                var head = new StringBuilder();
                var headLine = 0;
                for (var i = 0; i < Code.Length; i++)
                {
                    _function[i] = stack.LastOrDefault(s => s.Kind == "function").Name;
                    _container[i] = stack.LastOrDefault(s => s.Kind == "container").Name;
                    if (head.Length == 0) headLine = i;
                    foreach (var c in Code[i])
                    {
                        if (c == '{')
                        {
                            var text = head.ToString().Trim();
                            var label = Label(text);
                            if (label.Kind == "function")
                            {
                                for (var j = headLine; j <= i; j++) _body[j] = true;
                                _opens[i] = true;
                                if (headLine < i) _opens[headLine] = true;
                            }
                            stack.Add(label);
                            head.Clear();
                            headLine = i;
                        }
                        else if (c == '}')
                        {
                            if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                            head.Clear();
                            headLine = i;
                        }
                        else if (c == ';')
                        {
                            head.Clear();
                            headLine = i + 1;
                        }
                        else head.Append(c);
                    }
                    head.Append(' ');
                    // A line that is only "public:" or a preprocessor line does not belong to the next head.
                    var trimmed = Code[i].Trim();
                    if (trimmed.StartsWith("#", StringComparison.Ordinal) || Regex.IsMatch(trimmed, @"^(public|protected|private)\s*:$")) { head.Clear(); headLine = i + 1; }
                }
            }

            private static (string Kind, string Name) Label(string head)
            {
                head = Regex.Replace(head, @"\s+", " ");
                var test = Regex.Match(head, @"\b(?:TYPED_)?TEST(?:_F|_P)?\s*\(\s*(\w+)\s*,\s*(\w+)\s*\)");
                if (test.Success) return ("function", $"TEST({test.Groups[1].Value}, {test.Groups[2].Value})");
                var container = ContainerHead.Match(head);
                if (container.Success && !head.Contains("(")) return ("container", container.Groups["name"].Success ? container.Groups["name"].Value : container.Groups["kind"].Value);
                var function = FunctionHead.Match(head);
                if (function.Success)
                {
                    var name = Regex.Replace(function.Groups["name"].Value, @"\s+", "");
                    var simple = name.Contains("::") ? name.Substring(name.LastIndexOf("::", StringComparison.Ordinal) + 2) : name;
                    if (!Keywords.Contains(simple) && !Regex.IsMatch(head, @"=\s*[^=]*$")) return ("function", name);
                }
                // A lambda, an initializer, a block: inside the function it is in.
                return ("block", null);
            }

            public string FunctionAt(int line) => _function[line];
            public string ContainerAt(int line) => _container[line];
            /// <summary>The line is the head of a function definition (its name and arguments, before its body).</summary>
            public bool OpensFunction(int line) => _opens[line];
            public bool HasBody(int line) => _body[line];

            private static string[] StripComments(string[] lines)
            {
                var result = new string[lines.Length];
                var inComment = false;
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    var code = new StringBuilder(line.Length);
                    for (var j = 0; j < line.Length; j++)
                    {
                        var c = line[j];
                        if (inComment)
                        {
                            if (c == '*' && j + 1 < line.Length && line[j + 1] == '/') { inComment = false; j++; }
                            code.Append(' ');
                            continue;
                        }
                        if (c == '/' && j + 1 < line.Length && line[j + 1] == '/') break;
                        if (c == '/' && j + 1 < line.Length && line[j + 1] == '*') { inComment = true; j++; code.Append("  "); continue; }
                        if (c == '"' || c == '\'')
                        {
                            // A literal: kept as quotes with blanks, so its text is not taken for code.
                            var quote = c;
                            code.Append(quote);
                            j++;
                            while (j < line.Length && line[j] != quote) { if (line[j] == '\\') { j++; code.Append(' '); } code.Append(' '); j++; }
                            if (j < line.Length) code.Append(quote);
                            continue;
                        }
                        code.Append(c);
                    }
                    result[i] = code.ToString();
                }
                return result;
            }
        }
    }
}
