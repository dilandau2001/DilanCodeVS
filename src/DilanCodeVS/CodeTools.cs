using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using DilanCodeVS.Core.Ide;
using NativeNavigation = DilanCodeVS.Core.Agent.NativeNavigation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Project = Microsoft.CodeAnalysis.Project;

namespace DilanCodeVS
{
    /// <summary>Semantic navigation (implementations, hierarchies, calls) and project graph.</summary>
    internal sealed partial class AgentTools
    {
        private IdeTool[] CodeTools() => new[]
        {
            new IdeTool("findImplementations", "Go To Implementation (Ctrl+F12): the bodies of a function or interface member (overrides too) and the " +
                "classes derived from a class. C#/VB with Roslyn; C/C++ in the solution's sources. symbolName can be \"Type::name\".", true,
                (a, ct) => ImplementationsAsync((string)a["symbolName"], (string)a["containingType"], ct),
                "symbolName:string!", "containingType:string"),
            new IdeTool("callHierarchy", "Find the callers of a method or property, up to a given depth (C#/VB with Roslyn; C/C++ in the solution's sources).", true,
                (a, ct) => CallersAsync((string)a["symbolName"], (string)a["containingType"], (int?)a["depth"] ?? 2, ct),
                "symbolName:string!", "containingType:string", "depth:integer"),
            new IdeTool("typeHierarchy", "Get the base types, interfaces and derived types of a type (C#/VB, Roslyn).", true,
                (a, ct) => TypeHierarchyAsync((string)a["typeName"], ct), "typeName:string!"),
            new IdeTool("getProjectGraph", "Get project-to-project references, package references and target outputs for every C#/VB project.", true,
                (a, ct) => ProjectGraphAsync(ct)),
        };

        private async System.Threading.Tasks.Task<List<ISymbol>> SelectAsync(string name, string containingType, CancellationToken ct) =>
            (await DeclarationsAsync(name, ct, true))
                .Where(s => containingType == null || s.ContainingType?.Name == containingType)
                .Take(5).ToList();

        private static JObject Symbol(ISymbol symbol) => new JObject
        {
            ["symbol"] = symbol.ToDisplayString(),
            ["kind"] = symbol.Kind.ToString(),
            ["declarations"] = new JArray(symbol.Locations.Where(l => l.IsInSource).Select(Describe)),
        };

