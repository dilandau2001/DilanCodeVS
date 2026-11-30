using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace DilanCodeVS.Core.Cli
{
    public sealed class Customization
    {
        /// <summary>skill, agent, command or rule.</summary>
        public string Kind { get; set; }
        /// <summary>user or project.</summary>
        public string Scope { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public bool Enabled { get; set; }
    }

    /// <summary>
    /// Skills, agents, commands and rules in ~/.claude and in the project's .claude. Disabling renames the
    /// file with ".off" so Claude Code does not load it; removing moves it to a folder, without deleting.
    /// </summary>
    public static class Customizations
    {
        private const string Off = ".off";
        private static readonly (string kind, string folder)[] Kinds =
            { ("skill", "skills"), ("agent", "agents"), ("command", "commands"), ("rule", "rules") };

        public static IReadOnlyList<Customization> List(string userRoot, string projectRoot)
        {
            var result = new List<Customization>();
            foreach (var (scope, root) in new[] { ("user", userRoot), ("project", projectRoot) })
            {
                if (root == null) continue;
                foreach (var (kind, folder) in Kinds)
                {
                    var directory = System.IO.Path.Combine(root, folder);
                    if (!Directory.Exists(directory)) continue;
                    if (kind == "skill")
                    {
                        foreach (var skill in Directory.GetDirectories(directory))
                        {
                            var file = System.IO.Path.Combine(skill, "SKILL.md");
                            var enabled = File.Exists(file);
                            if (!enabled) file += Off;
                            if (!File.Exists(file)) continue;
                            result.Add(new Customization { Kind = kind, Scope = scope, Name = System.IO.Path.GetFileName(skill), Path = file, Enabled = enabled });
                        }
                    }
                    else
                    {
                        foreach (var file in Directory.GetFiles(directory))
                        {
                            var enabled = file.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
                            if (!enabled && !file.EndsWith(".md" + Off, StringComparison.OrdinalIgnoreCase)) continue;
                            var name = System.IO.Path.GetFileName(file);
                            name = name.Substring(0, name.Length - (enabled ? 3 : 3 + Off.Length));
                            result.Add(new Customization { Kind = kind, Scope = scope, Name = name, Path = file, Enabled = enabled });
                        }
                    }
                }
            }
            return result;
        }

        /// <returns>The new path.</returns>
        public static string SetEnabled(string path, bool enabled)
        {
            var off = path.EndsWith(Off, StringComparison.OrdinalIgnoreCase);
            if (enabled != off) return path;
            var target = enabled ? path.Substring(0, path.Length - Off.Length) : path + Off;
            File.Move(path, target);
            return target;
        }

        /// <summary>Moves a skill (its folder) or a file to <paramref name="trash"/>.</summary>
        public static string Remove(Customization item, string trash)
        {
            var target = System.IO.Path.Combine(trash, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(target);
            if (item.Kind == "skill")
            {
                var folder = System.IO.Path.GetDirectoryName(item.Path);
                var moved = System.IO.Path.Combine(target, System.IO.Path.GetFileName(folder));
                CopyDirectory(folder, moved);
                Directory.Delete(folder, true);
                return moved;
            }
            var file = System.IO.Path.Combine(target, System.IO.Path.GetFileName(item.Path));
            File.Copy(item.Path, file);
            File.Delete(item.Path);
            return file;
        }

        /// <summary>Installs a skill from a folder or a .zip that contains SKILL.md.</summary>
        public static string InstallSkill(string source, string root)
        {
            string staging = null;
            try
            {
                if (File.Exists(source))
                {
                    if (!source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Choose a folder or a .zip file.");
                    // ExtractToDirectory rejects the entries that escape the folder.
                    staging = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "claude-vs-skill-" + Guid.NewGuid().ToString("N"));
                    ZipFile.ExtractToDirectory(source, staging);
                    var inner = Directory.GetDirectories(staging);
                    var single = !File.Exists(System.IO.Path.Combine(staging, "SKILL.md")) && inner.Length == 1;
                    return Install(single ? inner[0] : staging, single ? System.IO.Path.GetFileName(inner[0]) : System.IO.Path.GetFileNameWithoutExtension(source), root);
                }
                return Install(source, new DirectoryInfo(source).Name, root);
            }
            finally
            {
                if (staging != null && Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        private static string Install(string folder, string name, string root)
        {
            if (!File.Exists(System.IO.Path.Combine(folder, "SKILL.md")))
                throw new InvalidDataException("There is no SKILL.md in it.");
            var target = System.IO.Path.Combine(root, "skills", name);
            if (Directory.Exists(target)) throw new IOException("A skill with that name already exists: " + name);
            CopyDirectory(folder, target);
            return target;
        }

        private static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from)) File.Copy(file, System.IO.Path.Combine(to, System.IO.Path.GetFileName(file)));
            foreach (var child in Directory.GetDirectories(from).Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0))
                CopyDirectory(child, System.IO.Path.Combine(to, System.IO.Path.GetFileName(child)));
        }
    }
}
