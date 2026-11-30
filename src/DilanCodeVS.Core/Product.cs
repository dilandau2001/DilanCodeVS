using System;
using System.IO;

namespace DilanCodeVS.Core
{
    /// <summary>
    /// Name of the extension in the interface and folder where it keeps its data. The extension is called Dilan
    /// because it can work with other models besides Claude; "Claude" is only used for the Claude provider.
    /// </summary>
    public static class Product
    {
        /// <summary>Name shown in menus, windows and messages.</summary>
        public const string Name = "Dilan";

        /// <summary>Name shown for the extension itself.</summary>
        public const string FullName = "Dilan Code";

        private static readonly object Sync = new object();
        private static string _dataFolder;

        /// <summary>%LOCALAPPDATA%\DilanCodeVS.</summary>
        public static string DataFolder
        {
            get
            {
                lock (Sync)
                {
                    return _dataFolder ?? (_dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DilanCodeVS"));
                }
            }
        }

        /// <summary>
        /// Before the rename the data was in %LOCALAPPDATA%\ClaudeCodeVS: voice models, conversations of other
        /// providers and panel state. The extension calls this once when it starts (not on first use, so the
        /// tests never move the data of the computer they run on).
        /// </summary>
        public static void MigrateOldData() => Migrate(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        /// <summary>
        /// Moves each file and folder of ClaudeCodeVS into DilanCodeVS unless it already exists there.
        /// What cannot be moved (in use by another Visual Studio) stays and is tried again next time.
        /// </summary>
        /// <returns>The DilanCodeVS folder.</returns>
        internal static string Migrate(string parent)
        {
            var folder = Path.Combine(parent, "DilanCodeVS");
            var old = Path.Combine(parent, "ClaudeCodeVS");
            if (!Directory.Exists(old)) return folder;
            try
            {
                if (!Directory.Exists(folder))
                {
                    Directory.Move(old, folder);
                    return folder;
                }
                Merge(old, folder);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return folder;
        }

        /// <summary>Moves into target what it does not have yet, folder by folder. Files already there win.</summary>
        private static void Merge(string source, string target)
        {
            foreach (var entry in Directory.GetFileSystemEntries(source))
            {
                var destination = Path.Combine(target, Path.GetFileName(entry));
                try
                {
                    if (Directory.Exists(entry))
                    {
                        if (!Directory.Exists(destination) && !File.Exists(destination)) Directory.Move(entry, destination);
                        else if (Directory.Exists(destination)) Merge(entry, destination);
                    }
                    else if (!File.Exists(destination) && !Directory.Exists(destination)) File.Move(entry, destination);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
            try { if (Directory.GetFileSystemEntries(source).Length == 0) Directory.Delete(source); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>A subfolder of the data folder.</summary>
        public static string DataPath(params string[] parts)
        {
            var path = DataFolder;
            foreach (var part in parts) path = Path.Combine(path, part);
            return path;
        }
    }
}
