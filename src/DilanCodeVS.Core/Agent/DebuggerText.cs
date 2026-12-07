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

        /// <summary>The lines of the Debug pane without module loads and thread exits.</summary>
        public static IEnumerable<string> WithoutNoise(IEnumerable<string> lines) => lines.Where(l => !IsNoise(l));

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
