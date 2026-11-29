using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCodeVS.Core.Cli
{
    /// <summary>Un bloque pendiente de revisar, situado en el texto actual.</summary>
    public sealed class PendingHunk
    {
        public int Index { get; set; }
        /// <summary>Primera línea (base 0) del bloque en el texto actual.</summary>
        public int NewStart { get; set; }
        public int AddedCount { get; set; }
        public IReadOnlyList<string> Removed { get; set; }
    }

    /// <summary>
    /// Ficheros cambiados por Claude que el usuario aún no ha revisado. Guarda el texto anterior de cada uno;
    /// "conservar" incorpora un bloque a esa base y "deshacer" lo quita del texto actual.
    /// </summary>
    public sealed class ReviewSet
    {
        private sealed class Entry
        {
            public string Baseline;
            /// <summary>El fichero no existía antes del cambio.</summary>
            public bool Created;
        }

        private readonly Dictionary<string, Entry> _files = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Files => _files.Keys.ToList();
        public bool Contains(string path) => _files.ContainsKey(path);
        public string Baseline(string path) => _files.TryGetValue(path, out var entry) ? entry.Baseline : null;
        public bool WasCreated(string path) => _files.TryGetValue(path, out var entry) && entry.Created;

        /// <summary>Recuerda el estado previo; las llamadas siguientes para el mismo fichero se ignoran.</summary>
        /// <param name="contents">null si el fichero todavía no existe.</param>
        public bool Remember(string path, string contents)
        {
            if (_files.ContainsKey(path)) return false;
            _files[path] = new Entry { Baseline = contents ?? "", Created = contents == null };
            return true;
        }

        public void Forget(string path) => _files.Remove(path);

        /// <summary>
        /// El cambio siguiente (o anterior) a una posición, dando la vuelta al llegar al final.
        /// Los cambios se ordenan por fichero y línea.
        /// </summary>
        public static (string path, int line)? Step(IEnumerable<(string path, int line)> changes, string currentPath, int currentLine, bool forward)
        {
            var ordered = changes.OrderBy(c => c.path, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.line).ToList();
            if (ordered.Count == 0) return null;
            Func<(string path, int line), int> compare = c =>
            {
                var file = string.Compare(c.path, currentPath ?? "", StringComparison.OrdinalIgnoreCase);
                return file != 0 ? file : c.line.CompareTo(currentLine);
            };
            if (forward) return ordered.Where(c => compare(c) > 0).Concat(ordered).First();
            ordered.Reverse();
            return ordered.Where(c => compare(c) < 0).Concat(ordered).First();
        }

        public IReadOnlyList<PendingHunk> Hunks(string path, string current)
        {
            var result = new List<PendingHunk>();
            if (!_files.TryGetValue(path, out var entry)) return result;
            var hunks = LineDiff.Compute(entry.Baseline, current);
            if (hunks == null) return result;
            var shift = 0;
            for (var i = 0; i < hunks.Count; i++)
            {
                result.Add(new PendingHunk
                {
                    Index = i,
                    NewStart = hunks[i].OldStart + shift,
                    AddedCount = hunks[i].Added.Count,
                    Removed = hunks[i].Removed.Select(l => l.TrimEnd('\r', '\n')).ToList(),
                });
                shift += hunks[i].Added.Count - hunks[i].Removed.Count;
            }
            return result;
        }

        /// <summary>Da por bueno un bloque. El fichero deja de estar pendiente cuando no queda ninguno.</summary>
        public void Keep(string path, string current, int index)
        {
            if (!_files.TryGetValue(path, out var entry)) return;
            var hunks = LineDiff.Compute(entry.Baseline, current);
            if (hunks == null || index < 0 || index >= hunks.Count) return;
            entry.Baseline = LineDiff.Apply(entry.Baseline, hunks, new[] { index });
            entry.Created = false;
            Trim(path, current);
        }

        /// <summary>Texto del fichero sin el bloque indicado; quien llama lo escribe.</summary>
        public string Undo(string path, string current, int index)
        {
            if (!_files.TryGetValue(path, out var entry)) return current;
            var hunks = LineDiff.Compute(entry.Baseline, current);
            if (hunks == null || index < 0 || index >= hunks.Count) return current;
            return LineDiff.Apply(entry.Baseline, hunks, Enumerable.Range(0, hunks.Count).Where(i => i != index).ToList());
        }

        /// <summary>Olvida el fichero si ya no difiere de la base.</summary>
        public bool Trim(string path, string current)
        {
            if (!_files.TryGetValue(path, out var entry)) return false;
            var hunks = LineDiff.Compute(entry.Baseline, current);
            if (hunks == null || hunks.Count > 0) return false;
            _files.Remove(path);
            return true;
        }
    }
}
