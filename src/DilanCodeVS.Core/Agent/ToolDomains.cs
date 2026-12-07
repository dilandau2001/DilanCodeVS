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

        public static string SummaryOf(string domain) =>
            All.FirstOrDefault(d => d.Name == domain).Summary ??
            (domain != null && domain.StartsWith("mcp:", StringComparison.Ordinal) ? "Tools of the MCP server " + domain.Substring(4) + "." : "");
    }
}
