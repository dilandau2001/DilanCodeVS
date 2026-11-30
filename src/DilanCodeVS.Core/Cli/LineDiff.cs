using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>A block of contiguous changes. <see cref="OldStart"/> is the first line (0-based) it replaces.</summary>
    public sealed class Hunk
    {
        public int OldStart { get; set; }
        public List<string> Removed { get; } = new List<string>();
        public List<string> Added { get; } = new List<string>();
    }

    /// <summary>Line differences, to accept or reject an edit block by block.</summary>
    public static class LineDiff
    {
        // Lines keep their terminator to rebuild the file byte by byte.
        private static List<string> Lines(string text)
        {
            var lines = new List<string>();
            var start = 0;
            for (var i = 0; i < text.Length; i++)
                if (text[i] == '\n')
                {
                    lines.Add(text.Substring(start, i - start + 1));
                    start = i + 1;
                }
            if (start < text.Length) lines.Add(text.Substring(start));
            return lines;
        }

        private static string Key(string line) => line.TrimEnd('\r', '\n');

        /// <summary>null if the changes are so large that splitting them is not worth it.</summary>
        public static IReadOnlyList<Hunk> Compute(string original, string proposed)
        {
            var a = Lines(original);
            var b = Lines(proposed);
            var head = 0;
            while (head < a.Count && head < b.Count && Key(a[head]) == Key(b[head])) head++;
            var tail = 0;
            while (tail < a.Count - head && tail < b.Count - head && Key(a[a.Count - 1 - tail]) == Key(b[b.Count - 1 - tail])) tail++;

            int n = a.Count - head - tail, m = b.Count - head - tail;
            if ((long)n * m > 4_000_000) return null;

            // Longest common subsequence over the part that changes.
            var length = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    length[i, j] = Key(a[head + i]) == Key(b[head + j])
                        ? length[i + 1, j + 1] + 1
                        : Math.Max(length[i + 1, j], length[i, j + 1]);

            var hunks = new List<Hunk>();
            Hunk current = null;
            for (int i = 0, j = 0; i < n || j < m;)
            {
                if (i < n && j < m && Key(a[head + i]) == Key(b[head + j]))
                {
                    current = null;
                    i++;
                    j++;
                    continue;
                }
                if (current == null) hunks.Add(current = new Hunk { OldStart = head + i });
                if (j >= m || (i < n && length[i + 1, j] >= length[i, j + 1])) current.Removed.Add(a[head + i++]);
                else current.Added.Add(b[head + j++]);
            }
            return hunks;
        }

        /// <summary>The original with only the chosen blocks applied.</summary>
        public static string Apply(string original, IReadOnlyList<Hunk> hunks, ICollection<int> accepted)
        {
            var lines = Lines(original);
            var result = new StringBuilder();
            var next = 0;
            for (var h = 0; h < hunks.Count; h++)
            {
                if (!accepted.Contains(h)) continue;
                var hunk = hunks[h];
                while (next < hunk.OldStart) result.Append(lines[next++]);
                // Adding after a last line without a final break must not join both lines.
                if (hunk.Added.Count > 0 && result.Length > 0 && result[result.Length - 1] != '\n') result.Append('\n');
                foreach (var line in hunk.Added) result.Append(line);
                next += hunk.Removed.Count;
            }
            while (next < lines.Count) result.Append(lines[next++]);
            return result.ToString();
        }

        public static (int added, int removed) Count(string original, string proposed)
        {
            var hunks = Compute(original, proposed);
            return hunks == null
                ? (Lines(proposed).Count, Lines(original).Count)
                : (hunks.Sum(h => h.Added.Count), hunks.Sum(h => h.Removed.Count));
        }
    }
}
