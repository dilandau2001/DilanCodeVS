using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;
using TaskScheduler = System.Threading.Tasks.TaskScheduler;

namespace ClaudeCodeVS
{
    /// <summary>Referencias con # en el cuadro de texto: símbolos y contexto de Visual Studio.</summary>
    internal sealed partial class ChatControl
    {
        private static readonly (string name, string detail)[] Contexts =
        {
            ("errors", "Current errors and warnings"),
            ("solution", "Projects and configuration"),
            ("tests", "Unit tests in the solution"),
            ("output", "Last lines of the Output window"),
            ("changes", "Uncommitted git diff"),
        };

        private async Task SearchReferencesAsync(string query, int seq)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var root = _package.Host.WorkspaceFolder;
            var components = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
            var solution = components.GetService<VisualStudioWorkspace>().CurrentSolution;

            var found = Contexts.Where(c => c.name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .Select(c => new { label = "#" + c.name, detail = c.detail, insert = "#" + c.name }).ToList();

            if (query.Length >= 2)
            {
                await TaskScheduler.Default;
                foreach (var project in solution.Projects)
                {
                    foreach (var symbol in await SymbolFinder.FindSourceDeclarationsWithPatternAsync(project, query))
                    {
                        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
                        if (location == null) continue;
                        var span = location.GetLineSpan();
                        var path = root != null && span.Path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)
                            ? span.Path.Substring(root.Length + 1).Replace('\\', '/') : span.Path;
                        var mention = $"@{(path.Contains(" ") ? "\"" + path + "\"" : path)}#L{span.StartLinePosition.Line + 1}";
                        found.Add(new { label = symbol.Name, detail = symbol.ToDisplayString(), insert = $"`{symbol.Name}` ({mention})" });
                        if (found.Count >= 25) break;
                    }
                    if (found.Count >= 25) break;
                }
            }
            Post("references", new { seq, items = found });
        }

        /// <summary>Contenido de los #contextos presentes en el mensaje.</summary>
        private async System.Threading.Tasks.Task<List<string>> ExpandReferencesAsync(string text)
        {
            var blocks = new List<string>();
            foreach (var (name, _) in Contexts)
            {
                if (!Regex.IsMatch(text, $@"(^|\s)#{name}\b", RegexOptions.IgnoreCase)) continue;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                string content;
                try
                {
                    switch (name)
                    {
                        case "errors":
                        {
                            var files = await _package.Host.GetDiagnosticsAsync(null);
                            content = string.Join("\n", files.SelectMany(f => f.Diagnostics.Select(d => $"{f.FilePath}({d.Line + 1}): {d.Severity}: {d.Message}")).Take(100));
                            break;
                        }
                        case "changes":
                        {
                            var folder = _package.Host.WorkspaceFolder;
                            // git puede ejecutar configuración del repositorio: solo en carpetas de confianza.
                            content = folder != null && ConfirmTrust(folder) ? (await RunAsync("git.exe", "diff HEAD", folder, false)).output : "";
                            break;
                        }
                        default:
                        {
                            var tool = name == "solution" ? "getSolutionInfo" : name == "tests" ? "listTests" : "readOutput";
                            var value = await _package.Server.Tools.First(t => t.Name == tool).InvokeAsync(new JObject(), _package.DisposalToken);
                            content = value.Type == JTokenType.String ? (string)value : value.ToString(Formatting.None);
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is System.ComponentModel.Win32Exception)
                {
                    content = "Not available: " + ex.Message;
                }
                if (string.IsNullOrWhiteSpace(content)) content = "(empty)";
                if (content.Length > 30000) content = content.Substring(0, 30000) + "\n[truncated]";
                blocks.Add($"<ide_context name=\"{name}\">\n{content}\n</ide_context>");
            }
            return blocks;
        }
    }
}
