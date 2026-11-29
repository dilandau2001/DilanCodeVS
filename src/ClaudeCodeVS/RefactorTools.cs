using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ClaudeCodeVS.Core.Ide;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using Solution = Microsoft.CodeAnalysis.Solution;

namespace ClaudeCodeVS
{
    /// <summary>Cambios con las herramientas del IDE: renombrar, dar formato y añadir ficheros al proyecto.</summary>
    internal sealed partial class AgentTools
    {
        private IdeTool[] RefactorTools() => new[]
        {
            new IdeTool("renameSymbol",
                "Rename a C#/VB type or member everywhere it is used (Roslyn rename). Safer than editing text. containingType disambiguates.",
                false, (a, ct) => RenameAsync((string)a["symbolName"], (string)a["containingType"], (string)a["newName"], ct),
                "symbolName:string!", "newName:string!", "containingType:string"),
            new IdeTool("formatDocument", "Format a C#/VB file with the solution's code style and sort its using directives.", false,
                (a, ct) => FormatAsync((string)a["filePath"], ct), "filePath:string!"),
            new IdeTool("addFileToProject", "Add an existing file to a project. Needed for non-SDK-style projects and VSIX content.", false,
                (a, ct) => AddFileAsync((string)a["projectName"], (string)a["filePath"]), "projectName:string!", "filePath:string!"),
        };

        private async System.Threading.Tasks.Task<JToken> RenameAsync(string name, string containingType, string newName, CancellationToken ct)
        {
            return await ApplyAsync(async solution =>
            {
                // El símbolo se busca en la misma instantánea que se va a modificar.
                var symbols = await SelectAsync(name, containingType, ct);
                if (symbols.Count == 0) throw new ArgumentException("Symbol not found: " + name);
                if (symbols.Count > 1)
                    throw new ArgumentException("Ambiguous; pass containingType. Matches: " + string.Join(", ", symbols.Select(s => s.ToDisplayString())));
                return await Renamer.RenameSymbolAsync(solution, symbols[0], new SymbolRenameOptions(), newName, ct);
            }, ct);
        }

        private async System.Threading.Tasks.Task<JToken> FormatAsync(string filePath, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var path = Path.GetFullPath(Path.Combine(_host.WorkspaceFolder ?? "", filePath));
            await System.Threading.Tasks.TaskScheduler.Default;
            return await ApplyAsync(async solution =>
            {
                var id = solution.GetDocumentIdsWithFilePath(path).FirstOrDefault()
                    ?? throw new ArgumentException("The file is not part of a C#/VB project: " + path);
                var document = await Formatter.OrganizeImportsAsync(solution.GetDocument(id), ct);
                document = await Formatter.FormatAsync(document, cancellationToken: ct);
                return document.Project.Solution;
            }, ct);
        }

        /// <summary>Aplica los cambios dejándolos pendientes de revisar, como cualquier otra edición de Claude.</summary>
        private async System.Threading.Tasks.Task<JToken> ApplyAsync(Func<Solution, System.Threading.Tasks.Task<Solution>> change, CancellationToken ct)
        {
            // Visual Studio puede actualizar la solución mientras se calcula (al cargar, al analizar): se reintenta.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await System.Threading.Tasks.TaskScheduler.Default;
                var before = _workspace.CurrentSolution;
                var paths = await TryApplyAsync(before, await change(before), ct);
                if (paths != null) return new JObject { ["changedFiles"] = new JArray(paths) };
                await System.Threading.Tasks.Task.Delay(1000, ct);
            }
            throw new InvalidOperationException("The solution keeps changing; try again in a moment.");
        }

        /// <returns>Los ficheros cambiados, o null si la solución ya no es la de partida.</returns>
        private async System.Threading.Tasks.Task<List<string>> TryApplyAsync(Solution before, Solution after, CancellationToken ct)
        {
            var paths = after.GetChanges(before).GetProjectChanges()
                .SelectMany(p => p.GetChangedDocuments())
                .Select(id => before.GetDocument(id)?.FilePath)
                .Where(p => p != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var path in paths) await ChangeReview.Instance.CaptureAsync(path);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            if (paths.Count > 0 && !_workspace.TryApplyChanges(after)) return null;
            _host.SaveAll();
            ChangeReview.Instance.Refresh();
            return paths;
        }

        private async System.Threading.Tasks.Task<JToken> AddFileAsync(string projectName, string filePath)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            return AddFile(projectName, filePath);
        }

        private JToken AddFile(string projectName, string filePath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _host.WorkspaceFolder ?? throw new InvalidOperationException("No solution or folder is open.");
            var path = Path.GetFullPath(Path.Combine(folder, filePath));
            if (!File.Exists(path)) throw new FileNotFoundException("The file does not exist: " + path);
            if (!path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only files inside the solution folder can be added.");
            foreach (var project in Projects())
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (project.Name != projectName) continue;
                project.ProjectItems.AddFromFile(path);
                project.Save();
                return new JObject { ["added"] = path, ["project"] = projectName };
            }
            throw new ArgumentException("Project not found: " + projectName);
        }
    }
}
