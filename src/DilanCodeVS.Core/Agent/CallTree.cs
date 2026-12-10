using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>A frame of a sampled call stack.</summary>
    public sealed class StackFrame
    {
        public string Module { get; set; }
        public string Function { get; set; }
        public string File { get; set; }
        public int Line { get; set; }
    }

    /// <summary>
    /// The call tree of a CPU profile, as a profiler shows it: the stacks sampled while the program ran, merged from the
    /// root, each node with the time spent in it and in what it called (total) and in its own code (self). Frames of the
    /// kernel and runs of frames without symbols are folded, so the tree shows the program's own code.
    /// </summary>
    public sealed class CallTree
    {
        public sealed class Node
        {
            public string Name { get; set; }
            public string Module { get; set; }
            public string File { get; set; }
            public int Line { get; set; }
            public int Total { get; set; }
            public int Self { get; set; }
            public Dictionary<string, Node> Children { get; } = new Dictionary<string, Node>(StringComparer.Ordinal);
        }

        public Node Root { get; } = new Node { Name = "(all)" };
        public int Samples { get; private set; }
        /// <summary>The time a sample stands for, in milliseconds.</summary>
        public double MsPerSample { get; set; } = 1;

        /// <summary>
        /// The modules of the program itself (by name, without extension), as Just My Code: frames of other modules (the
        /// system, the runtime, the test host) are one "[External Code]" node between the program's own. Null: all shown.
        /// </summary>
        public Func<string, bool> Own { get; set; }

        public const string External = "[External Code]";

        private string Display(StackFrame frame)
        {
            if (Own != null && !Own(frame.Module ?? "")) return External;
            return NameOf(frame);
        }

        /// <summary>The display name of a frame: module!function, folded for the kernel and frames without symbols.</summary>
        public static string NameOf(StackFrame frame)
        {
            var module = frame.Module ?? "?";
            if (module.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) || module.Equals("ntoskrnl", StringComparison.OrdinalIgnoreCase)
                || module.Equals("hal", StringComparison.OrdinalIgnoreCase))
                return "[kernel]";
            return string.IsNullOrEmpty(frame.Function) ? module + "!?" : module + "!" + frame.Function;
        }

        /// <summary>Adds one sample: its stack from the root (the thread start) to the leaf (where it was running).</summary>
        public void Add(IReadOnlyList<StackFrame> rootFirst)
        {
            if (rootFirst == null || rootFirst.Count == 0) return;
            Samples++;
            var node = Root;
            node.Total++;
            string previous = null;
            foreach (var frame in rootFirst)
            {
                var name = Display(frame);
                // A run of kernel frames, of frames of a module without symbols or of external code is one node.
                if (name == previous && (name == "[kernel]" || name == External || name.EndsWith("!?", StringComparison.Ordinal))) continue;
                previous = name;
                if (!node.Children.TryGetValue(name, out var child))
                    node.Children[name] = child = new Node { Name = name, Module = frame.Module, File = frame.File, Line = frame.Line };
                else if (child.File == null && frame.File != null) { child.File = frame.File; child.Line = frame.Line; }
                child.Total++;
                node = child;
            }
            node.Self++;
        }

        /// <summary>Every function with the time in its own code and the time it was on the stack (counted once per sample).</summary>
        public List<(string Name, string File, int Line, int Self, int Total)> Functions()
        {
            var self = new Dictionary<string, int>(StringComparer.Ordinal);
            var total = new Dictionary<string, int>(StringComparer.Ordinal);
            var where = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
            void Walk(Node node, HashSet<string> above)
            {
                foreach (var child in node.Children.Values)
                {
                    self[child.Name] = (self.TryGetValue(child.Name, out var s) ? s : 0) + child.Self;
                    // Recursion: a function already on the stack above is not counted again.
                    if (!above.Contains(child.Name))
                        total[child.Name] = (total.TryGetValue(child.Name, out var t) ? t : 0) + child.Total;
                    if (child.File != null && !where.ContainsKey(child.Name)) where[child.Name] = (child.File, child.Line);
                    var added = above.Add(child.Name);
                    Walk(child, above);
                    if (added) above.Remove(child.Name);
                }
            }
            Walk(Root, new HashSet<string>(StringComparer.Ordinal));
            return total.Select(p =>
            {
                where.TryGetValue(p.Key, out var w);
                return (p.Key, w.Item1, w.Item2, self.TryGetValue(p.Key, out var s) ? s : 0, p.Value);
            }).OrderByDescending(f => f.Item4).ThenByDescending(f => f.Item5).ToList();
        }

        private double Ms(int samples) => Math.Round(samples * MsPerSample, 1);

        /// <summary>
        /// The tree for the page: nodes below <paramref name="minFraction"/> of the samples are folded into "(other)" so a
        /// long run stays small enough to show.
        /// </summary>
        public JObject ToJson(double minFraction = 0.002, int maxDepth = 120)
        {
            var min = Math.Max(1, (int)(Samples * minFraction));
            JObject Convert(Node node, int depth)
            {
                var item = new JObject { ["name"] = node.Name, ["total"] = Ms(node.Total), ["self"] = Ms(node.Self) };
                if (node.File != null) { item["file"] = node.File; item["line"] = node.Line; }
                if (depth >= maxDepth || node.Children.Count == 0) return item;
                var children = new JArray();
                var other = 0;
                foreach (var child in node.Children.Values.OrderByDescending(c => c.Total))
                {
                    if (child.Total < min) { other += child.Total; continue; }
                    children.Add(Convert(child, depth + 1));
                }
                if (other > 0) children.Add(new JObject { ["name"] = "(other)", ["total"] = Ms(other), ["self"] = Ms(other) });
                if (children.Count > 0) item["children"] = children;
                return item;
            }
            return Convert(Root, 0);
        }

        /// <summary>The hottest path from the root: at each level the child that takes most of the time, while it takes a good part of it.</summary>
        public List<Node> HotPath()
        {
            var path = new List<Node>();
            var node = Root;
            while (node.Children.Count > 0)
            {
                var next = node.Children.Values.OrderByDescending(c => c.Total).First();
                if (next.Total * 5 < node.Total) break;
                path.Add(next);
                node = next;
            }
            return path;
        }

        /// <summary>A short text of the profile for the agent: the total, the hot path and the functions that take most time.</summary>
        public string Summary(Func<string, bool> own = null, int functions = 25)
        {
            var text = new StringBuilder();
            var culture = CultureInfo.InvariantCulture;
            text.AppendLine(string.Format(culture, "CPU time sampled: {0} ms ({1} samples). Time spent waiting (I/O, sleeps, locks) is not in it.", Ms(Root.Total), Samples));
            text.AppendLine("Hot path (total ms, % of all):");
            var depth = 0;
            foreach (var node in HotPath())
                text.AppendLine(string.Format(culture, "{0}{1}  {2} ms ({3:0}%){4}", new string(' ', Math.Min(depth++, 30) * 2), node.Name, Ms(node.Total),
                    100.0 * node.Total / Math.Max(1, Root.Total), node.File != null ? $"  [{node.File}:{node.Line}]" : ""));
            text.AppendLine("Functions with most time in their own code (self ms / total ms):");
            foreach (var f in Functions().Where(f => own == null || own(f.Name) || f.Self * 10 >= Root.Total).Take(functions))
                text.AppendLine(string.Format(culture, "{0}  {1} / {2}{3}", f.Name, Ms(f.Self), Ms(f.Total), f.File != null ? $"  [{f.File}:{f.Line}]" : ""));
            return text.ToString();
        }
    }
}
