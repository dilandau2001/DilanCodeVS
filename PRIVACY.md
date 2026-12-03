# Privacy

Dilan Code for Visual Studio is a free community extension. This page describes what data it handles and where that data goes.

## What the author receives

Nothing. The extension has no telemetry, no analytics, no crash reports, and no accounts. It never sends data to the author or to any server run by the author.

## What goes to the model provider

To answer you, the extension sends the following to the **model provider you choose** in Extensions > Dilan > Settings > Providers and models:

- your messages, attached images and files;
- the code, files and tool results the agent reads while working (for example file contents, build output, test results, debugger state);
- project instructions such as `CLAUDE.md` or `AGENTS.md`.

Where it goes depends on your choice:

| Provider | Where your data goes |
|---|---|
| Local server (LM Studio, Ollama, ...) | Your computer or your network. Nothing leaves it. |
| Your company's server | That server. |
| An API provider (OpenAI, Google Gemini, Mistral, DeepSeek, Groq, OpenRouter, Anthropic API, ...) | That provider, under its own terms and privacy policy. |
| Claude (through Claude Code) | Anthropic, through the Claude Code CLI, under your Claude account's terms. Claude Code has its own data and telemetry settings, described by Anthropic. |

## Other network connections

The extension only connects elsewhere when you ask for it:

- **Voice models**: when you turn on voice and pick a model, it is downloaded from Hugging Face (`huggingface.co/ggerganov/whisper.cpp`) and checked against a known SHA-256. Speech is transcribed on your computer; audio is never sent anywhere.
- **Agent tools**: tools such as WebFetch, MCP servers, hooks and commands run by the agent can reach the addresses they are given. In the default permission mode the agent asks before running commands, editing files or fetching pages.
- **Links** you click (installation guide, repository) open in your browser.

## What is stored on your computer

- Settings, conversation history and transcripts, in `%LOCALAPPDATA%\DilanCodeVS` and the Visual Studio settings store.
- API keys, encrypted for your Windows user with DPAPI. Each key is only sent to its own provider.
- The proxy password, if you set one, encrypted the same way and only sent to the proxy (and, for Claude Code, in its `HTTPS_PROXY` variable).
- Your Claude login stays in Claude Code. It is never sent to other providers: they run with a separate configuration folder.

You can delete all of it by uninstalling the extension and removing the folder `%LOCALAPPDATA%\DilanCodeVS`.

## Contact

Questions about privacy: open an issue at <https://github.com/dilandau2001/DilanCodeVS/issues> or use the Q&A tab of the Marketplace page.

---

Unofficial community project, not affiliated with or endorsed by Anthropic.
