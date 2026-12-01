using System;
using System.ComponentModel;
using System.Linq;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Providers;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    public enum AgentEngine
    {
        [Description("Claude Code if it is installed, otherwise the built-in agent")] Auto,
        [Description("Always Claude Code (the CLI)")] ClaudeCode,
        [Description("Always the built-in agent (no CLI)")] BuiltIn,
    }

    /// <summary>Chooses the engine that runs conversations and editor requests: the Claude Code CLI or the built-in agent.</summary>
    public sealed partial class DilanCodePackage
    {
        internal const string NeedsProvider =
            "The built-in agent works with LM Studio, Ollama, OpenAI-compatible servers and API keys. A Claude account only works through Claude Code: " +
            "choose another provider at the bottom of the chat or in Settings > Providers and models, or install Claude Code.";

        /// <summary>Whether the built-in agent is in use (no CLI process).</summary>
        internal bool UsesBuiltInAgent
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                switch (Options.AgentEngine)
                {
                    case AgentEngine.BuiltIn: return true;
                    case AgentEngine.ClaudeCode: return false;
                    default: return ClaudeLocator.Find(Options.ClaudePath) == null;
                }
            }
        }

        /// <summary>The CLI, or an explanation of what to do when it is missing.</summary>
        internal string RequireClaude()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return ClaudeLocator.Find(Options.ClaudePath) ?? throw new InvalidOperationException(UsesBuiltInAgent
                ? "This needs the Claude Code CLI, which is not installed. The built-in agent does not offer it."
                : "claude.exe was not found. Install Claude Code, set its path in Extensions > Dilan > Settings > Claude, or choose the built-in agent in Settings > General.");
        }

        /// <summary>The provider for the built-in agent; throws if it is the Claude account.</summary>
        internal ProviderSettings BuiltInProvider()
        {
            var provider = ModelProvider.Current;
            if (provider == null || provider.IsClaude) throw new InvalidOperationException(NeedsProvider);
            return provider;
        }

        /// <summary>A completer for suggestions, inline chat, quick fixes and next edits, with the engine in use.</summary>
        /// <param name="claudeModel">Model alias for the CLI (the built-in agent uses the provider's model).</param>
        internal ICompleter CreateCompleter(string folder, string claudeModel, string systemPrompt = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (UsesBuiltInAgent) return new NativeCompleter(BuiltInProvider(), systemPrompt);
            return new Completer(RequireClaude(), folder, claudeModel, systemPrompt);
        }

        /// <summary>The folder is open and trusted; otherwise tells the user on the status bar.</summary>
        internal string TrustedFolder(string action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var folder = Host.WorkspaceFolder;
            if (folder != null && Options.TrustedFolders.Split('|').Contains(folder, StringComparer.OrdinalIgnoreCase)) return folder;
            Host.Status($"Dilan: open the panel and trust the folder before {action}.");
            return null;
        }
    }
}
