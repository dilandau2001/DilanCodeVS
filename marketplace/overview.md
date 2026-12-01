# Dilan Code

An AI coding agent inside Visual Studio. Ask in a chat panel and the agent reads your solution, edits files, builds, runs tests and uses the debugger, while you review every change right in the editor.

Use it with your **Claude account** (Claude Code) or with **other providers and local models**: LM Studio, Ollama, the Anthropic API, OpenAI, Google Gemini, Mistral, DeepSeek, Groq, OpenRouter or any server with the OpenAI or Anthropic API.

## Features

- **Chat panel** with several conversations, history, queued messages, image and file attachments, `@` files and `/` commands.
- **Change review in the editor**: every change of the agent is marked in green and red with **Keep** and **Undo** on each block.
- **Inline chat** to edit a selection, **suggestions** at the caret and **next edit** based on what you just changed.
- **Light bulb** "Fix with Dilan" for errors and warnings, help when the debugger stops on an exception, failing tests from Test Explorer, commit messages, reviews and merge conflicts from Git Changes.
- **Agent tools** that use Visual Studio: build, run tests, read the debugger state, Roslyn rename and format, coverage, UI automation.
- **Voice**: talk to the agent; speech is transcribed on your computer.
- **Providers and models**: switch provider and model from the chat; local models work offline.
- **One settings window** (Extensions > Dilan > Settings) with an explanation of every setting.

## Requirements

- Visual Studio 2022 17.14 or Visual Studio 2026.
- For the Claude provider, the **Claude Code CLI** (`claude.exe`, free to install; [setup guide](https://code.claude.com/docs/en/setup)) and a Claude account. With other providers and local models it is optional: without it Dilan uses its built-in agent. Claude Desktop is not needed.
- A Claude account or subscription only for the Claude provider (Pro, Max, Team or Enterprise). Other providers need their own API key, except local servers, which need nothing.
- WebView2 Runtime (included in Windows 11).

## Getting started

1. Install Claude Code.
2. Open **Extensions > Dilan > Settings > Providers and models**:
   - **Claude**: press **Sign in with your Claude account…**, or
   - **Add…** another provider, paste its API key if it needs one, **Get models from the server** and **Use this provider**.
3. Open the chat with **Extensions > Dilan > Chat** (`Ctrl+Shift+Alt+Q`).

## Privacy

- The extension has no telemetry and sends nothing to its author.
- Your prompts and the code the agent reads go to the provider you choose (Anthropic for Claude, your API provider, or your own server). With a local model nothing leaves your computer or network.
- API keys are stored encrypted for your Windows user (DPAPI) and only sent to their provider. Your Claude login stays in Claude Code and is never sent to other providers.
- Claude Code has its own data and telemetry settings, described by Anthropic.

## Cost

The extension is free. The Claude provider uses your Claude plan; paid APIs bill your key. Features that make no model requests (build after a turn, run tests, voice transcription) cost nothing.

---

Unofficial community project, not affiliated with or endorsed by Anthropic. Claude and Claude Code are trademarks of Anthropic.
