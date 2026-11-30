using System;
using System.Collections.Generic;
using System.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>A block pending review, located in the current text.</summary>
    public sealed class PendingHunk
    {
        public int Index { get; set; }
        /// <summary>First line (0-based) of the block in the current text.</summary>
        public int NewStart { get; set; }
        public int AddedCount { get; set; }
        public IReadOnlyList<string> Removed { get; set; }
    }

    /// <summary>
    /// Files changed by the agent that the user has not reviewed yet. Keeps the previous text of each;
    /// "keep" adds a block to that base and "undo" removes it from the current text.
    /// </summary>
    public sealed class ReviewSet
    {
        private sealed class Entry
        {
            public string Baseline;
            /// <summary>The file did not exist before the change.</summary>
            public bool Created;
        }

        private readonly Dictionary<string, Entry> _files = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Files => _files.Keys.ToList();
        public bool Contains(string path) => _files.ContainsKey(path);
        public string Baseline(string path) => _files.TryGetValue(path, out var entry) ? entry.Baseline : null;
        public bool WasCreated(string path) => _files.TryGetValue(path, out var entry) && entry.Created;

        /// <summary>Remembers the previous state; later calls for the same file are ignored.</summary>
        /// <param name="contents">null if the file does not exist yet.</param>
        public bool Remember(string path, string contents)
        {
            if (_files.ContainsKey(path)) return false;
            _files[path] = new Entry { Baseline = contents ?? "", Created = contents == null };
            return true;
        }

        public void Forget(string path) => _files.Remove(path);

        /// <summary>
        /// The next (or previous) change from a position, wrapping around at the end.
        /// Changes are ordered by file and line.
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

        /// <summary>Accepts a block. The file stops being pending when none is left.</summary>
        public void Keep(string path, string current, int index)
        {
            if (!_files.TryGetValue(path, out var entry)) return;
            var hunks = LineDiff.Compute(entry.Baseline, current);
            if (hunks == null || index < 0 || index >= hunks.Count) return;
            entry.Baseline = LineDiff.Apply(entry.Baseline, hunks, new[] { index });
            entry.Created = false;
            Trim(path, current);
        }

        /// <summary>Text of the file without the given block; the caller writes it.</summary>
        public string Undo(string path, string current, int index)
        {
            if (!_files.TryGetValue(path, out var entry)) return current;
            var hunks = LineDiff.Compute(entry.Baseline, current);
            if (hunks == null || index < 0 || index >= hunks.Count) return current;
            return LineDiff.Apply(entry.Baseline, hunks, Enumerable.Range(0, hunks.Count).Where(i => i != index).ToList());
        }

        /// <summary>Forgets the file if it no longer differs from the base.</summary>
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
