using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>A command or subagent that runs in the background while the conversation goes on.</summary>
    public sealed class BackgroundTask
    {
        private readonly StringBuilder _output = new StringBuilder();
        private readonly TaskCompletionSource<bool> _done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _read;

        public string Id { get; set; }
        /// <summary>local_bash or local_agent, as the CLI names them.</summary>
        public string Type { get; set; }
        public string Description { get; set; }
        /// <summary>running, completed, failed or killed.</summary>
        public string Status { get; private set; } = "running";
        public int ToolUses { get; set; }
        public string LastTool { get; set; }
        public Action Cancel { get; set; }
        public Task Completion => _done.Task;

        public void Append(string text) { lock (_output) _output.Append(text); }

        public string Output { get { lock (_output) return _output.ToString(); } }

        /// <summary>The output since the previous call.</summary>
        public string ReadNew()
        {
            lock (_output)
            {
                var text = _output.ToString(_read, _output.Length - _read);
                _read = _output.Length;
                return text;
            }
        }

        public void Finish(string status)
        {
            if (Status == "running") Status = status;
            _done.TrySetResult(true);
        }
    }

    /// <summary>WebFetch, NotebookEdit and the tools that read and stop background tasks.</summary>
    public static class MoreTools
    {
        private const int MaxPage = 5 * 1024 * 1024;

        public static IReadOnlyList<AgentTool> All() => new[]
        {
            new AgentTool("WebFetch",
                "Download a web page (http or https, also intranet addresses) and answer prompt about its contents. Returns the answer, or the page as text when no prompt is given.",
                ToolKind.Execute, AgentTool.SchemaOf("url:string!", "prompt:string:What to extract from the page"), WebFetchAsync),
            new AgentTool("NotebookEdit",
                "Change a cell of a Jupyter notebook (.ipynb). edit_mode: replace (default), insert (new cell after cell_id, or first) or delete. cell_type: code or markdown.",
                ToolKind.Edit, AgentTool.SchemaOf("notebook_path:string!", "new_source:string!", "cell_id:string", "cell_type:string", "edit_mode:string"), NotebookEditAsync),
            new AgentTool("TaskOutput",
                "Read the output of a background command or agent: what it printed since the last call and whether it finished. block waits for it to finish (up to timeout ms, default 30000).",
                ToolKind.Read, AgentTool.SchemaOf("task_id:string!", "block:boolean", "timeout:integer"), TaskOutputAsync),
            new AgentTool("TaskStop",
                "Stop a background command or agent.",
                ToolKind.Read, AgentTool.SchemaOf("task_id:string!"), (input, context, ct) =>
                {
                    if (!context.Background.TryGetValue((string)input["task_id"] ?? "", out var task)) return Task.FromResult(ToolResult.Error("There is no task with that ID."));
                    // Killed first: the process exits at once and its exit would say "failed".
                    task.Finish("killed");
                    task.Cancel?.Invoke();
                    context.TaskChanged?.Invoke(task, "task_notification");
                    return Task.FromResult(new ToolResult("Stopped " + task.Id + "."));
                }),
        };

        // ---------- background tasks ----------

        private static async Task<ToolResult> TaskOutputAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            if (!context.Background.TryGetValue((string)input["task_id"] ?? "", out var task)) return ToolResult.Error("There is no task with that ID.");
            if ((bool?)input["block"] != false && task.Status == "running")
            {
                var timeout = Math.Max(0, Math.Min((int?)input["timeout"] ?? 30000, 600000));
                await Task.WhenAny(task.Completion, Task.Delay(timeout, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            var output = task.ReadNew().TrimEnd();
            return new ToolResult($"Status: {task.Status}\n" + (output.Length == 0 ? "(no new output)" : BuiltinTools.Shorten(output)));
        }

        // ---------- WebFetch ----------

        private static async Task<ToolResult> WebFetchAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            if (!Uri.TryCreate((string)input["url"], UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return ToolResult.Error("url must be an http or https address.");
            string body, type;
            using (var handler = DilanCodeVS.Core.Providers.ProxySettings.InternetHandler())
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; DilanCodeVS)");
                using (var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode) return ToolResult.Error($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                    if (response.Content.Headers.ContentLength > MaxPage) return ToolResult.Error("The page is larger than 5 MB.");
                    type = response.Content.Headers.ContentType?.MediaType ?? "";
                    if (type.StartsWith("image/") || type == "application/pdf" || type == "application/octet-stream" || type.StartsWith("application/zip"))
                        return ToolResult.Error("That address is not a text page (" + type + ").");
                    body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (response.RequestMessage.RequestUri.Host != uri.Host)
                        body = "(Redirected to " + response.RequestMessage.RequestUri + ")\n" + body;
                }
            }
            var text = type.Contains("html") || body.TrimStart().StartsWith("<") ? HtmlToText(body) : body;
            text = text.Length > 100000 ? text.Substring(0, 100000) + "\n[truncated]" : text;
            var prompt = (string)input["prompt"];
            if (string.IsNullOrWhiteSpace(prompt) || context.Summarize == null) return new ToolResult(BuiltinTools.Shorten(text));
            var answer = await context.Summarize(
                "Answer the request about this web page using only its contents. Quote little; be concise.",
                $"Web page {uri}:\n\n{text}\n\nRequest: {prompt}", ct).ConfigureAwait(false);
            return new ToolResult(answer);
        }

        public static string HtmlToText(string html)
        {
            var text = Regex.Replace(html, @"<(script|style|noscript|svg|head|template)\b[^>]*>.*?</\1\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            text = Regex.Replace(text, @"<!--.*?-->", "", RegexOptions.Singleline);
            text = Regex.Replace(text, @"<a\b[^>]*href\s*=\s*[""']([^""'#][^""']*)[""'][^>]*>(.*?)</a>", m =>
            {
                var label = Regex.Replace(m.Groups[2].Value, "<[^>]+>", "").Trim();
                return label.Length == 0 ? "" : $"{label} ({m.Groups[1].Value})";
            }, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            text = Regex.Replace(text, @"<h([1-6])\b[^>]*>", m => "\n\n" + new string('#', int.Parse(m.Groups[1].Value)) + " ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<li\b[^>]*>", "\n- ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<(br|/p|/div|/tr|/h[1-6]|/li|/pre|/table|/section|/article)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<(td|th)\b[^>]*>", " | ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, "<[^>]+>", "");
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"[ \t ]+", " ");
            text = Regex.Replace(text, @"\s*\n\s*(\n\s*)+", "\n\n");
            return text.Trim();
        }

        // ---------- NotebookEdit ----------

        private static async Task<ToolResult> NotebookEditAsync(JObject input, ToolContext context, CancellationToken ct)
        {
            var path = BuiltinTools.Resolve(context, (string)input["notebook_path"]);
            if (!File.Exists(path)) return ToolResult.Error("Notebook not found: " + path);
            if (!context.ReadFiles.Contains(path)) return ToolResult.Error("Read the notebook before editing it.");
            var notebook = JObject.Parse(File.ReadAllText(path));
            var cells = notebook["cells"] as JArray ?? new JArray();
            var mode = (string)input["edit_mode"] ?? "replace";
            var id = (string)input["cell_id"];
            var index = id == null ? -1 : FindCell(cells, id);
            if (id != null && index < 0) return ToolResult.Error("There is no cell " + id + ". Cells have an id, or use cell-N with N from 0.");
            var source = new JArray(Lines((string)input["new_source"] ?? ""));
            switch (mode)
            {
                case "delete":
                    if (index < 0) return ToolResult.Error("cell_id is required to delete a cell.");
                    cells.RemoveAt(index);
                    break;
                case "insert":
                {
                    var type = (string)input["cell_type"] ?? "code";
                    var cell = new JObject { ["cell_type"] = type, ["id"] = Guid.NewGuid().ToString("N").Substring(0, 8), ["metadata"] = new JObject(), ["source"] = source };
                    if (type == "code") { cell["outputs"] = new JArray(); cell["execution_count"] = null; }
                    cells.Insert(index + 1, cell);
                    break;
                }
                default:
                {
                    if (index < 0) return ToolResult.Error("cell_id is required to replace a cell.");
                    var cell = (JObject)cells[index];
                    cell["source"] = source;
                    if (input["cell_type"] != null) cell["cell_type"] = (string)input["cell_type"];
                    if ((string)cell["cell_type"] == "code") { cell["outputs"] = new JArray(); cell["execution_count"] = null; }
                    break;
                }
            }
            notebook["cells"] = cells;
            await BuiltinTools.WriteFileAsync(context, path, notebook.ToString(Formatting.Indented) + "\n").ConfigureAwait(false);
            return new ToolResult($"Notebook {path}: {mode} done ({cells.Count} cells).");
        }

        private static int FindCell(JArray cells, string id)
        {
            for (var i = 0; i < cells.Count; i++) if ((string)cells[i]["id"] == id) return i;
            var match = Regex.Match(id, @"^cell-(\d+)$");
            return match.Success && int.Parse(match.Groups[1].Value) < cells.Count ? int.Parse(match.Groups[1].Value) : -1;
        }

        private static IEnumerable<string> Lines(string text)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (i < lines.Length - 1) yield return lines[i] + "\n";
                else if (lines[i].Length > 0) yield return lines[i];
        }
    }
}
