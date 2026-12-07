using System;
using System.Collections.Generic;
using System.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Groups of tools that the model loads when it needs them (LoadTools), so it does not start with dozens of
    /// tool definitions. The essential tools (files, search, shell, build, IDE state) have no domain: always loaded.
    /// </summary>
    public static class ToolDomains
    {
        public const string LoadToolsName = "LoadTools";

        /// <summary>Domain name and what it is for, in the order shown to the model.</summary>
        public static readonly IReadOnlyList<(string Name, string Summary)> All = new[]
        {
            ("debugger", "Start, pause, step and stop debugging; breakpoints and tracepoints; evaluate expressions; threads; break on exceptions; attach to a process; open crash dumps."),
            ("code", "Roslyn code intelligence (C#/VB): find references, implementations, call and type hierarchies, project graph, Quick Info of a symbol."),
            ("refactoring", "Roslyn rename, format document, add files to old-style projects."),
            ("testing", "List the tests of the solution, code coverage."),
            ("editor", "Open files at a place, list open editors, the selection, the Output window panes, clipboard."),
            ("profiling", "Sample the CPU of the app being debugged to find hot spots."),
            ("ui", "Screenshots of windows, the UI automation tree and actions to drive the app being developed."),
            ("review", "Report code review findings to the editor."),
            ("web", "Fetch a web page (WebFetch)."),
            ("notebooks", "Edit Jupyter notebook cells (NotebookEdit)."),
            ("background", "Read the output of, or stop, commands and subagents running in the background."),
        };

        private static readonly Dictionary<string, string> ByTool = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Visual Studio (names without the mcp__visualstudio__ prefix)
            ["debugStart"] = "debugger", ["debugControl"] = "debugger", ["debugState"] = "debugger", ["setBreakpoint"] = "debugger",
            ["evaluateExpression"] = "debugger", ["debugProcesses"] = "debugger", ["debugAttach"] = "debugger", ["debugThreads"] = "debugger",
            ["breakOnException"] = "debugger", ["openDump"] = "debugger",
            ["findReferences"] = "code", ["findImplementations"] = "code", ["callHierarchy"] = "code", ["typeHierarchy"] = "code",
            ["getProjectGraph"] = "code", ["quickInfo"] = "code", ["findSymbols"] = "code",
            ["renameSymbol"] = "refactoring", ["formatDocument"] = "refactoring", ["addFileToProject"] = "refactoring",
            // runTests and debugTest are essential: a small model asked to fix tests does not think of loading them first.
            ["listTests"] = "testing", ["testCoverage"] = "testing",
            ["openFile"] = "editor", ["getOpenEditors"] = "editor", ["getCurrentSelection"] = "editor", ["getLatestSelection"] = "editor",
            ["readOutput"] = "editor", ["setClipboard"] = "editor",
            ["profileSample"] = "profiling",
            ["captureWindow"] = "ui", ["uiTree"] = "ui", ["uiAction"] = "ui",
            ["reportFindings"] = "review",
            // Built-in
            ["WebFetch"] = "web", ["NotebookEdit"] = "notebooks", ["TaskOutput"] = "background", ["TaskStop"] = "background",
        };

        /// <summary>The domain of a tool, or null if it is always loaded. MCP servers are domains of their own ("mcp:server").</summary>
        public static string Of(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return null;
            var ide = "mcp__" + Cli.ClaudeSession.McpServerName + "__";
            if (toolName.StartsWith(ide, StringComparison.Ordinal)) toolName = toolName.Substring(ide.Length);
            else if (toolName.StartsWith("mcp__", StringComparison.Ordinal))
            {
                var parts = toolName.Split(new[] { "__" }, 3, StringSplitOptions.None);
                return parts.Length == 3 ? "mcp:" + parts[1] : null;
            }
            return ByTool.TryGetValue(toolName, out var domain) ? domain : null;
        }

        /// <summary>Domains a tool needs next: debugTest leaves the test paused in the debugger.</summary>
        public static IEnumerable<string> FollowersOf(string toolName)
        {
            if (toolName != null && toolName.EndsWith("debugTest", StringComparison.Ordinal)) yield return "debugger";
        }

        private const string DebuggerAlternative =
            "evaluate the variable itself with depth 2 to 4 (its members, without calling functions); read the code that sets the value; " +
            "or add a temporary line that prints the value (std::cout, printf, Console.WriteLine, Debug.WriteLine), run the test with runTests, read the output and remove the line.";

        private static readonly Dictionary<string, string> Alternatives = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["evaluateExpression"] = DebuggerAlternative,
            ["debugState"] = DebuggerAlternative,
            ["debugControl"] = DebuggerAlternative,
            ["setBreakpoint"] = "check the path and that the line has code (not a blank line or a comment); or, instead of stopping there, add a temporary line that prints the values and run the test with runTests.",
            ["debugTest"] = "call it again once (Visual Studio may still be loading the tests); build with buildSolution and fix the build errors first; " +
                            "or, without the debugger, add a temporary line that prints the values and run the test with runTests.",
            ["debugStart"] = "build with buildSolution and fix the errors first; or run the program with Bash and read its output.",
            ["runTests"] = "build with buildSolution first; or run the tests with Bash: `dotnet test --filter <name>` for .NET, " +
                           "or the test executable with `--gtest_filter=<Suite.Name>` (Google Test) or `ctest -R <name>` for C++.",
            ["listTests"] = "search the test files with Grep (TEST(, [Fact], [Test], [TestMethod]).",
            ["buildSolution"] = "build with Bash: `dotnet build`, `msbuild <solution>` or `cmake --build <build folder>`.",
            ["findReferences"] = "search the name with Grep or searchCode over the files.",
            ["findSymbols"] = "search the declaration with Grep or searchCode.",
            ["findImplementations"] = "search with Grep for the classes that derive from or implement it.",
            ["callHierarchy"] = "search the calls with Grep.",
            ["typeHierarchy"] = "search with Grep for `: TypeName` and read the declarations.",
            ["quickInfo"] = "read the declaration (findSymbols or Grep, then Read).",
            ["searchCode"] = "use Grep or Glob.",
            ["renameSymbol"] = "change every reference with Edit (Grep finds them).",
            ["Read"] = "check the path with Glob; for a long file read a part with offset and limit.",
            ["Edit"] = "Read the file again and copy old_string exactly as it is now (spaces and line ends), with enough lines to be unique; or rewrite the file with Write.",
            ["Grep"] = "try a simpler pattern, or Glob and Read.",
            ["Bash"] = "read the error, fix the command and run it again, or use the tool of Visual Studio that does the same (buildSolution, runTests).",
        };

        /// <summary>Another way to get what a tool gives when it fails, even if slower; null if there is none to suggest.</summary>
        public static string AlternativeTo(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return null;
            var ide = "mcp__" + Cli.ClaudeSession.McpServerName + "__";
            if (toolName.StartsWith(ide, StringComparison.Ordinal)) toolName = toolName.Substring(ide.Length);
            return Alternatives.TryGetValue(toolName, out var other) ? other : null;
        }

        public static string SummaryOf(string domain) =>
            All.FirstOrDefault(d => d.Name == domain).Summary ??
            (domain != null && domain.StartsWith("mcp:", StringComparison.Ordinal) ? "Tools of the MCP server " + domain.Substring(4) + "." : "");
    }
}
