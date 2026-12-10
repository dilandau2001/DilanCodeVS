using System;
using System.Collections.Generic;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>
    /// Which lines a Read returns. Models ask for small windows (50 lines here, 30 there) and then spend call after call
    /// reading around them; a developer has the whole file open. So a file that fits the share of the context a tool
    /// result may take is returned whole, and a bigger one as wide a window around the lines asked for as fits.
    /// </summary>
    public static class ReadWindow
    {
        public struct Window
        {
            public int Offset;
            public int Limit;
            public string Note;
        }

        /// <summary>The characters a numbered line takes in the result (the number, a tab, the line cut at 2000).</summary>
        private static int Cost(string line) => Math.Min(line.Length, 2001) + 8;

        /// <param name="offset">The first line asked for, from 1.</param>
        /// <param name="limit">How many lines were asked for.</param>
        /// <param name="budget">The characters the result may take; 0 or less: unknown, the window asked for as it is.</param>
        public static Window Choose(IReadOnlyList<string> lines, int offset, int limit, int budget)
        {
            var asked = new Window { Offset = offset, Limit = limit };
            if (budget <= 0 || lines.Count == 0 || offset > lines.Count) return asked;
            var room = budget * 9 / 10;
            var first = offset - 1;
            var last = Math.Min(lines.Count, first + limit) - 1;
            var wholeAsked = first == 0 && last == lines.Count - 1;

            var total = 0;
            foreach (var line in lines) total += Cost(line);
            if (total <= room)
                return new Window
                {
                    Offset = 1,
                    Limit = lines.Count,
                    Note = wholeAsked ? null : $"(The whole file, {lines.Count} lines: it fits, and the code around helps. The lines {first + 1}-{last + 1} you asked for are in it.)",
                };

            var used = 0;
            for (var i = first; i <= last; i++) used += Cost(lines[i]);
            if (used >= room) return asked;
            // Wider on both sides, as much as fits.
            var grew = true;
            while (grew)
            {
                grew = false;
                if (first > 0 && used + Cost(lines[first - 1]) <= room) { first--; used += Cost(lines[first]); grew = true; }
                if (last < lines.Count - 1 && used + Cost(lines[last + 1]) <= room) { last++; used += Cost(lines[last]); grew = true; }
            }
            if (first == offset - 1 && last == Math.Min(lines.Count, offset - 1 + limit) - 1) return asked;
            return new Window
            {
                Offset = first + 1,
                Limit = last - first + 1,
                Note = $"(Lines {first + 1}-{last + 1} of {lines.Count}: around the lines you asked for, as many as fit.)",
            };
        }
    }
}
