using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClaudeCodeVS.Core.Cli
{
    public static class ClaudeLocator
    {
        /// <summary>Ruta configurada, PATH, instalación nativa, npm o el binario incluido en la extensión de VS Code.</summary>
        public static string Find(string configuredPath = null)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath))
                return File.Exists(configuredPath) ? configuredPath : null;
            return Candidates().FirstOrDefault(File.Exists);
        }

        private static IEnumerable<string> Candidates()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                // Solo rutas absolutas: una entrada como "." ejecutaría un claude.exe de la solución abierta.
                if (dir.Trim().Length == 0 || dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(dir.Trim())) continue;
                yield return Path.Combine(dir.Trim(), "claude.exe");
                yield return Path.Combine(dir.Trim(), "claude.cmd");
            }
            yield return Path.Combine(home, ".local", "bin", "claude.exe");
            yield return Path.Combine(appData, "npm", "claude.cmd");

            var extensions = Path.Combine(home, ".vscode", "extensions");
            if (!Directory.Exists(extensions)) yield break;
            var newestFirst = Directory.GetDirectories(extensions, "anthropic.claude-code-*")
                .OrderByDescending(ExtensionVersion);
            foreach (var dir in newestFirst)
                yield return Path.Combine(dir, "resources", "native-binary", "claude.exe");
        }

        internal static Version ExtensionVersion(string directory)
        {
            var name = Path.GetFileName(directory).Substring("anthropic.claude-code-".Length);
            return Version.TryParse(name.Split('-')[0], out var version) ? version : new Version(0, 0);
        }
    }
}
