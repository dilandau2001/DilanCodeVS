# Changelog

## 1.0.3

- New package identity `DilanCode.VisualStudio` (publisher Dilandau): uninstall earlier builds before installing it. Settings and data are kept.
- MIT license.
- Source comments in English.

## 1.0.2

- Extensions > Dilan > About Dilan Code: version, what the extension does and links.
- The Dilan items in the Test Explorer and Git Changes menus are no longer duplicated and show the Dilan icon.

## 1.0.1

- Settings: new **Instructions and tools** block (CLAUDE.md and settings.json files, skills, agents, commands and rules, MCP servers, plugins, update and diagnose Claude Code) and the chat preferences in **Chat panel**.
- The `⋯` menu of the chat only has conversation actions; configuration is in Settings.
- Claude account: shows whether Claude Code is signed in, with buttons to sign in, use another account or sign out. The chat shows a sign-in card when it is needed.
- Every setting, menu item and chat control has an explanation (tooltips and the help panel of the settings window).

## 1.0.0

- Renamed from "Claude Code for Visual Studio" to **Dilan Code**: it works with Claude and with other providers. Installing it upgrades the previous version and keeps settings, voice models and conversations.
- Extensions > Dilan menu, and the Dilan icon on every command.
- Settings window (Extensions > Dilan > Settings) organised in blocks, with an explanation of each setting. Settings left Tools > Options.
- Several providers at the same time, each with its models: Claude (your account), LM Studio, Ollama, Anthropic API, OpenAI, Google Gemini, Mistral, DeepSeek, Groq, OpenRouter and any server with the OpenAI or Anthropic API.
- Provider and model combos at the bottom of the chat.

## 0.9

- Model provider: Claude, Anthropic-compatible or OpenAI-compatible servers; works without internet with local models; company model servers (proxy bypass, internal CA, output limit).

## 0.8 and earlier

- Chat panel, change review in the editor, inline chat and suggestions, next edit, voice, agent tools (build, tests, debugger, Roslyn refactorings, coverage, UI automation), skills and rules management, conversation history.
