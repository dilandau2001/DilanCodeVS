using System.Linq;
using Newtonsoft.Json.Linq;

namespace ClaudeCodeVS.Core.Ide
{
    internal static class IdeToolCatalog
    {
        public static JArray Describe() => new JArray(
            Tool("openFile", "Open a file in the editor and optionally select a range of text", new[] { "filePath" },
                "filePath:string", "preview:boolean", "startText:string", "endText:string", "selectToEndOfLine:boolean", "makeFrontmost:boolean"),
            Tool("openDiff", "Open a diff view and wait for the user to accept or reject it",
                new[] { "old_file_path", "new_file_path", "new_file_contents", "tab_name" },
                "old_file_path:string", "new_file_path:string", "new_file_contents:string", "tab_name:string"),
            Tool("getCurrentSelection", "Get the current text selection in the active editor", new string[0]),
            Tool("getLatestSelection", "Get the most recent text selection", new string[0]),
            Tool("getOpenEditors", "Get information about currently open editors", new string[0]),
            Tool("getWorkspaceFolders", "Get all workspace folders currently open in the IDE", new string[0]),
            Tool("getDiagnostics", "Get language diagnostics from the IDE (Error List)", new string[0], "uri:string"),
            Tool("checkDocumentDirty", "Check if a document has unsaved changes", new[] { "filePath" }, "filePath:string"),
            Tool("saveDocument", "Save a document with unsaved changes", new[] { "filePath" }, "filePath:string"),
            Tool("close_tab", "Close a diff tab by name", new[] { "tab_name" }, "tab_name:string"),
            Tool("closeAllDiffTabs", "Close all diff tabs", new string[0]));

        internal static JObject Tool(string name, string description, string[] required, params string[] properties) => new JObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject(properties.Select(p => p.Split(':'))
                    .Select(p => new JProperty(p[0], new JObject { ["type"] = p[1] }))),
                ["required"] = new JArray(required.Cast<object>().ToArray()),
            },
        };
    }
}
