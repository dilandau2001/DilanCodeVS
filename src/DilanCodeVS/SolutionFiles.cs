using System;
using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core.Agent;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using Project = EnvDTE.Project;

namespace DilanCodeVS
{
    /// <summary>
    /// The files of the solution as Solution Explorer shows them, for the agent's tools: the projects (C#, C++,
    /// any kind) and their items, the solution items and the open documents. Kept for a minute; the project files
    /// are read in the background.
    /// </summary>
    internal sealed partial class AgentTools
    {
        private readonly object _indexGate = new object();
        private SolutionIndex _index;
        private string _indexKey;
        private DateTime _indexTime;

        /// <summary>The index of the open solution, built again when the projects change or it is older than a minute. Any thread.</summary>
        internal SolutionIndex GetSolutionIndex()
        {
            lock (_indexGate)
                if (_index != null && DateTime.UtcNow - _indexTime < TimeSpan.FromMinutes(1)) return _index;

            // The list of projects needs the UI thread; reading the project files does not.
            var (folder, projects, extra) = ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                return SolutionParts();
            });
            if (folder == null) return null;
            var key = folder + "|" + string.Join("|", projects);
            lock (_indexGate)
                if (_index != null && key == _indexKey && DateTime.UtcNow - _indexTime < TimeSpan.FromMinutes(5))
                {
                    _indexTime = DateTime.UtcNow;
                    return _index;
                }
            var index = new Core.Agent.SolutionIndex(folder, projects, extra);
            lock (_indexGate)
            {
                _index = index;
                _indexKey = key;
                _indexTime = DateTime.UtcNow;
            }
            return index;
        }

        /// <summary>The solution folder, the project files and the files that are not in a project (solution items, open documents).</summary>
        private (string Folder, List<string> Projects, List<string> Extra) SolutionParts()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = _host.WorkspaceFolder;
            var projects = new List<string>();
            var extra = new List<string>();
            if (folder == null) return (null, projects, extra);
            try
            {
                if (_dte.Solution.IsOpen)
                {
                    foreach (Project project in _dte.Solution.Projects) Collect(project, projects, extra);
                    foreach (Document document in _dte.Documents)
                    {
                        var path = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return document.FullName; });
                        if (!string.IsNullOrEmpty(path)) extra.Add(path);
                    }
                }
            }
            catch (Exception) { /* what was collected */ }
            return (folder, projects.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), extra);
        }

        private static void Collect(Project project, List<string> projects, List<string> extra)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (project == null) return;
            var kind = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return project.Kind; });
            if (kind == EnvDTE80.ProjectKinds.vsProjectKindSolutionFolder || kind == EnvDTE.Constants.vsProjectKindMisc)
            {
                // Solution folders hold projects and solution items; Miscellaneous Files holds loose files.
                foreach (ProjectItem item in project.ProjectItems)
                {
                    if (item.SubProject != null) Collect(item.SubProject, projects, extra);
                    else
                        for (short i = 1; i <= Math.Max((short)1, item.FileCount); i++)
                        {
                            var index = i;
                            var file = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return item.FileNames[index]; });
                            if (!string.IsNullOrEmpty(file)) extra.Add(file);
                        }
                }
                return;
            }
            var path = Property(() => { ThreadHelper.ThrowIfNotOnUIThread(); return project.FullName; });
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path)) projects.Add(path);
        }
    }
}
