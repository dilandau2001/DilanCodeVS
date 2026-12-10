using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DilanCodeVS.Core.Prompts
{
    /// <summary>A frame of the call stack where the debugger stopped.</summary>
    public sealed class StoppedFrame
    {
        public string Function { get; set; }
        public string File { get; set; }
        public int Line { get; set; }
    }

    /// <summary>An error of the Error List after a build.</summary>
    public sealed class BuildError
    {
        public string File { get; set; }
        public int Line { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string Project { get; set; }
        /// <summary>The line of source it points at, as it is now.</summary>
        public string SourceLine { get; set; }
    }

    /// <summary>
    /// Requests that start from what Visual Studio already shows, as the test actions do: the exception where the debugger
    /// stopped (its locals, the code around it, the stack) and the errors of a failed build. The agent starts from the
    /// evidence instead of spending steps on finding it.
    /// </summary>
    public static class IdeRequests
    {
        public const int MaxErrors = 25;

        /// <summary>What the debugger shows when it stops on an exception, in one block for the agent.</summary>
        public static string ExceptionEvidence(string type, string message, IReadOnlyList<StoppedFrame> stack,
            IReadOnlyList<(string Name, string Type, string Value)> locals, string codeAround)
        {
            var text = new StringBuilder("<exception>\n");
            text.Append("Type: ").Append(type ?? "unknown").Append('\n');
            if (!string.IsNullOrWhiteSpace(message)) text.Append("Message: ").Append(message.Trim().Trim('"')).Append('\n');
            var top = stack?.FirstOrDefault(f => !string.IsNullOrEmpty(f.File));
            if (top != null) text.Append("Stopped at: ").Append(top.File).Append(':').Append(top.Line).Append('\n');
            if (stack != null && stack.Count > 0)
            {
                text.Append("Call stack (innermost first):\n");
                foreach (var frame in stack.Take(15))
                    text.Append("  ").Append(frame.Function).Append(string.IsNullOrEmpty(frame.File) ? "" : $"  ({frame.File}:{frame.Line})").Append('\n');
            }
            if (locals != null && locals.Count > 0)
            {
                text.Append("Locals of the frame where it stopped:\n");
                foreach (var (name, kind, value) in locals.Take(30))
                    text.Append("  ").Append(name).Append(" (").Append(kind).Append(") = ").Append(Cut(value, 200)).Append('\n');
            }
            if (!string.IsNullOrWhiteSpace(codeAround)) text.Append("Code around (> marks the line):\n").Append(codeAround.TrimEnd()).Append('\n');
            return text.Append("</exception>").ToString();
        }

        /// <summary>Ask Dilan on an exception: explain it from the evidence, propose the fix, change nothing.</summary>
        public const string ExplainException =
            "The debugger is stopped on the exception below (with the call stack, the locals and the code around it). Explain why it " +
            "happens: the root cause, which may be in a caller and not where it was thrown, with the evidence (file:line, values). " +
            "Use debugState and evaluateExpression for any other value you need, and read the code of the frames. Then propose the fix " +
            "(file, line, what and why) without applying it; the user applies it with Fix it.";

        /// <summary>Fix with Dilan on an exception, or Fix it after the explanation.</summary>
        public const string FixException =
            "Fix the cause of the exception below (with the call stack, the locals and the code around it), which may be in a caller and " +
            "not where it was thrown: find it from the evidence (debugState and evaluateExpression while it is stopped), then stop " +
            "debugging, change the code, saying before each edit why, and build until it succeeds.";

        public const string FixAfterExplanation =
            "Apply the fix you proposed for the exception, stop debugging first if it is still stopped, and build until it succeeds.";

        /// <summary>The errors of a failed build for the agent: where, the line of code it points at, the message.</summary>
        public static string BuildEvidence(IReadOnlyList<BuildError> errors, int total)
        {
            var text = new StringBuilder("<build_errors>\n");
            text.Append("The build failed with ").Append(total).Append(" error(s)").Append(total > errors.Count ? $" (the first {errors.Count})" : "").Append(":\n");
            foreach (var error in errors.Take(MaxErrors))
            {
                text.Append("- ");
                if (!string.IsNullOrEmpty(error.File)) text.Append(error.File).Append(':').Append(error.Line).Append(' ');
                if (!string.IsNullOrEmpty(error.Code)) text.Append(error.Code).Append(' ');
                text.Append(Cut(error.Message, 400));
                if (!string.IsNullOrEmpty(error.Project)) text.Append(" [").Append(error.Project).Append(']');
                text.Append('\n');
                if (!string.IsNullOrWhiteSpace(error.SourceLine)) text.Append("    > ").Append(error.SourceLine.Trim()).Append('\n');
            }
            return text.Append("</build_errors>").ToString();
        }

        public const string FixBuild =
            "The build failed with the errors below (each with the line of code it points at). Fix them: start from the first error of " +
            "each file (the next ones are often caused by it), read the code around and the declarations it uses, and if the branch or " +
            "the changes not committed yet changed those lines (branchChanges), fix them in that change. Say before each edit why, and " +
            "build with buildSolution until it succeeds. Do not change tests to make the build pass unless they are what is wrong.";

        public const string ExplainBuild =
            "The build failed with the errors below (each with the line of code it points at). Explain why each one happens, from the " +
            "code (read it and the declarations it uses; branchChanges says whether the branch changed those lines), and propose the " +
            "fix (file, line, what and why) without applying it; the user applies it with Fix it.";

        public const string FixBuildAfterExplanation = "Apply the fixes you proposed for the build errors and build until it succeeds.";

        /// <summary>The text shown in the bar: how many errors and the first one.</summary>
        public static string BuildFailedSummary(IReadOnlyList<BuildError> errors, int total)
        {
            var first = errors.FirstOrDefault();
            var where = first == null ? "" : ": " + (string.IsNullOrEmpty(first.File) ? "" : System.IO.Path.GetFileName(first.File) + "(" + first.Line + ") ") + Cut(first.Message, 120);
            return $"The build failed with {total} error{(total == 1 ? "" : "s")}{where}";
        }

        /// <summary>A few lines of a file around one, the line itself marked with &gt;.</summary>
        public static string CodeAround(IReadOnlyList<string> lines, int line, int context = 4)
        {
            if (lines == null || line < 1 || line > lines.Count) return null;
            var text = new StringBuilder();
            for (var i = Math.Max(1, line - context); i <= Math.Min(lines.Count, line + context); i++)
                text.Append(i == line ? "> " : "  ").Append(i).Append(": ").Append(lines[i - 1]).Append('\n');
            return text.ToString();
        }

        private static string Cut(string text, int max) =>
            string.IsNullOrEmpty(text) ? "" : text.Length > max ? text.Substring(0, max) + "…" : text;
    }
}
