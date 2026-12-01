using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Agent
{
    /// <summary>A skill: a folder with SKILL.md that the model loads with the Skill tool when it needs it.</summary>
    public sealed class Skill
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Body { get; set; }
        public string Directory { get; set; }
    }

    /// <summary>A subagent of .claude/agents (or a built-in one) that the Task tool can start.</summary>
    public sealed class SubagentDefinition
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Prompt { get; set; }
        /// <summary>Null: every tool.</summary>
        public IReadOnlyList<string> Tools { get; set; }
        public string Model { get; set; }
    }

    public sealed class OutputStyle
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Prompt { get; set; }
    }

    /// <summary>A command of a hook in settings.json or in a plugin.</summary>
    public sealed class HookCommand
    {
        public string Event { get; set; }
        public string Matcher { get; set; }
        public string Command { get; set; }
        public int TimeoutSeconds { get; set; } = 60;
        public string PluginRoot { get; set; }
    }

    public sealed class PluginInfo
    {
        public string Name { get; set; }
        public string Root { get; set; }
    }

    /// <summary>
    /// What Claude Code reads from the user's and the project's .claude folders and plugins, read the same way
    /// for the built-in agent: skills, subagents, output styles, hooks, MCP servers and permission rules.
    /// </summary>
    public sealed class AgentExtensions
    {
        public const string GeneralAgent = "general-purpose";

        public IReadOnlyList<PluginInfo> Plugins { get; private set; } = new PluginInfo[0];
        public IReadOnlyList<Skill> Skills { get; private set; } = new Skill[0];
        public IReadOnlyList<SubagentDefinition> Agents { get; private set; } = new SubagentDefinition[0];
        public IReadOnlyList<OutputStyle> OutputStyles { get; private set; } = new OutputStyle[0];
        public IReadOnlyList<HookCommand> Hooks { get; private set; } = new HookCommand[0];
        /// <summary>Name → configuration ({command, args, env} or {type: http, url, headers}).</summary>
        public IReadOnlyDictionary<string, JObject> McpServers { get; private set; } = new Dictionary<string, JObject>();
        public PermissionRules Permissions { get; private set; } = new PermissionRules();
        /// <summary>outputStyle of settings.json, if any.</summary>
        public string OutputStyleSetting { get; private set; }
        public IReadOnlyList<string> CommandFolders { get; private set; } = new string[0];

        /// <param name="home">Folder with the user's settings.json, skills, agents and output styles.</param>
        /// <param name="pluginHome">Folder whose plugins\installed_plugins.json lists the installed plugins (usually ~/.claude).</param>
        /// <param name="userConfigFile">~/.claude.json, whose mcpServers (user and of this project) are read; nothing else is read from it.</param>
        public static AgentExtensions Load(string workingDirectory, string home, string pluginHome = null, string userConfigFile = null)
        {
            var result = new AgentExtensions();
            var project = Path.Combine(workingDirectory, ".claude");
            var settings = new List<(JObject json, string root)>();
            foreach (var file in new[] { home == null ? null : Path.Combine(home, "settings.json"), Path.Combine(project, "settings.json"), Path.Combine(project, "settings.local.json") })
            {
                var json = ReadJson(file);
                if (json != null) settings.Add((json, null));
            }

            result.Plugins = LoadPlugins(pluginHome, settings.Select(s => s.json).ToList());

            var skillFolders = new List<(string folder, string prefix)>();
            var agentFolders = new List<string>();
            var styleFolders = new List<string>();
            var commandFolders = new List<string>();
            if (home != null)
            {
                skillFolders.Add((Path.Combine(home, "skills"), null));
                agentFolders.Add(Path.Combine(home, "agents"));
                styleFolders.Add(Path.Combine(home, "output-styles"));
            }
            foreach (var plugin in result.Plugins)
            {
                skillFolders.Add((Path.Combine(plugin.Root, "skills"), plugin.Name));
                agentFolders.Add(Path.Combine(plugin.Root, "agents"));
                styleFolders.Add(Path.Combine(plugin.Root, "output-styles"));
                commandFolders.Add(Path.Combine(plugin.Root, "commands") + "|" + plugin.Name);
                var hooks = ReadJson(Path.Combine(plugin.Root, "hooks", "hooks.json"));
                if (hooks != null) settings.Add((hooks, plugin.Root));
            }
            // The project's come last: on equal names they win.
            skillFolders.Add((Path.Combine(project, "skills"), null));
            agentFolders.Add(Path.Combine(project, "agents"));
            styleFolders.Add(Path.Combine(project, "output-styles"));
            result.CommandFolders = commandFolders;

            result.Skills = LoadSkills(skillFolders);
            result.Agents = LoadAgents(agentFolders);
            result.OutputStyles = LoadStyles(styleFolders);

            var hooksDisabled = settings.Any(s => s.root == null && (bool?)s.json["disableAllHooks"] == true);
            var hookList = new List<HookCommand>();
            foreach (var (json, root) in settings)
            {
                if (!hooksDisabled && json["hooks"] is JObject events) hookList.AddRange(ParseHooks(events, root));
                if (root != null) continue;
                if (json["permissions"] is JObject permissions) result.Permissions.Add(permissions);
                if (json["outputStyle"] != null) result.OutputStyleSetting = (string)json["outputStyle"];
            }
            result.Hooks = hookList;
            result.McpServers = LoadMcp(workingDirectory, result.Plugins, userConfigFile, settings.Select(s => s.json).ToList());
            return result;
        }

        public static JObject ReadJson(string file)
        {
            try
            {
                if (file == null || !File.Exists(file)) return null;
                return JObject.Parse(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                Trace.WriteLine("Could not read " + file + ": " + ex.Message);
                return null;
            }
        }

        // ---------- front matter ----------

        /// <summary>Simple YAML front matter (key: value, lists as [a, b] or "- a" lines) and the text after it.</summary>
        public static (Dictionary<string, string> fields, string body) FrontMatter(string text)
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            text = (text ?? "").Replace("\r\n", "\n");
            text = text.TrimStart((char)0xFEFF);
            if (!text.StartsWith("---\n", StringComparison.Ordinal)) return (fields, text.Trim());
            var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (end < 0) return (fields, text.Trim());
            string last = null;
            foreach (var raw in text.Substring(4, Math.Max(0, end - 4)).Split('\n'))
            {
                var line = raw.TrimEnd();
                if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal) && last != null)
                {
                    var item = line.TrimStart().Substring(2).Trim().Trim('"', '\'');
                    fields[last] = string.IsNullOrEmpty(fields[last]) ? item : fields[last] + ", " + item;
                    continue;
                }
                var colon = line.IndexOf(':');
                if (colon <= 0 || char.IsWhiteSpace(line[0])) continue;
                last = line.Substring(0, colon).Trim();
                fields[last] = line.Substring(colon + 1).Trim().Trim('"', '\'').TrimStart('[').TrimEnd(']');
            }
            var next = text.IndexOf('\n', end + 4);
            return (fields, next < 0 ? "" : text.Substring(next + 1).Trim());
        }

        public static IReadOnlyList<string> List(string value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Split(',').Select(v => v.Trim().Trim('"', '\'')).Where(v => v.Length > 0).ToList();

        private static string Get(Dictionary<string, string> fields, string key) => fields.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

        // ---------- skills, agents, styles ----------

        private static IReadOnlyList<Skill> LoadSkills(IEnumerable<(string folder, string prefix)> folders)
        {
            var skills = new Dictionary<string, Skill>(StringComparer.OrdinalIgnoreCase);
            foreach (var (folder, prefix) in folders)
                foreach (var directory in SafeDirectories(folder))
                {
                    var file = Path.Combine(directory, "SKILL.md");
                    if (!File.Exists(file)) continue;
                    var (fields, body) = FrontMatter(SafeRead(file));
                    var name = Get(fields, "name") ?? Path.GetFileName(directory);
                    if (prefix != null) name = prefix + ":" + name;
                    skills[name] = new Skill { Name = name, Description = Get(fields, "description") ?? FirstLine(body), Body = body, Directory = directory };
                }
            return skills.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IReadOnlyList<SubagentDefinition> LoadAgents(IEnumerable<string> folders)
        {
            var agents = new Dictionary<string, SubagentDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                [GeneralAgent] = new SubagentDefinition
                {
                    Name = GeneralAgent,
                    Description = "General agent for researching questions, searching code and multi-step tasks.",
                    Prompt = "You are a subagent of Dilan, a coding agent in Visual Studio. Do the task you are given with the tools, then answer with " +
                             "a concise report of what you found or did (with file paths). Your final message is all the main agent will see.",
                },
                ["Explore"] = new SubagentDefinition
                {
                    Name = "Explore",
                    Description = "Read-only agent that searches the code base and reports what it finds.",
                    Prompt = "You are a read-only search subagent. Find what you are asked for with Glob, Grep and Read, without changing anything, " +
                             "and answer with the relevant file paths, lines and a short explanation.",
                    Tools = new[] { "Read", "Glob", "Grep" },
                },
            };
            foreach (var folder in folders)
                foreach (var file in SafeFiles(folder, "*.md"))
                {
                    var (fields, body) = FrontMatter(SafeRead(file));
                    var name = Get(fields, "name") ?? Path.GetFileNameWithoutExtension(file);
                    agents[name] = new SubagentDefinition
                    {
                        Name = name,
                        Description = Get(fields, "description") ?? FirstLine(body),
                        Prompt = body,
                        Tools = List(Get(fields, "tools")),
                        Model = Get(fields, "model"),
                    };
                }
            return agents.Values.ToList();
        }

        private static IReadOnlyList<OutputStyle> LoadStyles(IEnumerable<string> folders)
        {
            var styles = new Dictionary<string, OutputStyle>(StringComparer.OrdinalIgnoreCase)
            {
                ["Explanatory"] = new OutputStyle
                {
                    Name = "Explanatory",
                    Description = "Explains the choices it makes and the code base while it works",
                    Prompt = "While you help, add short educational notes: explain why you choose an approach, point out patterns and trade-offs " +
                             "in this code base, in a few sentences marked with \"Insight:\". Keep the work itself as usual.",
                },
                ["Learning"] = new OutputStyle
                {
                    Name = "Learning",
                    Description = "Asks you to write small pieces of the code yourself to learn",
                    Prompt = "Help the user learn while you work: explain your reasoning, and for small meaningful pieces (a few lines of logic, " +
                             "a design choice) leave a TODO(human) in the code and ask the user to write it, explaining what is needed.",
                },
            };
            foreach (var folder in folders)
                foreach (var file in SafeFiles(folder, "*.md"))
                {
                    var (fields, body) = FrontMatter(SafeRead(file));
                    var name = Get(fields, "name") ?? Path.GetFileNameWithoutExtension(file);
                    styles[name] = new OutputStyle { Name = name, Description = Get(fields, "description") ?? FirstLine(body), Prompt = body };
                }
            return styles.Values.ToList();
        }

        // ---------- plugins ----------

        private static IReadOnlyList<PluginInfo> LoadPlugins(string pluginHome, IReadOnlyList<JObject> settings)
        {
            var result = new List<PluginInfo>();
            if (pluginHome == null) return result;
            var installed = ReadJson(Path.Combine(pluginHome, "plugins", "installed_plugins.json"))?["plugins"] as JObject;
            if (installed == null) return result;
            var enabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var json in settings)
                if (json["enabledPlugins"] is JObject flags)
                    foreach (var flag in flags.Properties())
                        enabled[flag.Name] = flag.Value.Type == JTokenType.Boolean ? (bool)flag.Value : true;
            foreach (var plugin in installed.Properties())
            {
                if (enabled.TryGetValue(plugin.Name, out var on) && !on) continue;
                // Version 2 lists installations; version 1 has one object.
                var install = plugin.Value is JArray list ? list.OfType<JObject>().LastOrDefault() : plugin.Value as JObject;
                var root = (string)install?["installPath"];
                if (string.IsNullOrEmpty(root) || !System.IO.Directory.Exists(root)) continue;
                var name = plugin.Name.Split('@')[0];
                var manifest = ReadJson(Path.Combine(root, ".claude-plugin", "plugin.json"));
                result.Add(new PluginInfo { Name = (string)manifest?["name"] ?? name, Root = root });
            }
            return result;
        }

        // ---------- hooks ----------

        private static IEnumerable<HookCommand> ParseHooks(JObject events, string pluginRoot)
        {
            foreach (var hookEvent in events.Properties())
                foreach (var group in (hookEvent.Value as JArray ?? new JArray()).OfType<JObject>())
                    foreach (var hook in (group["hooks"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        if ((string)hook["type"] != "command" || string.IsNullOrWhiteSpace((string)hook["command"])) continue;
                        var command = (string)hook["command"];
                        if (pluginRoot != null) command = command.Replace("${CLAUDE_PLUGIN_ROOT}", pluginRoot);
                        yield return new HookCommand
                        {
                            Event = hookEvent.Name,
                            Matcher = (string)group["matcher"] ?? "",
                            Command = command,
                            TimeoutSeconds = (int?)hook["timeout"] ?? 60,
                            PluginRoot = pluginRoot,
                        };
                    }
        }

        // ---------- MCP servers ----------

        private static IReadOnlyDictionary<string, JObject> LoadMcp(string workingDirectory, IEnumerable<PluginInfo> plugins, string userConfigFile, IReadOnlyList<JObject> settings)
        {
            var servers = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            void AddAll(JToken list, string pluginRoot = null)
            {
                if (!(list is JObject map)) return;
                foreach (var server in map.Properties())
                    if (server.Value is JObject config)
                    {
                        var copy = (JObject)config.DeepClone();
                        if (pluginRoot != null) copy = JObject.Parse(copy.ToString(Formatting.None).Replace("${CLAUDE_PLUGIN_ROOT}", pluginRoot.Replace("\\", "\\\\")));
                        servers[server.Name] = copy;
                    }
            }
            foreach (var plugin in plugins)
            {
                AddAll(ReadJson(Path.Combine(plugin.Root, ".mcp.json"))?["mcpServers"], plugin.Root);
                var manifest = ReadJson(Path.Combine(plugin.Root, ".claude-plugin", "plugin.json"));
                if (manifest?["mcpServers"] is JObject inline) AddAll(inline, plugin.Root);
            }
            var user = ReadJson(userConfigFile);
            AddAll(user?["mcpServers"]);
            // Project servers (.mcp.json, shared in the repository) unless the user disabled them.
            var disabled = new HashSet<string>(settings.SelectMany(s => (s["disabledMcpjsonServers"] as JArray ?? new JArray()).Select(v => (string)v)), StringComparer.OrdinalIgnoreCase);
            var project = ReadJson(Path.Combine(workingDirectory, ".mcp.json"))?["mcpServers"] as JObject;
            if (project != null) AddAll(new JObject(project.Properties().Where(p => !disabled.Contains(p.Name))));
            // Local servers: only for this project, in ~/.claude.json.
            if (user?["projects"] is JObject projects)
                foreach (var entry in projects.Properties())
                    if (SamePath(entry.Name, workingDirectory)) AddAll(entry.Value?["mcpServers"]);
            return servers;
        }

        private static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return false; }
        }

        // ---------- files ----------

        private static string FirstLine(string text) => (text ?? "").Split('\n').Select(l => l.Trim().TrimStart('#').Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

        private static string SafeRead(string file)
        {
            try { return File.ReadAllText(file); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return ""; }
        }

        private static IEnumerable<string> SafeDirectories(string folder)
        {
            try { return System.IO.Directory.Exists(folder) ? System.IO.Directory.GetDirectories(folder) : new string[0]; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return new string[0]; }
        }

        private static IEnumerable<string> SafeFiles(string folder, string pattern)
        {
            try { return System.IO.Directory.Exists(folder) ? System.IO.Directory.GetFiles(folder, pattern, SearchOption.AllDirectories) : new string[0]; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return new string[0]; }
        }
    }
}
