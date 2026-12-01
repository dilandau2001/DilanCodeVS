using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>What the hooks of an event decided.</summary>
    public sealed class HookOutcome
    {
        /// <summary>Exit code 2 or "decision": "block": the action does not happen (or, for Stop, the agent goes on).</summary>
        public bool Block { get; set; }
        public string Reason { get; set; }
        /// <summary>Text for the model: stdout of UserPromptSubmit and SessionStart, additionalContext.</summary>
        public string Context { get; set; }
        /// <summary>PreToolUse: allow, deny or ask.</summary>
        public string PermissionDecision { get; set; }
        public JObject UpdatedInput { get; set; }
        /// <summary>"continue": false: the whole turn stops.</summary>
        public bool Stop { get; set; }
        public string StopReason { get; set; }
    }

    /// <summary>
    /// Runs the command hooks of settings.json like Claude Code: the event as JSON on stdin, exit code 2 blocks
    /// with stderr as the reason, and JSON on stdout can decide too. Commands run in Git Bash when it is installed
    /// (as Claude Code does on Windows), otherwise in cmd.exe.
    /// </summary>
    public static class HookRunner
    {
        private static readonly Lazy<string> GitBash = new Lazy<string>(FindGitBash);

        public static async Task<HookOutcome> RunAsync(IEnumerable<HookCommand> hooks, string hookEvent, string matchValue, JObject payload, string workingDirectory, CancellationToken ct)
        {
            var outcome = new HookOutcome();
            var selected = hooks.Where(h => h.Event == hookEvent && Matches(h.Matcher, matchValue)).ToList();
            if (selected.Count == 0) return outcome;
            payload = (JObject)payload.DeepClone();
            payload["hook_event_name"] = hookEvent;
            payload["cwd"] = workingDirectory;
            var context = new List<string>();
            var reasons = new List<string>();
            foreach (var hook in selected)
            {
                var (code, stdout, stderr) = await ExecuteAsync(hook, payload, workingDirectory, ct).ConfigureAwait(false);
                if (code == 2)
                {
                    outcome.Block = true;
                    reasons.Add(stderr.Trim().Length > 0 ? stderr.Trim() : "Blocked by a hook.");
                    if (hookEvent == "PreToolUse") outcome.PermissionDecision = "deny";
                    continue;
                }
                if (code != 0)
                {
                    Trace.WriteLine($"Hook {hook.Command} ({hookEvent}) failed with code {code}: {stderr}");
                    continue;
                }
                var text = stdout.Trim();
                JObject json = null;
                if (text.StartsWith("{"))
                {
                    try { json = JObject.Parse(text); }
                    catch (JsonException) { }
                }
                if (json == null)
                {
                    if ((hookEvent == "UserPromptSubmit" || hookEvent == "SessionStart") && text.Length > 0) context.Add(text);
                    continue;
                }
                if ((bool?)json["continue"] == false)
                {
                    outcome.Stop = true;
                    outcome.StopReason = (string)json["stopReason"];
                }
                if ((string)json["decision"] == "block")
                {
                    outcome.Block = true;
                    reasons.Add((string)json["reason"] ?? "Blocked by a hook.");
                }
                var specific = json["hookSpecificOutput"] as JObject;
                var decision = (string)specific?["permissionDecision"] ?? Legacy((string)json["decision"]);
                if (decision != null && hookEvent == "PreToolUse")
                {
                    // The strictest decision of all hooks wins.
                    if (decision == "deny" || outcome.PermissionDecision == null || (decision == "ask" && outcome.PermissionDecision == "allow"))
                        outcome.PermissionDecision = decision;
                    var reason = (string)specific?["permissionDecisionReason"] ?? (string)json["reason"];
                    if (reason != null) reasons.Add(reason);
                }
                if (specific?["updatedInput"] is JObject updated) outcome.UpdatedInput = updated;
                if (specific?["additionalContext"] != null) context.Add((string)specific["additionalContext"]);
            }
            if (reasons.Count > 0) outcome.Reason = string.Join("\n", reasons);
            if (context.Count > 0) outcome.Context = string.Join("\n", context);
            return outcome;
        }

        private static string Legacy(string decision) => decision == "approve" ? "allow" : null;

        public static bool Matches(string matcher, string value)
        {
            if (string.IsNullOrEmpty(matcher) || matcher == "*" || value == null) return true;
            var candidates = value == "PowerShell" ? new[] { value, "Bash" } : new[] { value };
            try
            {
                var regex = new Regex("^(?:" + matcher + ")$");
                return candidates.Any(c => regex.IsMatch(c));
            }
            catch (ArgumentException) { return candidates.Any(c => c == matcher); }
        }

        private static async Task<(int code, string stdout, string stderr)> ExecuteAsync(HookCommand hook, JObject payload, string workingDirectory, CancellationToken ct)
        {
            var bash = GitBash.Value;
            var info = bash != null
                ? new ProcessStartInfo(bash, "-c " + Cli.ClaudeSession.Quote(hook.Command))
                : new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"" + hook.Command + "\"");
            info.WorkingDirectory = workingDirectory;
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
            info.EnvironmentVariables["CLAUDE_PROJECT_DIR"] = workingDirectory;
            if (hook.PluginRoot != null) info.EnvironmentVariables["CLAUDE_PLUGIN_ROOT"] = hook.PluginRoot;
            try
            {
                using (var process = Process.Start(info))
                {
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    try
                    {
                        var bytes = new UTF8Encoding(false).GetBytes(payload.ToString(Formatting.None));
                        await process.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                        process.StandardInput.Close();
                    }
                    catch (IOException) { } // the hook did not read its input
                    var exited = Task.Run(() => process.WaitForExit(Math.Max(1, hook.TimeoutSeconds) * 1000));
                    using (ct.Register(() => Kill(process)))
                    {
                        if (!await exited.ConfigureAwait(false))
                        {
                            Kill(process);
                            return (1, "", "timed out");
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return (1, "", ex.Message);
            }
        }

        private static void Kill(Process process)
        {
            try
            {
                if (!process.HasExited)
                    using (var kill = Process.Start(new ProcessStartInfo("taskkill.exe", "/t /f /pid " + process.Id) { CreateNoWindow = true, UseShellExecute = false }))
                        kill?.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static string FindGitBash()
        {
            var configured = Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH");
            if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                var candidate = Path.Combine(root, "Git", "bin", "bash.exe");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }
}
