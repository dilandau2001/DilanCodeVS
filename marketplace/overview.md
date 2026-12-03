# Dilan Code

> **Preview.** Dilan is new and maintained by one person. Please report problems in the [issues](https://github.com/dilandau2001/DilanCodeVS/issues) or the Q&A tab.

An AI coding agent inside Visual Studio. Ask in a chat panel and the agent reads your solution, edits files, builds, runs tests and uses the debugger, while you review every change right in the editor.

**It works with any model**: local models (LM Studio, Ollama), your company's server, API keys (OpenAI, Google Gemini, Mistral, DeepSeek, Groq, OpenRouter, the Anthropic API) or any server with the OpenAI or Anthropic API. Dilan has its own built-in agent, so it needs neither Claude Code nor a Claude account, nor internet with a local model.

**Claude is optional**: if you have a Claude subscription, Dilan can also drive the Claude Code CLI with your account, which adds plan usage, Remote Control, Claude in Chrome and web search.

## Features

- **Chat panel** with several conversations, history, queued messages, image and file attachments, `@` files and `/` commands.
- **Change review in the editor**: every change of the agent is marked in green and red with **Keep** and **Undo** on each block.
- **Inline chat** to edit a selection, **suggestions** at the caret and **next edit** based on what you just changed.
- **Light bulb** "Fix with Dilan" for errors and warnings, help when the debugger stops on an exception, failing tests from Test Explorer, commit messages, reviews and merge conflicts from Git Changes.
- **Agent tools** that use Visual Studio: build, run tests, read the debugger state, Roslyn rename and format, coverage, UI automation.
- **Subagents, skills, hooks, MCP servers, permission rules and plugins** from the same `.claude` folders and `settings.json` as Claude Code, also without Claude.
- **Voice**: talk to the agent; speech is transcribed on your computer.
- **Providers and models**: switch provider and model from the chat; local models work offline.
- **Company networks**: Windows or manual proxy, with the Windows user or a user and password, a connection test that tries every combination, and the company CA certificate.
- **One settings window** (Extensions > Dilan > Settings) with an explanation of every setting.

## Requirements

- Visual Studio 2022 17.14 or Visual Studio 2026.
- A model: a local server (needs nothing), an API key, or your company's server.
- Optional, only to use your Claude subscription (Pro, Max, Team or Enterprise): the **Claude Code CLI** (`claude.exe`, free to install; [setup guide](https://code.claude.com/docs/en/setup)) and a Claude account.
- WebView2 Runtime (included in Windows 11).

## Getting started

1. Open **Extensions > Dilan > Settings > Providers and models**:
   - **Add…** a provider (LM Studio, Ollama, OpenAI...), paste its API key if it needs one, **Get models from the server** and **Use this provider**, or
   - with Claude Code installed, **Claude** > **Sign in with your Claude account…**.
2. Open the chat with **Extensions > Dilan > Chat** (`Ctrl+Shift+Alt+Q`).

## Privacy

- The extension has no telemetry and sends nothing to its author.
- Your prompts and the code the agent reads go to the provider you choose (Anthropic for Claude, your API provider, or your own server). With a local model nothing leaves your computer or network.
- API keys are stored encrypted for your Windows user (DPAPI) and only sent to their provider. Your Claude login stays in Claude Code and is never sent to other providers.
- Claude Code has its own data and telemetry settings, described by Anthropic.
- Full details: [privacy statement](https://github.com/dilandau2001/DilanCodeVS/blob/master/PRIVACY.md).

## Cost

The extension is free. The Claude provider uses your Claude plan; paid APIs bill your key. Features that make no model requests (build after a turn, run tests, voice transcription) cost nothing.

---

[Source code](https://github.com/dilandau2001/DilanCodeVS) · [Report a problem](https://github.com/dilandau2001/DilanCodeVS/issues) · [Changelog](https://github.com/dilandau2001/DilanCodeVS/blob/master/CHANGELOG.md) · [Privacy](https://github.com/dilandau2001/DilanCodeVS/blob/master/PRIVACY.md)

Unofficial community project, not affiliated with or endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic.
