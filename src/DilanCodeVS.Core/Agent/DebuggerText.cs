using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>What the debugger shows, trimmed for the model: fewer tokens, the same information.</summary>
    public static class DebuggerText
    {
        // "'app.exe' (Win32): Loaded 'C:\Windows\System32\ntdll.dll'. …", "'testhost.exe' (CoreCLR: clrhost): Loaded '…'",
        // "The thread 123 has exited with code 0 (0x0).", "The thread 'x' (0x1a) has exited with code 0 (0x0)."
        private static readonly Regex Noise = new Regex(
            @"^'[^']+' \([^)]*\): (Loaded|Unloaded) '|^The thread .+ has exited with code ",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>Whether a line of the Debug pane only says that a module was loaded or a thread ended.</summary>
        public static bool IsNoise(string line) => line != null && Noise.IsMatch(line);

        /// <summary>
        /// The lines of an Output pane without the warnings Visual Studio writes with a whole stack trace when an extension asks
        /// Test Explorer for its tests ("…GetTestsAsEnumerableAsync() which is a performance intensive operation"): Dilan's own
        /// questions, which hide the output of the tests.
        /// </summary>
        public static IEnumerable<string> WithoutStackTraceWarnings(IEnumerable<string> lines)
        {
            var inWarning = false;
            foreach (var line in lines)
            {
                var trimmed = line.TrimStart();
                if (line.IndexOf("performance intensive operation", StringComparison.OrdinalIgnoreCase) >= 0) { inWarning = true; continue; }
                if (inWarning && (trimmed.StartsWith("at ", StringComparison.Ordinal) || trimmed.StartsWith("Stack trace:", StringComparison.Ordinal))) continue;
                // A stack trace written on its own (System.Environment.get_StackTrace() first) is part of the same warnings.
                if (trimmed.StartsWith("at System.Environment.get_StackTrace()", StringComparison.Ordinal)) { inWarning = true; continue; }
                inWarning = false;
                yield return line;
            }
        }

        /// <summary>The lines of the Debug pane without module loads and thread exits.</summary>
        public static IEnumerable<string> WithoutNoise(IEnumerable<string> lines) => lines.Where(l => !IsNoise(l));

        // "x = 5", "a.b += 1", "i++", "--n", "x <<= 2": an assignment outside strings and characters. "==", "<=", ">=", "!=" and "=>" are not.
        private static readonly Regex Assignment = new Regex(
            @"(\+\+|--)|(?<![=!<>])(<<|>>|[-+*/%&|^]|\?\?)?=(?![=>])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex Literals = new Regex(@"""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'", RegexOptions.Compiled);

        /// <summary>Whether an expression to evaluate changes the program (an assignment or ++/--) rather than reading a value.</summary>
        public static bool IsAssignment(string expression) =>
            !string.IsNullOrEmpty(expression) && Assignment.IsMatch(Literals.Replace(expression, "\"\""));

        // name( : a call. Casts, sizeof and the like are not calls of the program's code.
        private static readonly Regex Call = new Regex(@"(?<![\w$])([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);
        private static readonly HashSet<string> NotCalls = new HashSet<string>
        {
            "sizeof", "alignof", "typeof", "decltype", "static_cast", "dynamic_cast", "reinterpret_cast", "const_cast", "nameof", "default",
            "int", "long", "short", "char", "bool", "float", "double", "unsigned", "signed", "void", "wchar_t", "uint", "ulong", "ushort", "byte", "sbyte", "decimal", "object", "string",
        };
        // Functions that only read: accessors of the standard library and of .NET, and getters by their name.
        private static readonly Regex Reader = new Regex(
            @"^(get[A-Z_]\w*|Get[A-Z]\w*|get|size|length|Length|empty|c_str|data|count|Count|capacity|value|has_value|use_count|front|back|at|top|find|contains|Contains|ContainsKey|" +
            @"is[A-Z_]\w*|Is[A-Z]\w*|has[A-Z_]\w*|Has[A-Z]\w*|ToString|GetType|str|what|first|second|begin|end|cbegin|cend|load|string|wstring|u8string|native|generic_string|filename|extension)$",
            RegexOptions.Compiled);

        /// <summary>
        /// The function of the program an expression calls that may change it (it runs in the program being debugged: objects
        /// created, files written, a merge done twice), or null. Accessors and getters are allowed: they only read.
        /// </summary>
        public static string ChangingCall(string expression)
        {
            if (string.IsNullOrEmpty(expression)) return null;
            foreach (Match match in Call.Matches(Literals.Replace(expression, "\"\"")))
            {
                var name = match.Groups[1].Value;
                if (NotCalls.Contains(name) || Reader.IsMatch(name)) continue;
                return name;
            }
            return null;
        }


        /// <summary>
        /// What a value filled by the Visual C++ debug runtime means (0xcccccccc a local not set yet, 0xcdcdcdcd new memory not set,
        /// 0xdddddddd or 0xfeeefeee freed memory), or null: a model takes it for a real pointer and goes round in circles.
        /// </summary>
        public static string FillNote(string value)
        {
            var hex = (value ?? "").Trim();
            // The same fill read as a number: an int, a double or a float that was never set.
            if (hex == "-858993460" || hex.StartsWith("-9.255963134931", StringComparison.Ordinal) || hex == "-107374176" || hex == "-107374176.0") hex = "0xcccccccc";
            if (hex == "-842150451") hex = "0xcdcdcdcd";
            var digits = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex.Substring(2) : null;
            if (digits == null || digits.Length < 8 || !Regex.IsMatch(digits, "^[0-9a-fA-F]+$")) return null;
            bool Repeats(string unit) => Regex.IsMatch(digits, "^(" + unit + ")+$", RegexOptions.IgnoreCase);
            if (Repeats("cc")) return "0xcccc… is how the Visual C++ debug build fills a local variable that has not been given a value yet: the line where the "
                                      + "debugger stopped (or an earlier one that sets it) has not run. Run it with debugControl stepOver, then evaluate again; it is not a bug by itself.";
            if (Repeats("cd")) return "0xcdcd… is memory allocated with new or malloc that was never set (Visual C++ debug build): the object was created but this field was not initialized.";
            if (Repeats("dd") || Repeats("feee")) return "This pattern is freed memory (Visual C++ debug build): the object was already deleted, so a pointer to it is dangling (use after free).";
            if (Repeats("fd")) return "0xfdfd… is the guard around a heap block (Visual C++ debug build): reading it means going past the end of an allocation.";
            if (Repeats("ab") || Repeats("baadf00d")) return "This pattern is heap memory that was never set or was freed (Windows heap debug fill): the value is not valid.";
            return null;
        }

        private static readonly System.Text.RegularExpressions.Regex Loaded = new System.Text.RegularExpressions.Regex(
            @"Loaded '(?<path>[^']+\.dll)'", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// When the program loaded both the debug and the release C++ runtime (msvcp140d.dll and msvcp140.dll), the note that says
        /// it: a debug build that calls a release DLL (or the reverse) and passes std::string, std::vector or other standard
        /// objects across corrupts memory (their layout differs), which crashes inside std:: code or gives garbage. Null otherwise.
        /// </summary>
        public static string MixedRuntimes(string debugOutput)
        {
            if (string.IsNullOrEmpty(debugOutput)) return null;
            var dlls = Loaded.Matches(debugOutput).Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups["path"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool Has(string name) => dlls.Any(d => string.Equals(System.IO.Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
            if (!Has("msvcp140d.dll") || !Has("msvcp140.dll")) return null;
            // The program's own DLLs from a release folder: the likely ones built the other way.
            var suspects = dlls.Where(d => d.IndexOf(@"\Windows\", StringComparison.OrdinalIgnoreCase) < 0
                                           && System.Text.RegularExpressions.Regex.IsMatch(d, @"release", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .Take(5).ToList();
            return "Both the debug and the release C++ runtime are loaded (msvcp140d.dll and msvcp140.dll): part of the program is a debug build "
                   + "and part a release build. Passing std::string, std::vector or other standard objects between them corrupts memory (their "
                   + "layout differs), which crashes in std:: code or gives garbage values." + (suspects.Count > 0 ? " Release DLLs loaded: " + string.Join(", ", suspects) + "." : "")
                   + " Check that the DLLs the test loads are built with the same configuration as the test (Debug with Debug).";
        }

        /// <summary>The note for a paused debugger: the line shown has not run yet.</summary>
        public const string StoppedBeforeLine =
            "Stopped BEFORE the line shown runs: what that line assigns is not set yet (it may show 0xcccc… or garbage). debugControl stepOver runs it; "
            + "continue goes on to the next breakpoint, or to the exception if the test crashes.";

        private static readonly Regex Index = new Regex(@"^\[\d+\]$", RegexOptions.Compiled);
        private static readonly Regex CharType = new Regex(@"^(const )?(unsigned )?(char|wchar_t|char8_t|char16_t|char32_t)$", RegexOptions.Compiled);
        private static readonly Regex CharValue = new Regex(@"'((?:[^'\\]|\\.)*)'$", RegexOptions.Compiled);

        /// <summary>
        /// The text of a string as the debugger expands it (its elements [0], [1]… are characters, as std::string,
        /// std::wstring and char arrays are expanded): automation gives "{...}" for their value, where the Watch window shows the text.
        /// Null when the members are not the characters of a text.
        /// </summary>
        public static string TextOf(IReadOnlyList<(string Name, string Type, string Value)> members, string type)
        {
            var chars = members.Where(m => Index.IsMatch(m.Name ?? "")).ToList();
            if (chars.Count == 0)
            {
                // An empty std::string has no elements, only its size.
                var size = members.FirstOrDefault(m => m.Name == "[size]");
                return (type ?? "").Contains("string") && size.Value == "0" ? "" : null;
            }
            if (!chars.All(m => CharType.IsMatch((m.Type ?? "").Trim()))) return null;
            var text = new System.Text.StringBuilder();
            foreach (var c in chars)
            {
                var match = CharValue.Match(c.Value ?? "");
                if (!match.Success) return null;
                var ch = match.Groups[1].Value;
                if (ch == "\\0") break;
                text.Append(ch.Length > 1 && ch[0] == '\\' ? Unescape(ch) : ch);
            }
            return text.ToString();
        }

        /// <summary>
        /// A type name the model can read: the template arguments inside the first level are left out
        /// ("std::map&lt;std::string,nlohmann::basic_json&lt;…&gt;,…&gt;"); a json type alone was more than a thousand characters.
        /// </summary>
        public static string ShortType(string type, int max = 160)
        {
            if (string.IsNullOrEmpty(type) || type.Length <= 60) return type;
            var text = new System.Text.StringBuilder();
            var depth = 0;
            var args = 0;
            var shown = new Stack<bool>();
            foreach (var c in type)
            {
                if (c == '<')
                {
                    depth++;
                    if (depth == 1) args = 0;
                    var show = depth == 1 || (depth == 2 && args < 2);
                    shown.Push(show);
                    if (show) text.Append(depth == 2 ? "<…" : "<");
                    continue;
                }
                if (c == '>') { if (shown.Count > 0 && shown.Pop()) text.Append(c); depth--; continue; }
                if (depth == 1 && c == ',') { args++; if (args == 2) text.Append(",…"); if (args >= 2) continue; }
                if (depth >= 2 || (depth == 1 && args >= 2)) continue;
                text.Append(c);
            }
            var shorter = Regex.Replace(text.ToString(), @"::json_abi[\w]*::", "::");
            return shorter.Length > max ? shorter.Substring(0, max) + "…" : shorter;
        }

        /// <summary>
        /// Whether a value could be the tag of a tagged union: an enum value shown by its name ("object", "array"),
        /// not a number, a text, a boolean or a structure.
        /// </summary>
        public static bool LooksLikeTag(string value) =>
            !string.IsNullOrEmpty(value) && value.Length <= 40 && Regex.IsMatch(value, @"^[A-Za-z_]\w*$") &&
            value != "true" && value != "false" && value != "null" && value != "nullptr" && value != "NULL";

        private static readonly Regex CharPointer = new Regex(
            @"^\s*((?:const\s+|volatile\s+)*(?:unsigned\s+|signed\s+)?(?:char|wchar_t|char8_t|char16_t|char32_t)(?:\s+const)?)\s*\*(?:\s*const)?\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>The character type a pointer type points to ("const char *" → "const char"), or null: the debugger shows only its first character.</summary>
        public static string CharPointerElement(string type)
        {
            var m = CharPointer.Match(type ?? "");
            return m.Success ? Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", " ") : null;
        }

        /// <summary>
        /// The class an RTTI type descriptor names (".?AVDog@animals@@" → "animals::Dog", ".?AUDog@?A0x4244ae35@@" → "`anonymous-namespace'::Dog"),
        /// as the debugger takes it in a cast; null for what is not one or is a template (its name is not easy to write back).
        /// </summary>
        public static string ClassFromRtti(string decorated)
        {
            var m = Regex.Match(decorated ?? "", @"^\.\?A[UVT](.+)@@$");
            if (!m.Success || m.Groups[1].Value.Contains("?$")) return null;
            var parts = m.Groups[1].Value.Split('@');
            if (parts.Any(string.IsNullOrEmpty)) return null;
            return string.Join("::", parts.Reverse().Select(part => part.StartsWith("?A", StringComparison.Ordinal) ? "`anonymous-namespace'" : part));
        }

        /// <summary>The address a pointer value starts with ("0x0000027b0aa82aa0 {…}"), or null.</summary>
        public static string Address(string value)
        {
            var m = Regex.Match(value ?? "", @"^\s*(0x[0-9a-fA-F]+)");
            return m.Success && !Regex.IsMatch(m.Groups[1].Value, "^0x0+$") ? m.Groups[1].Value : null;
        }

        /// <summary>The class a value's type names, without pointer, reference and const ("const Animal *" → "Animal"), to compare with the real one.</summary>
        public static string ClassOf(string type) =>
            Regex.Replace(Regex.Replace(type ?? "", @"[*&]|\bconst\b|\bvolatile\b", ""), @"\s+", "").Replace("`anonymousnamespace'", "`anonymous-namespace'");

        /// <summary>An array of characters ("char[16]", "const wchar_t[8]"), shown as text even at the last level.</summary>
        public static bool IsCharArray(string type) =>
            Regex.IsMatch(type ?? "", @"^\s*(const\s+)?(unsigned\s+|signed\s+)?(char|wchar_t|char8_t|char16_t|char32_t)\s*\[\d+\]\s*$");

        /// <summary>The expression that reads the text a character pointer points to, as an array the debugger shows as text.</summary>
        public static string TextBehind(string expression, string element, int max = 256) => $"*({element}(*)[{max}])({expression})";

        /// <summary>A text as the debugger writes it ("\"abc\"", L"abc", u8"abc") without its quotes; null if it is not one.</summary>
        public static string Unquote(string value)
        {
            var m = Regex.Match(value ?? "", @"^(?:L|u8|u|U)?""(.*)""\s*$", RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>A pointer to data that could be the start of an array: not text, not void, not a function, not a vtable.</summary>
        public static bool IsDataPointer(string type, string name = null)
        {
            if (string.IsNullOrEmpty(type) || name == "__vfptr") return false;
            var t = type.Trim();
            return t.EndsWith("*", StringComparison.Ordinal) && t.IndexOf('(') < 0 && CharPointerElement(t) == null &&
                   !Regex.IsMatch(t, @"^(const\s+)?void\s*\*");
        }

        /// <summary>Whether a pointer type is void* (the debugger cannot know what it points to).</summary>
        public static bool IsUntyped(string type) => Regex.IsMatch(type ?? "", @"^\s*(const\s+)?void\s*\*\s*(const\s*)?$");

        /// <summary>A member whose name says it counts the elements of a pointer next to it (count, size, len, length, n, num…).</summary>
        public static bool IsCountName(string name) =>
            !string.IsNullOrEmpty(name) && Regex.IsMatch(name, @"(?i:^(m_|_)?(n|num|count|size|len|length|elements|items)$|(count|size|len|length)_?$)|^(m_)?(n|num)[A-Z_]\w*$");

        /// <summary>The number in the value of an integer, or null ("5", "0x0005", "5 '\x5'").</summary>
        public static long? Count(string type, string value)
        {
            if (string.IsNullOrEmpty(type) || type.IndexOf('*') >= 0 || !Regex.IsMatch(type, @"(?i)int|long|short|size_t|__int|unsigned|char")) return null;
            var m = Regex.Match(value ?? "", @"^\s*(0x[0-9a-fA-F]+|\d+)");
            if (!m.Success) return null;
            var text = m.Groups[1].Value;
            try { return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(text.Substring(2), 16) : long.Parse(text); }
            catch (Exception e) when (e is FormatException || e is OverflowException) { return null; }
        }

        /// <summary>The expression of a member as the debugger names it ("x", "[3]"), or null when the name is not one (a visualizer's "[ptr]", "[\"key\"]").</summary>
        public static string Member(string expression, string type, string name)
        {
            if (string.IsNullOrEmpty(expression) || string.IsNullOrEmpty(name)) return null;
            var pointer = (type ?? "").TrimEnd().EndsWith("*", StringComparison.Ordinal);
            if (Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) return $"({expression}){(pointer ? "->" : ".")}{name}";
            var index = Regex.Match(name, @"^\[(\d+)\]$");
            if (index.Success && !pointer) return $"({expression})[{index.Groups[1].Value}]";
            return null;
        }

        /// <summary>Members that only show how a container is made (its comparer, its allocator), not what it holds.</summary>
        public static bool IsPlumbing(string name) =>
            name == "[Raw View]" || name == "[comparator]" || name == "[allocator]" || name == "[hash_function]" || name == "[key_eq]" || name == "[capacity]";

        /// <summary>A text as the debugger writes it inside quotes ("a\\nb", "\\x2"), with its escapes read.</summary>
        public static string UnescapeText(string text) =>
            text == null ? null : Regex.Replace(text, @"\\(x[0-9a-fA-F]{1,4}|.)", m => Unescape(m.Value));

        /// <summary>A character as the debugger writes it ('\n', '\x2', '\0'); what cannot be read stays as written.</summary>
        private static string Unescape(string ch)
        {
            var hex = Regex.Match(ch, @"^\\x([0-9a-fA-F]{1,4})$");
            if (hex.Success) return ((char)Convert.ToInt32(hex.Groups[1].Value, 16)).ToString();
            try { return Regex.Unescape(ch); }
            catch (ArgumentException) { return ch; }
        }

        // The last step of an expression: a member, a call, an index ("a.b", "a->b", "a.f(x)", "a[0]", "a.at(\"k\")").
        private static readonly Regex LastStep = new Regex(@"(\s*(\.|->)\s*[\w~]+\s*(\((?:[^()""]|""(?:[^""\\]|\\.)*"")*\))?|\s*\[[^\[\]]*\]|\s*\((?:[^()""]|""(?:[^""\\]|\\.)*"")*\))\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// The shorter expressions an expression is made of, from the longest: "a.at(\"b\").c()" gives "a.at(\"b\")" and "a".
        /// When the debugger cannot evaluate the whole, the longest part it can evaluate, expanded, usually has the value asked for.
        /// </summary>
        /// <summary>
        /// What to evaluate instead of an expression the debugger could not: its parts from the longest, then the variables of the
        /// frame it names ("dynamic_cast&lt;Dog*&gt;(animal.get())" → "animal"), so the value it was about comes back anyway.
        /// </summary>
        public static IEnumerable<string> Candidates(string expression, IEnumerable<string> variables)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in Prefixes(expression))
                if (seen.Add(part)) yield return part;
            var known = new HashSet<string>(variables ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var text = Literals.Replace(expression ?? "", "\"\"");
            foreach (Match name in Regex.Matches(text, @"(?<![\w.>:])[A-Za-z_]\w*"))
                if (known.Contains(name.Value) && seen.Add(name.Value)) yield return name.Value;
        }

        public static IEnumerable<string> Prefixes(string expression)
        {
            var current = (expression ?? "").Trim();
            for (var i = 0; i < 8; i++)
            {
                var match = LastStep.Match(current);
                if (!match.Success || match.Index == 0) yield break;
                current = current.Substring(0, match.Index).Trim();
                if (current.Length == 0) yield break;
                yield return current;
            }
        }

        /// <summary>
        /// What to do when the debugger could not evaluate an expression, from its error. The debuggers do not evaluate
        /// everything the language does (C++: no default arguments, no implicit conversions of arguments, no inlined
        /// functions), and a model that does not know it tries the same call again and again.
        /// </summary>
        public static string HintFor(string error)
        {
            var e = error ?? "";
            const string members = "Evaluate the variable itself instead (with depth 2 to 4): its members come back expanded like in the Watch window, " +
                                   "with the type's visualizer (containers show their elements), without calling any function.";
            if (Regex.IsMatch(e, @"too few arguments|default argument", RegexOptions.IgnoreCase))
                return "The debugger does not fill in default arguments: a call must pass every argument. " + members;
            if (Regex.IsMatch(e, @"implicit (constructor|conversion)|no suitable (constructor|conversion)|no instance of|ambiguous|cannot convert", RegexOptions.IgnoreCase))
                return "The debugger cannot convert the arguments of a call (for example a string literal to the key type of a template). " + members;
            if (Regex.IsMatch(e, @"inlin|no address|not available|optimized|side effects|function evaluation|cannot be evaluated", RegexOptions.IgnoreCase))
                return "The debugger cannot call this function here. " + members;
            return null;
        }

        /// <summary>
        /// A call stack with the runs of frames of one same file (a test framework, a library) beyond the first two
        /// replaced by one line that says how many were left out. Frames are { function, file, line }.
        /// </summary>
        public static JArray CollapseRuns(JArray frames, int keep = 2)
        {
            var result = new JArray();
            var list = frames.OfType<JObject>().ToList();
            for (var i = 0; i < list.Count;)
            {
                // Frames without source (external code, bare addresses) are one run too.
                var file = (string)list[i]["file"] ?? "";
                var end = i + 1;
                while (end < list.Count && string.Equals((string)list[end]["file"] ?? "", file, StringComparison.OrdinalIgnoreCase)) end++;
                var run = end - i;
                foreach (var frame in list.Skip(i).Take(run > keep + 1 ? keep : run)) result.Add(frame);
                if (run > keep + 1)
                    result.Add(new JObject { ["function"] = file.Length == 0 ? $"… {run - keep} more frames without source" : $"… {run - keep} more frames in {System.IO.Path.GetFileName(file)}" });
                i = end;
            }
            return result;
        }
    }
}
