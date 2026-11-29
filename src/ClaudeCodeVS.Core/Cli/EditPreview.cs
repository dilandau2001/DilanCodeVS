using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace ClaudeCodeVS.Core.Cli
{
    /// <summary>Calcula cómo quedaría un fichero si se permite una herramienta de edición.</summary>
    public sealed class EditPreview
    {
        public string FilePath { get; private set; }
        public string Original { get; private set; }
        public string Proposed { get; private set; }

        /// <summary>null si la herramienta no edita ficheros o la edición no se puede reproducir.</summary>
        public static EditPreview TryCreate(string toolName, JObject input, Func<string, string> readFile = null)
        {
            var path = (string)input?["file_path"];
            if (string.IsNullOrEmpty(path)) return null;
            readFile = readFile ?? (p => File.Exists(p) ? File.ReadAllText(p) : "");

            if (toolName != "Write" && toolName != "Edit" && toolName != "MultiEdit") return null;
            var original = readFile(path);
            string proposed;
            if (toolName == "Write")
            {
                proposed = (string)input["content"] ?? "";
            }
            else
            {
                proposed = original;
                var edits = toolName == "MultiEdit" ? input["edits"] as JArray : new JArray(input);
                if (edits == null) return null;
                foreach (var edit in edits)
                {
                    proposed = Apply(proposed, (string)edit["old_string"], (string)edit["new_string"], (bool?)edit["replace_all"] ?? false);
                    if (proposed == null) return null;
                }
            }
            return new EditPreview { FilePath = path, Original = original, Proposed = proposed };
        }

        /// <summary>
        /// Si el usuario modificó la propuesta en el diff, devuelve una entrada que produce su versión;
        /// si no la tocó, devuelve null (se usa la entrada original).
        /// </summary>
        public JObject InputFor(string toolName, JObject input, string finalContents)
        {
            if (finalContents == null || Normalize(finalContents) == Normalize(Proposed)) return null;
            var updated = (JObject)input.DeepClone();
            if (toolName == "Write")
            {
                updated["content"] = finalContents;
            }
            else if (toolName == "Edit" && Original.Length > 0)
            {
                updated["old_string"] = Original;
                updated["new_string"] = finalContents;
                updated["replace_all"] = false;
            }
            else if (toolName == "MultiEdit" && Original.Length > 0)
            {
                updated["edits"] = new JArray(new JObject { ["old_string"] = Original, ["new_string"] = finalContents });
            }
            else
            {
                return null;
            }
            return updated;
        }

        private static string Normalize(string text) => text.Replace("\r\n", "\n");

        // El CLI envía los fragmentos con LF aunque el fichero use CRLF.
        private static string Apply(string text, string oldValue, string newValue, bool all)
        {
            if (oldValue == null || newValue == null) return null;
            if (oldValue.Length == 0) return text.Length == 0 ? newValue : null;
            if (text.IndexOf(oldValue, StringComparison.Ordinal) < 0 && text.Contains("\r\n"))
            {
                oldValue = Normalize(oldValue).Replace("\n", "\r\n");
                newValue = Normalize(newValue).Replace("\n", "\r\n");
            }
            var index = text.IndexOf(oldValue, StringComparison.Ordinal);
            if (index < 0) return null;
            return all
                ? text.Replace(oldValue, newValue)
                : text.Substring(0, index) + newValue + text.Substring(index + oldValue.Length);
        }
    }
}
