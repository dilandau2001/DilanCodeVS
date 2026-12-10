using System;
using System.ComponentModel;
using System.Linq;
using DilanCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>
    /// Settings of the extension. They are edited in Extensions > Dilan > Settings (SettingsWindow), not in
    /// Tools > Options. The category is the block of the settings window where each one appears.
    /// </summary>
    public sealed class DilanOptions : DialogPage
    {
        internal const string General = "General";
        internal const string ChatPanel = "Chat panel";
        internal const string Claude = "Claude";
        internal const string Editor = "Editor";
        internal const string Automation = "Automation";
        internal const string Voice = "Voice";

        /// <summary>True once the settings saved before the rename (ClaudeCodeVS) have been copied.</summary>
        [Browsable(false)]
        public bool Migrated { get; set; }

        public override void LoadSettingsFromStorage()
        {
            base.LoadSettingsFromStorage();
            if (Migrated) return;
            ThreadHelper.ThrowIfNotOnUIThread();
            Migrated = true;
            try
            {
                // Before the rename the page was ClaudeCodeVS.ClaudeOptions: same properties, other registry key.
                using (var root = VSRegistry.RegistryRoot(Microsoft.VisualStudio.Shell.Interop.__VsLocalRegistryType.RegType_UserSettings, false))
                using (var old = root?.OpenSubKey(@"DialogPage\ClaudeCodeVS.ClaudeOptions"))
                {
                    if (old != null)
                        foreach (var property in GetType().GetProperties().Where(p => p.CanWrite && p.Name != nameof(Migrated)))
                        {
                            if (!(old.GetValue(property.Name) is string text)) continue;
                            try { property.SetValue(this, TypeDescriptor.GetConverter(property.PropertyType).ConvertFromInvariantString(text)); }
                            catch (Exception ex) when (ex is NotSupportedException || ex is FormatException || ex is ArgumentException) { }
                        }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException)
            {
                System.Diagnostics.Debug.WriteLine("[Dilan] settings migration: " + ex.Message);
            }
            SaveSettingsToStorage();
        }

        // ----- Providers and models (their own block in the settings window) -----

        /// <summary>Providers and models configured, as JSON (ProviderConfiguration). Keys encrypted with DPAPI.</summary>
        [Browsable(false)]
        public string ProvidersJson { get; set; } = "";

        // Single provider of version 0.9; only read once to create the provider list.
        [Browsable(false)] public ProviderKind Provider { get; set; }
        [Browsable(false)] public string ProviderUrl { get; set; } = "";
        [Browsable(false)] public string ProviderModel { get; set; } = "";
        [Browsable(false)] public bool ProviderUseProxy { get; set; }
        [Browsable(false)] public string ProviderCaCertificate { get; set; } = "";
        [Browsable(false)] public int ProviderMaxOutputTokens { get; set; }
        [Browsable(false)] public string ProviderKeyProtected { get; set; } = "";

        /// <summary>The configured providers and the one in use. A copy: assign it back to save changes.</summary>
        internal ProviderConfiguration Providers
        {
            get
            {
                var legacy = new ProviderProfile
                {
                    Kind = Provider,
                    BaseUrl = ProviderUrl ?? "",
                    Model = ProviderModel ?? "",
                    ProtectedKey = ProviderKeyProtected ?? "",
                    UseProxy = ProviderUseProxy,
                    CaCertificateFile = ProviderCaCertificate ?? "",
                    MaxOutputTokens = ProviderMaxOutputTokens,
                };
                return ProviderConfiguration.Load(ProvidersJson, legacy, Provider != ProviderKind.Claude);
            }
            set => ProvidersJson = value.Save();
        }

        // ----- General -----

        [Category(General), DisplayName("Agent engine")]
        [Description("Who runs the conversations, inline chat, suggestions and fixes. Auto: Claude Code when it is installed, otherwise the built-in agent. " +
                     "The built-in agent needs no CLI and works with LM Studio, Ollama, OpenAI-compatible servers and API keys (not with a Claude account). " +
                     "It has the file, search, PowerShell and Visual Studio tools, permissions, undo, CLAUDE.md, / commands, subagents, skills, hooks, MCP servers and plugins; not Remote Control, Claude in Chrome, web search or the Claude Code terminal.")]
        public AgentEngine AgentEngine { get; set; }

        [Category(General), DisplayName("Initial permission mode")]
        [Description("How new conversations start: default (ask before edits), acceptEdits (edit automatically), plan (plan first, no changes), auto, or unattended (never asks: edits, commands, builds and tests run alone; what cannot be undone is left for you). bypassPermissions only if it is allowed below. The mode can also be changed for each conversation in the chat.")]
        public string PermissionMode { get; set; } = "default";

        [Category(General), DisplayName("Allow bypass permissions mode")]
        [Description("Adds the bypassPermissions mode to the chat: the agent runs any command and edit without asking. Use it only in isolated environments, such as a virtual machine.")]
        public bool AllowBypassPermissions { get; set; }

        [Category(General), DisplayName("Open diffs automatically")]
        [Description("When the agent asks permission to edit a file, the diff window opens so you can see the change before accepting it.")]
        public bool OpenDiffAutomatically { get; set; } = true;

        [Category(General), DisplayName("Protect secret files")]
        [Description("Prevents the agent from reading .env files, keys and certificates (.pfx, .pem, .key). Recommended with any provider.")]
        public bool ProtectSecrets { get; set; } = true;

        [Category(General), DisplayName("Use an external terminal")]
        [Description("For Extensions > Dilan > Terminal. Off: the CLI runs in a terminal docked inside Visual Studio. On: it opens in a separate window.")]
        public bool ExternalTerminal { get; set; }

        [Category(General), DisplayName("Show shell commands in the Output window")]
        [Description("Copies the commands the agent runs and their output to the 'Dilan Shell' pane of the Output window.")]
        public bool ShowShellOutput { get; set; }

        // ----- Chat panel -----

        [Category(ChatPanel), DisplayName("Restore conversations on open")]
        [Description("Reopens the conversations that were open when Visual Studio was closed.")]
        public bool RestoreTabs { get; set; } = true;

        [Category(ChatPanel), DisplayName("Notify when done or asking permission")]
        [Description("Flashes Visual Studio in the taskbar when a reply ends or the agent needs your permission, if Visual Studio is not in the foreground.")]
        public bool Notify { get; set; } = true;

        [Category(ChatPanel), DisplayName("Sound when done or asking permission")]
        [Description("Plays the Windows notification sound when a reply ends (the agent finished working) or the agent needs your permission, also when Visual Studio is in the foreground.")]
        public bool PlaySound { get; set; }

        [Category(ChatPanel), DisplayName("Suggest the next request")]
        [Description("After each reply the agent proposes what to ask next (Tab accepts it). Each suggestion is an extra request to the model: quota with Claude, cost with paid APIs.")]
        public bool PromptSuggestions { get; set; }

        [Category(ChatPanel), DisplayName("Send with Ctrl+Enter")]
        [Description("On: Ctrl+Enter sends the message and Enter adds a new line, useful for long messages. Off: Enter sends and Shift+Enter adds a line.")]
        public bool SendWithCtrlEnter { get; set; }

        [Category(ChatPanel), DisplayName("Show thinking")]
        [Description("Shows the reasoning the model writes before answering, folded under each answer. Off: only the answers.")]
        public bool ShowThinking { get; set; } = true;

        [Category(ChatPanel), DisplayName("Pin the current request while scrolling")]
        [Description("Keeps your last message visible at the top while you scroll a long answer, with a click to go back to it.")]
        public bool PinCurrentRequest { get; set; } = true;

        [Category(ChatPanel), DisplayName("Chat text size (%)")]
        [Description("Size of the text in the conversation, from 80% to 150%. The input box and buttons keep the size of Visual Studio.")]
        public int ChatTextSize { get; set; } = 100;

        /// <summary>True once the preferences kept by older versions in the chat page were copied here.</summary>
        [Browsable(false)]
        public bool PanelPrefsImported { get; set; }

        [Category(ChatPanel), DisplayName("Archive conversations after days")]
        [Description("Hides in the history the conversations that have not been used for this many days, except grouped ones. 0: never.")]
        public int ArchiveAfterDays { get; set; }

        // ----- Claude (Claude Code CLI and the Claude provider) -----

        [Category(Claude), DisplayName("claude.exe path")]
        [Description("The Claude Code CLI is the agent used with every provider (it does the tools, permissions and edits). Empty: searched in PATH, ~/.local/bin, npm and the VS Code extension.")]
        public string ClaudePath { get; set; } = "";

        [Category(Claude), DisplayName("Initial Claude model")]
        [Description("Model of new conversations with the Claude provider: opus, sonnet, haiku or a full model id. Empty: the model configured in Claude Code. Other providers use the model chosen in Providers and models.")]
        public string Model { get; set; } = "";

        [Category(Claude), DisplayName("Config folder (other account)")]
        [Description("Sets CLAUDE_CONFIG_DIR so this Visual Studio uses another Claude account and its history. Empty: the default. Restart Visual Studio after changing it.")]
        public string ConfigFolder { get; set; } = "";

        [Category(Claude), DisplayName("Allow ANTHROPIC_API_KEY")]
        [Description("Off: an ANTHROPIC_API_KEY environment variable is ignored and only your Claude subscription is used, so nothing is billed by surprise. To use an Anthropic API key on purpose, add the 'Anthropic API' provider instead.")]
        public bool AllowApiKey { get; set; }

        [Category(Claude), DisplayName("Claude in Chrome")]
        [Description("Starts conversations connected to the Claude in Chrome extension. Only with the Claude provider.")]
        public bool ClaudeInChrome { get; set; }

        // ----- Editor -----

        [Category(Editor), DisplayName("Suggest automatically while typing")]
        [Description("Proposes code at the caret while you type. Off by default because every suggestion is a request to the model. You can always ask for one with Ctrl+Alt+Space.")]
        public bool AutomaticSuggestions { get; set; }

        [Category(Editor), DisplayName("Model for suggestions (Claude)")]
        [Description("Model of the inline suggestions with the Claude provider; a fast one is best (haiku). Other providers use their model in use.")]
        public string CompletionModel { get; set; } = "haiku";

        [Category(Editor), DisplayName("Offer help when stopping on an exception")]
        [Description("While debugging, shows a bar above the editor with 'Ask Dilan' and 'Fix with Dilan' when Visual Studio stops on an exception.")]
        public bool OfferHelpOnException { get; set; } = true;

        [Category(Editor), DisplayName("Offer help when a build fails")]
        [Description("When a build you started fails, shows a bar with 'Fix with Dilan' and 'Ask Dilan', which start from all its errors and the code they point at. Nothing is asked to the model until you click.")]
        public bool OfferHelpOnBuildFailure { get; set; } = true;

        // ----- Automation -----

        [Category(Automation), DisplayName("Build after a turn with changes")]
        [Description("When a reply changed files, builds with Visual Studio (no model requests) and offers to fix the errors.")]
        public bool BuildAfterEdits { get; set; }

        [Category(Automation), DisplayName("Run tests after a turn with changes")]
        [Description("When a reply changed files, runs the solution's tests (no model requests) and offers to fix the failures.")]
        public bool RunTestsAfterEdits { get; set; }

        [Category(Automation), DisplayName("Command after a turn with changes")]
        [Description("A command run with cmd.exe in the solution folder when a reply changed files, for example a formatter. Empty: none.")]
        public string CommandAfterTurn { get; set; } = "";

        [Category(Automation), DisplayName("git pull before the first message")]
        [Description("Runs git pull --ff-only when a conversation starts, so the agent works on the latest code. Needs network access to the remote.")]
        public bool PullBeforeFirstPrompt { get; set; }

        // ----- Voice -----

        [Category(Voice), DisplayName("Interaction")]
        [Description("SpokenReply: press the shortcut, talk, and replies are read aloud. WrittenReply: the same, replies only in the panel. Continuous: the microphone stays on and only what starts with 'Dilan' is sent. WindowsDictation: Win+H in the input box, no download.")]
        public VoiceInteraction VoiceInteraction { get; set; } = VoiceInteraction.SpokenReply;

        [Category(Voice), DisplayName("Model size")]
        [Description("Whisper model that transcribes on this computer. Bigger is more accurate and slower: Tiny 32 MB, Base 60 MB, Small 190 MB, SmallFull 488 MB. Downloaded on demand from the voice settings in the panel.")]
        public VoiceModelSize VoiceModel { get; set; } = VoiceModelSize.Small;

        [Category(Voice), DisplayName("Spoken language")]
        [Description("Choosing a language instead of Auto makes transcription about twice as fast.")]
        public VoiceLanguage VoiceLanguage { get; set; } = VoiceLanguage.Auto;

        [Category(Voice), DisplayName("Microphone")]
        [Description("Name of the microphone. Empty: the Windows default. Easier to choose from the voice settings in the panel (right-click the microphone button).")]
        public string VoiceMicrophone { get; set; } = "";

        [Browsable(false)]
        public string TrustedFolders { get; set; } = "";
    }
}
