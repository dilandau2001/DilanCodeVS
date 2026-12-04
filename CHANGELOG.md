# Changelog

## 1.3.1

- **The agent sees what you see.** With *Include IDE context* on, each message carries an `<ide_state>` block: the active document with the caret, the selection and the code on screen, the member the caret is in, where the mouse last rested (the symbol with its type and documentation, and the warning or error under it), the Error List and the compiler problems of the file, the last build, the debugger (exception, call stack, locals) and the Output window. Only the latest state is kept in the conversation. The new `getIdeState` tool refreshes it.
- **`searchCode`**, like Go to All (Ctrl+T): types, members and files by name, CamelCase initials (`CuSe` finds `CustomerService`) or fragments, skipping bin and obj.
- **`quickInfo`**: what the editor tooltip shows for a symbol at a line and column (kind, signature, type, documentation, declaration) plus the problems of that line.
- **Built-in agent:** tools grouped by domain (debugger, code, refactoring, testing, editor, profiling, ui...). The model starts with the essential ones and loads a domain with `LoadTools` when it needs it, so small models are not swamped by fifty tool definitions. The instructions now include a map of the solution (projects and source folders) and tell the model to read the IDE state first, to search with `searchCode`, Grep, Glob and the new `LS`, and never to look in bin or obj. `Read` finds a file by name when the path is wrong.

## 1.3.0

- **Network and proxy** (Settings > Providers and models): Windows proxy, manual address (with addresses reached directly) or no proxy; authentication with nothing, the Windows user (NTLM/Kerberos) or a user and password (stored encrypted). **Test these settings** explains a failure (407, wrong credentials, certificate); **Try every combination** finds the one that works.
- Each provider chooses *Direct* or *Through the proxy*. WebFetch, HTTP MCP servers and the voice model download use the proxy settings. Claude Code gets the proxy in HTTPS_PROXY (with the user and password); the Claude provider can opt in.
- First Marketplace release, as Preview.
- Privacy statement (PRIVACY.md) and third-party notices, included in the package.
- The Claude page in Providers and models no longer says that other providers need Claude Code.

## 1.2.2

- Hovering an error or warning squiggle shows **Fix with Dilan** and **Explain with Dilan** in its tooltip.
- "Fix with Dilan" appears higher in the light bulb of lines with errors or warnings.

## 1.2.1

- Light bulb (Ctrl+.) > **Dilan** on any method, property, class or selection: explain, edit with instructions, add documentation, write unit tests, simplify, find bugs, suggest better names and add to chat. Before, Dilan only appeared on lines with errors or warnings.

## 1.2.0

- The built-in agent now does almost everything Claude Code does:
  - **Subagents** with the Task tool (general-purpose, Explore and yours from .claude/agents), in the foreground or in the background, shown in Agents and background tasks.
  - **Skills** (Skill tool and /name), **hooks** (PreToolUse, PostToolUse, UserPromptSubmit, Stop, SubagentStop, SessionStart, SessionEnd, PreCompact, Notification), **MCP servers** over stdio and HTTP (.mcp.json, ~/.claude.json, plugins), **permission rules** of settings.json, Claude Code **plugins**, **output styles** and **git worktrees**.
  - New tools: WebFetch, NotebookEdit, PowerShell in the background with TaskOutput and TaskStop.
  - Rules folders and @path imports in CLAUDE.md; /cost, /init, /review, /mcp, /agents, /skills and /hooks.
  - Usage and limits shows the tokens of the conversation.
- Only Remote Control, plan usage, Claude in Chrome, web search and the Claude Code terminal still need Claude Code.

## 1.1.0

- **Built-in agent**: Dilan works without the Claude Code CLI with LM Studio, Ollama, company servers and API keys (Settings > General > Agent engine: Auto, Claude Code or Built-in agent). It calls the model directly and has its own file, search, PowerShell and to-do tools plus all the Visual Studio tools, permission modes and cards, review marks, undo since a message, CLAUDE.md and AGENTS.md, / commands, automatic summaries of long conversations and history.
- Inline chat, suggestions, quick fixes and next edits also work without the CLI.
- Without Claude Code the chat hides what needs it (terminal, worktrees, Remote Control, plan usage, background agents) and explains how to choose a provider when the Claude account is selected.

## 1.0.5

- runTests works with Microsoft.Testing.Platform projects without the TrxReport extension (for example xUnit v3): the results are read from the test output, and filters use the syntax of xUnit v3.
- About, README and Marketplace page say clearly that the Claude Code CLI is the agent engine for every provider, and that a Claude account is only needed for the Claude provider.

## 1.0.4

- Voice: microphones with a low gain (such as gaming headsets) are heard: lower speech threshold, and pressing again sends what was said even when no phrase was detected. When nothing is heard it says so and how to choose the microphone.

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
