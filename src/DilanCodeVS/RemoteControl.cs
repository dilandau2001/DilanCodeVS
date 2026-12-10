using System;
using System.Linq;
using System.Threading;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Microsoft;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace DilanCodeVS
{
    /// <summary>
    /// Remote control for development and testing: another process (with the token of the IDE lock file) sends a
    /// prompt to the chat as if the user typed it, answers permission cards, keeps or undoes changes and reads the
    /// state. Only when Visual Studio was started with DILAN_REMOTE=1, and only with a model running on this machine,
    /// so nothing done remotely can cost money.
    /// </summary>
    internal static class RemoteControl
    {
        public static bool Enabled => Environment.GetEnvironmentVariable("DILAN_REMOTE") == "1";

        public static async System.Threading.Tasks.Task<JObject> HandleAsync(DilanCodePackage package, JObject request, CancellationToken ct)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            var action = (string)request["action"] ?? "status";
            switch (action)
            {
                case "status":
                    return await StatusAsync(package);

                case "nightShift":
                {
                    RequireLocalModel(package);
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    window.Chat.RemoteNightShift(request["tasks"] as JArray ?? new JArray());
                    return new JObject { ["sent"] = true };
                }
                case "ask":
                {
                    var text = (string)request["text"];
                    if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("text is required.");
                    RequireLocalModel(package);
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    window.Chat.RemoteAsk(text, (bool?)request["newTab"] ?? false, (string)request["effort"], (string)request["mode"]);
                    return new JObject { ["sent"] = true };
                }

                case "answer":
                {
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    var answered = window.Chat.RemoteAnswer((string)request["id"], (bool?)request["allow"] ?? true, (string)request["reason"]);
                    return new JObject { ["answered"] = answered };
                }

                case "stop":
                {
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    await window.Chat.RemoteStopAsync();
                    return new JObject { ["stopped"] = true };
                }

                case "keepAll":
                    ChangeReview.Instance.KeepAll();
                    return new JObject { ["kept"] = true };

                case "undoAll":
                    ChangeReview.Instance.UndoAll();
                    return new JObject { ["undone"] = true };

                case "quickFix":
                {
                    // "Fix with Dilan" on a line, as from the tooltip or the light bulb.
                    RequireLocalModel(package);
                    var path = (string)request["path"] ?? throw new ArgumentException("path is required.");
                    var line = (int?)request["line"] ?? throw new ArgumentException("line (1-based) is required.");
                    package.Host.OpenAtLine(path, line);
                    await QuickFix.FixAsync(package, package.Host.ActiveView(), line - 1, (string)request["problem"]);
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    return await StatusAsync(package);
                }

                case "suggest":
                {
                    // "Suggest Code Here" at a line and column (1-based), waiting up to a minute for the ghost text.
                    RequireLocalModel(package);
                    var path = (string)request["path"] ?? throw new ArgumentException("path is required.");
                    var line = (int?)request["line"] ?? throw new ArgumentException("line (1-based) is required.");
                    package.Host.OpenAtLine(path, line);
                    var view = package.Host.ActiveView() ?? throw new InvalidOperationException("No editor is open.");
                    var snapshotLine = view.TextSnapshot.GetLineFromLineNumber(line - 1);
                    var column = Math.Min(Math.Max(((int?)request["column"] ?? int.MaxValue) - 1, 0), snapshotLine.Length);
                    view.Caret.MoveTo(new Microsoft.VisualStudio.Text.SnapshotPoint(view.TextSnapshot, snapshotLine.Start + column));
                    var suggestion = InlineSuggestion.For(view);
                    suggestion.Request();
                    for (var waited = 0; waited < 600 && !suggestion.IsVisible; waited++)
                    {
                        await Task.Delay(100, ct);
                        await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    }
                    await Task.Delay(1500, ct);   // let the rest of the answer arrive
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    return new JObject { ["visible"] = suggestion.IsVisible, ["text"] = suggestion.Text, ["line"] = LineText(package) };
                }

                case "editorCommand":
                {
                    // A Visual Studio command as if its key were pressed (Edit.InsertTab is Tab, Edit.SelectionCancel is Esc).
                    var name = (string)request["name"] ?? throw new ArgumentException("name is required, for example Edit.InsertTab.");
                    var dte = (EnvDTE80.DTE2)await package.GetServiceAsync(typeof(EnvDTE.DTE));
                    Assumes.Present(dte);
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    dte.ExecuteCommand(name, (string)request["args"] ?? "");
                    var view = package.Host.ActiveView();
                    return new JObject { ["suggestionVisible"] = view != null && InlineSuggestion.For(view).IsVisible, ["line"] = LineText(package) };
                }

                case "fixFailingTests":
                {
                    RequireLocalModel(package);
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    package.Run(() => window.Chat.FixFailingTestsAsync(1, 0, (string)request["mode"], (string)request["filter"]));
                    return new JObject { ["started"] = true };
                }
                case "reviewBranch":
                {
                    RequireLocalModel(package);
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    window.Chat.ReviewBranch();
                    return new JObject { ["started"] = true };
                }
                case "writeTests":
                {
                    // Write Unit Tests of a file (or lines first-last of it), as from the editor or Solution Explorer.
                    RequireLocalModel(package);
                    var path = (string)request["path"];
                    var scope = new Core.Prompts.UncoveredCode.Scope { File = path, FirstLine = (int?)request["first"] ?? 1, LastLine = (int?)request["last"] ?? int.MaxValue };
                    scope.About = request["first"] != null ? $"lines {scope.FirstLine}-{scope.LastLine} of {path}" : "the file " + path;
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    window.Chat.WriteTests(new System.Collections.Generic.List<Core.Prompts.UncoveredCode.Scope> { scope }, scope.About);
                    return new JObject { ["started"] = true };
                }
                case "testAction":
                {
                    // Explain, Debug, Profile or Fix with Dilan of tests named here, as from Test Explorer with them selected.
                    if (!Enum.TryParse((string)request["kind"], out Core.Prompts.TestAction testAction))
                        throw new ArgumentException("kind is Explain, Debug, Profile or Fix.");
                    var tests = (request["tests"] as JArray ?? new JArray()).Select(t => new Core.Prompts.PickedTest { Name = (string)t, Failed = true }).ToList();
                    if (tests.Count == 0) throw new ArgumentException("tests (names) is required.");
                    var window = await package.ShowPanelAsync();
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                    if (testAction == Core.Prompts.TestAction.Profile) window.Chat.ProfileTests(tests);
                    else window.Chat.TestAction(testAction, tests);
                    return new JObject { ["started"] = true };
                }

                case "use":
                {
                    // Switch to a configured provider and model, only when that model is free.
                    var name = (string)request["provider"] ?? throw new ArgumentException("provider (name or id) is required.");
                    var model = ((string)request["model"] ?? "").Trim();
                    var provider = package.ProviderConfiguration.Providers.FirstOrDefault(p => p.Id == name || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                                   ?? throw new ArgumentException("No provider named " + name + ".");
                    if (provider.IsClaude || !IsFree(provider.Kind, provider.BaseUrl, model.Length > 0 ? model : provider.Model))
                        throw new InvalidOperationException("Only free models can be chosen remotely (this machine, a company server, :free on OpenRouter, Gemma in the Gemini API).");
                    package.UseProvider(provider.Id, model);
                    return await StatusAsync(package);
                }

                default:
                    throw new ArgumentException("Unknown action " + action + ". Actions: status, ask, answer, stop, keepAll, undoAll, quickFix, use, suggest, editorCommand, testAction.");
            }
        }

        /// <summary>
        /// Refuses unless the model is free: on this machine (LM Studio, Ollama…), a company server, a ":free" model of
        /// OpenRouter or Gemma in the Gemini API (see ProviderCost). A remote prompt must never cost money.
        /// </summary>
        private static void RequireLocalModel(DilanCodePackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var provider = ModelProvider.Current;
            if (provider == null || provider.IsClaude || !IsFree(provider.Kind, provider.BaseUrl, provider.Model))
                throw new InvalidOperationException("Remote prompts only run with a free model (this machine, a company server, :free on OpenRouter, Gemma in the Gemini API). The provider is " +
                                                    (provider?.Label ?? "none") + ".");
        }

        /// <summary>Free whatever "Allow paid models" says: never billed per use (ProviderCost), and never the Claude account.</summary>
        internal static bool IsFree(ProviderKind kind, string url, string model) =>
            kind != ProviderKind.Claude && Uri.TryCreate(url ?? "", UriKind.Absolute, out _) && !ProviderCost.IsPaid(kind, url, model);

        /// <summary>The line of the caret and the next ones, to see what a command did.</summary>
        private static string LineText(DilanCodePackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = package.Host.ActiveView();
            if (view == null) return null;
            var snapshot = view.TextSnapshot;
            var first = snapshot.GetLineNumberFromPosition(view.Caret.Position.BufferPosition.Position);
            var lines = Enumerable.Range(Math.Max(0, first - 1), Math.Min(5, snapshot.LineCount - Math.Max(0, first - 1)))
                .Select(n => $"{n + 1}: {snapshot.GetLineFromLineNumber(n).GetText()}");
            return string.Join("\n", lines);
        }

        private static bool IsLocal(string url)
        {
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri)) return false;
            return uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        }

        private static async System.Threading.Tasks.Task<JObject> StatusAsync(DilanCodePackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var provider = ModelProvider.Current;
            var status = new JObject
            {
                ["version"] = typeof(RemoteControl).Assembly.GetName().Version.ToString(),
                ["engine"] = package.UsesBuiltInAgent ? "builtIn" : "cli",
                ["provider"] = new JObject
                {
                    ["label"] = provider?.Label,
                    ["kind"] = provider?.Kind.ToString(),
                    ["baseUrl"] = provider?.BaseUrl,
                    ["model"] = provider?.Model,
                    ["local"] = provider != null && !provider.IsClaude && IsLocal(provider.BaseUrl),
                },
                ["solution"] = package.Host.WorkspaceFolder,
                ["pendingChanges"] = new JArray(ChangeReview.Instance.Pending().Select(p =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return new JObject
                    {
                        ["path"] = p.path,
                        ["added"] = p.added,
                        ["removed"] = p.removed,
                        ["reason"] = ChangeReview.Instance.Reasons.For(p.path, null),
                    };
                })),
            };
            var window = (DilanToolWindow)package.FindToolWindow(typeof(DilanToolWindow), 0, false);
            status["tabs"] = window?.Chat?.RemoteTabs() ?? new JArray();
            return status;
        }
    }
}
