using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ClaudeCodeVS.Core.Cli
{
    /// <summary>Un bloque de cambios contiguos. <see cref="OldStart"/> es la primera línea (base 0) que sustituye.</summary>
    public sealed class Hunk
    {
        public int OldStart { get; set; }
        public List<string> Removed { get; } = new List<string>();
        public List<string> Added { get; } = new List<string>();
    }

    /// <summary>Diferencias por líneas, para aceptar o rechazar una edición bloque a bloque.</summary>
    public static class LineDiff
    {
        // Las líneas conservan su terminador para reconstruir el fichero byte a byte.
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

        /// <summary>null si los cambios son tan grandes que no merece la pena dividirlos.</summary>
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

            // Subsecuencia común más larga sobre la parte que cambia.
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

        /// <summary>El original con solo los bloques elegidos aplicados.</summary>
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
                // Añadir tras una última línea sin salto final no debe pegar ambas líneas.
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