        private async System.Threading.Tasks.Task<JToken> ImplementationsAsync(string name, string containingType, CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var solution = _workspace.CurrentSolution;
            var result = new JArray();
            foreach (var symbol in await SelectAsync(name, containingType, ct))
            {
                var found = new List<ISymbol>();
                found.AddRange(await SymbolFinder.FindImplementationsAsync(symbol, solution, null, ct));
                found.AddRange(await SymbolFinder.FindOverridesAsync(symbol, solution, null, ct));
                if (symbol is INamedTypeSymbol type && type.TypeKind == TypeKind.Class)
                    found.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, solution, null, ct));
                result.Add(new JObject
                {
                    ["symbol"] = symbol.ToDisplayString(),
                    ["implementations"] = new JArray(found.Distinct(SymbolEqualityComparer.Default).Take(60).Select(Symbol)),
                });
            }
            if (result.Count > 0) return result;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var files = GetSolutionIndex()?.Files;
            await System.Threading.Tasks.TaskScheduler.Default;
            var native = NativeNavigation.Implementations(files, name, containingType, 60, ct);
            return native.Count == 0 ? (JToken)result : new JObject
            {
                ["symbol"] = name,
                ["note"] = "C/C++: found in the solution's sources, as Go To Implementation (Ctrl+F12) lists them.",
                ["implementations"] = Hits(native),
            };
        }

        /// <summary>Hits of <see cref="NativeNavigation"/> as the tools return them.</summary>
        internal static JArray Hits(IEnumerable<NativeNavigation.Hit> hits) => new JArray(hits.Select(h =>
        {
            var item = new JObject { ["file"] = h.File, ["line"] = h.Line, ["kind"] = h.Kind, ["text"] = h.Text };
            if (h.In != null) item["in"] = h.In;
            if (h.Container != null) item["class"] = h.Container;
            return item;
        }));

        private async System.Threading.Tasks.Task<JToken> CallersAsync(string name, string containingType, int depth, CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var budget = 80;

            async System.Threading.Tasks.Task<JObject> NodeAsync(ISymbol symbol, int level)
            {
                var node = new JObject { ["symbol"] = symbol.ToDisplayString() };
                if (level <= 0 || !seen.Add(symbol)) return node;
                var callers = new JArray();
                foreach (var caller in (await SymbolFinder.FindCallersAsync(symbol, _workspace.CurrentSolution, ct)).Where(c => c.IsDirect))
                {
                    if (budget-- <= 0) break;
                    var child = await NodeAsync(caller.CallingSymbol, level - 1);
                    child["calls"] = new JArray(caller.Locations.Where(l => l.IsInSource).Take(5).Select(Describe));
                    callers.Add(child);
                }
                node["callers"] = callers;
                return node;
            }

            var result = new JArray();
            foreach (var symbol in await SelectAsync(name, containingType, ct))
                result.Add(await NodeAsync(symbol, Math.Max(1, Math.Min(depth, 5))));
            if (result.Count > 0) return result;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var files = GetSolutionIndex()?.Files;
            await System.Threading.Tasks.TaskScheduler.Default;
            return NativeCallers(files, name, containingType, Math.Max(1, Math.Min(depth, 3)), new HashSet<string>(), ct);
        }

        /// <summary>The callers of a C/C++ function, from the calls in the solution's sources, up to a depth.</summary>
        private static JObject NativeCallers(IReadOnlyList<string> files, string name, string containingType, int depth, HashSet<string> seen, CancellationToken ct)
        {
            var node = new JObject { ["symbol"] = containingType == null ? name : containingType + "::" + name };
            if (depth <= 0 || !seen.Add((string)node["symbol"])) return node;
            var callers = new JArray();
            foreach (var (function, calls) in NativeNavigation.Callers(files, name, containingType, ct).Take(30))
            {
                var (callerName, callerType) = NativeNavigation.Split(function, null);
                var child = NativeCallers(files, callerName, callerType, depth - 1, seen, ct);
                child["calls"] = Hits(calls.Take(5));
                callers.Add(child);
            }
            node["callers"] = callers;
            return node;
        }

        private async System.Threading.Tasks.Task<JToken> TypeHierarchyAsync(string typeName, CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var solution = _workspace.CurrentSolution;
            var result = new JArray();
            foreach (var type in (await DeclarationsAsync(typeName, ct, true)).OfType<INamedTypeSymbol>().Take(5))
            {
                var bases = new List<string>();
                for (var b = type.BaseType; b != null; b = b.BaseType) bases.Add(b.ToDisplayString());
                var derived = new List<ISymbol>();
                if (type.TypeKind == TypeKind.Interface)
                {
                    derived.AddRange(await SymbolFinder.FindDerivedInterfacesAsync(type, solution, true, null, ct));
                    derived.AddRange(await SymbolFinder.FindImplementationsAsync(type, solution, true, null, ct));
                }
                else derived.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, solution, true, null, ct));
                var item = Symbol(type);
                item["baseTypes"] = new JArray(bases);
                item["interfaces"] = new JArray(type.AllInterfaces.Select(i => i.ToDisplayString()));
                item["derived"] = new JArray(derived.Take(60).Select(Symbol));
                result.Add(item);
            }
            return result;
        }

        private async System.Threading.Tasks.Task<JToken> ProjectGraphAsync(CancellationToken ct)
        {
            await System.Threading.Tasks.TaskScheduler.Default;
            var solution = _workspace.CurrentSolution;
            return new JArray(solution.Projects.Select(p => new JObject
            {
                ["name"] = p.Name,
                ["path"] = p.FilePath,
                ["language"] = p.Language,
                ["output"] = p.OutputFilePath,
                ["documents"] = p.Documents.Count(),
                ["analyzers"] = p.AnalyzerReferences.Count,
                ["projectReferences"] = new JArray(p.ProjectReferences.Select(r => solution.GetProject(r.ProjectId)?.Name)),
                ["packageReferences"] = PackageReferences(p),
            }));
        }

        private static JArray PackageReferences(Project project)
        {
            var result = new JArray();
            if (project.FilePath == null || !File.Exists(project.FilePath)) return result;
            try
            {
                foreach (var reference in XDocument.Load(project.FilePath).Descendants().Where(e => e.Name.LocalName == "PackageReference"))
                    result.Add($"{(string)reference.Attribute("Include")} {(string)reference.Attribute("Version")}".Trim());
            }
            catch (System.Xml.XmlException) { }
            return result;
        }
    }
}
