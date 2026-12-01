# Dilan Code for Visual Studio

Visual Studio 2026 extension (also targets 2022 17.14): an AI coding agent with a chat panel, change review in the editor and agent tools. It works with your Claude account or with other providers and local models. The agent is your own Claude Code CLI (`claude`) or, where it cannot be installed, Dilan's built-in agent; this is not an Anthropic product.

It was called "Claude Code for Visual Studio" until version 0.9. From 1.0.3 it is a different package (`DilanCode.VisualStudio`): uninstall "Claude Code for Visual Studio" or earlier Dilan builds first (Extensions > Manage Extensions). Settings, voice models and conversations are kept (the data moves from `%LOCALAPPDATA%\ClaudeCodeVS` to `%LOCALAPPDATA%\DilanCodeVS` the first time it starts).

## Build and install

```powershell
.\build.ps1
```

Close Visual Studio and double-click `src\DilanCodeVS\bin\Release\net472\DilanCodeVS.vsix`. To uninstall: Extensions > Manage Extensions.

Requirements: the WebView2 Runtime (included in Windows 11). For the Claude provider, the Claude Code CLI (`claude.exe`, free to install) and a Claude account. With other providers and local models the CLI is optional: without it the built-in agent is used (see [Agent engine](#agent-engine)). Claude Desktop is not needed. When changing the version number, delete `bin` and `obj` before building.

## Getting started

1. **Install Claude Code** if you can ([setup guide](https://code.claude.com/docs/en/setup); on Windows, in PowerShell: `irm https://claude.ai/install.ps1 | iex`). It is needed for the Claude provider. Without it Dilan uses its built-in agent with the other providers.
2. **Choose how to use it**:
   - **With your Claude account** (Pro, Max, Team or Enterprise): Extensions > Dilan > Settings > Providers and models > Claude > **Sign in with your Claude account…**. A console opens and then your browser; Claude Code keeps the login, Dilan never sees your password. If Claude Code is not signed in, the chat also shows a **Sign in** card.
   - **With another provider or a local model**: in the same page, **Add…** a provider, paste its API key if it needs one, **Get models from the server** and **Use this provider**.
3. Open the chat (Extensions > Dilan > Chat) and write.

Every setting has an explanation: hover it or select it and read the panel at the bottom of the settings window. Menu items and chat controls explain themselves in their tooltips.

## Where things are

Everything of the extension carries the Dilan icon. The main menu is **Extensions > Dilan**.

| Action | How |
|---|---|
| Open the chat panel | Extensions > Dilan > Chat, or `Ctrl+Shift+Alt+Q` |
| Settings | Extensions > Dilan > Settings…, or `⋯` > Settings in the panel |
| Version, information and link to this repository | Extensions > Dilan > About Dilan Code… |
| Change provider or model | The provider and model combos at the bottom of the chat |
| Mention the selection | Editor context menu > Dilan: Add Selection to Chat, or `Ctrl+Shift+Alt+M` |
| Inline chat (edit the selection) | `Ctrl+Shift+Alt+Enter`, or editor > Dilan > Edit with Instructions |
| Suggest code at the caret | `Ctrl+Alt+Space`; `Tab` accepts, `Esc` dismisses |
| Suggest the next edit (based on what you just changed) | `Ctrl+Shift+Alt+N` |
| Explain, fix, tests, document, simplify, review, names, adapt pasted code, conditional breakpoint | Editor context menu (Dilan: …) and its Dilan submenu |
| Explain an identifier | Link in the hover tooltip |
| Fix an error or warning | Light bulb > "Fix with Dilan" (or "Explain"); Error List context menu |
| Exception while debugging | Bar above the editor: "Ask Dilan" / "Fix with Dilan" |
| Failing tests | Test Explorer context menu |
| Review, commit message, merge conflicts | Git Changes menus, or Extensions > Dilan > Tests and Git |
| Add files and projects to the chat, explain, review, test them | Solution Explorer > Dilan, or drop them on the strip under the panel |
| Talk by voice | `Ctrl+Shift+Alt+V` or the 🎤 button (right-click it for voice settings) |
| The agent CLI in a docked terminal connected to the IDE | Extensions > Dilan > Agent in Terminal (click inside it to type) |
| Next / previous change to review | `Ctrl+Shift+Alt+J` / `Ctrl+Shift+Alt+K` |
| Another chat window | Extensions > Dilan > New Chat Window |

## Privacy

- The extension has no telemetry and sends nothing to its author.
- Your prompts and the code the agent reads go to the provider you choose (Anthropic for Claude, your API provider, or your own server). With a local model nothing leaves your computer or network.
- API keys are stored encrypted for your Windows user (DPAPI) and only sent to their provider. Your Claude login stays in Claude Code and is never sent to other providers.
- Claude Code has its own data and telemetry settings, described by Anthropic.

## Settings

Extensions > Dilan > Settings opens a window with the settings in blocks: **General**, **Providers and models**, **Chat panel**, **Instructions and tools**, **Claude**, **Editor**, **Automation** and **Voice**. Hovering or selecting a setting shows at the bottom what it does and its default value. Changes apply with OK or Apply. The settings are no longer in Tools > Options.

## Agent engine

Extensions > Dilan > Settings > General > **Agent engine** chooses who runs conversations, inline chat, suggestions, quick fixes and next edits:

- **Auto** (default): Claude Code when it is installed, otherwise the built-in agent.
- **Claude Code**: always the CLI.
- **Built-in agent**: always Dilan's own agent, for computers where Claude Code cannot be installed. It calls the model of the provider directly.

The built-in agent works with LM Studio, Ollama, company servers and API keys (OpenAI, Gemini, Mistral, the Anthropic API...), not with a Claude account (that only works through Claude Code). It has:

- Tools with the same names and inputs as Claude Code: `Read`, `Glob`, `Grep`, `Edit`, `MultiEdit`, `Write`, `NotebookEdit`, `PowerShell` (also in the background, with `TaskOutput` and `TaskStop`), `WebFetch` (also intranet pages), `TodoWrite`, `Skill` and `Task`, plus every Visual Studio tool (build, tests, debugger, Roslyn, coverage, UI automation...).
- **Subagents** with the `Task` tool: `general-purpose`, `Explore` (read-only) and yours from `.claude/agents` (with their `tools` and prompt). They work on their own, in the foreground or in the background, and appear in Agents and background tasks with Stop.
- **Skills** from `.claude/skills` (user and project): listed for the model, loaded with the `Skill` tool and usable as `/name`.
- **Hooks** of `settings.json` and plugins: `PreToolUse` (block, allow, ask or change the input), `PostToolUse`, `UserPromptSubmit`, `Stop`, `SubagentStop`, `SessionStart`, `SessionEnd`, `PreCompact` and `Notification`, with the same JSON input and output as Claude Code. Commands run in Git Bash when it is installed, otherwise in cmd.exe.
- **MCP servers** of `.mcp.json`, `~/.claude.json` (user and local) and plugins, over stdio or HTTP, with `${VAR}` in their configuration. MCP servers shows them and turns them on and off.
- **Permission rules** of `settings.json` (`allow`, `ask` and `deny`, such as `Bash(git status:*)`, `Edit(src/**)`, `Read(.env)`, `WebFetch(domain:...)` or `mcp__server`). Bash rules apply to PowerShell.
- **Plugins** installed with Claude Code (`~/.claude/plugins`): their commands, skills, agents, hooks and MCP servers; disabled plugins are skipped.
- **Output styles**: Explanatory, Learning and yours from `.claude/output-styles`.
- **Git worktrees**: New in a git worktree creates `.claude\worktrees\<name>` on a branch `worktree-<name>`, like Claude Code.
- Permission modes (ask before edits, edit automatically, plan, auto, bypass), permission cards with diffs and accepting some blocks, review marks in the editor and ↶ to undo the changes made since a message.
- Instructions from `CLAUDE.md`, `.claude/CLAUDE.md`, `CLAUDE.local.md`, `AGENTS.md` and the `rules` folders, with `@path` imports; `/` commands from `.claude/commands`; `/compact`, `/context`, `/cost`, `/init`, `/review`, `/mcp`, `/agents`, `/skills`, `/hooks`, `/help` and `/btw`.
- Long conversations are summarized automatically when they fill 75% of the context (65k tokens by default).
- Conversations are saved and listed in History like Claude Code's. Usage and limits shows the tokens of the conversation.
- Inline chat, suggestions, quick fixes and next edits call the model directly.

Not available with the built-in agent, because they are services of Claude Code or of Anthropic: Remote Control, plan usage and limits, Claude in Chrome, web search (`WebSearch` runs on Anthropic's servers; `WebFetch` does work), the Claude Code terminal and updating or diagnosing the CLI. The chat hides those actions. Old SSE MCP servers are not supported (HTTP and stdio are).

Hooks, MCP servers and permission rules come from the solution's `.claude` folder and `.mcp.json` too, so they run only after you trust the solution, as with Claude Code.

Its instructions are much shorter than Claude Code's, which suits local models with a small context; small models still sometimes skip tools.

## Providers and models

By default the extension uses Claude Code with your Claude account (the **Claude** provider, which is always there). In Settings > Providers and models you can add other providers; Claude Code keeps doing the agent work (tools, permissions, edits, review marks) with their models:

| Provider (Add…) | Server | How |
|---|---|---|
| LM Studio, Ollama (local, free) | `http://localhost:1234`, `http://localhost:11434` | Anthropic API, direct |
| Anthropic API (API key) | `https://api.anthropic.com` | Anthropic API, direct |
| OpenAI, Google Gemini, Mistral, DeepSeek, Groq, OpenRouter | their address | through a local bridge that translates the OpenAI API |
| Other server with the OpenAI API (vLLM, llama.cpp, LiteLLM, Azure OpenAI…) | your address (`/v1`) | through the local bridge |
| Other server with the Anthropic API or gateway | your address | direct |

- Each provider has a name, its address, its API key and its list of models. **Get models from the server** fills the list (it is not a model request and costs nothing); you can also type model ids.
- In the chat, the first combo at the bottom chooses the provider and the second one its model. With Claude the model is per conversation (Default, Opus, Sonnet, Haiku); with other providers the chosen model is used for everything, including subagents, suggestions and inline chat. Changing provider restarts the open conversations from their next message.
- To go back to your Claude account, choose **Claude** in the provider combo.
- API keys are stored encrypted for your Windows user (DPAPI) and only sent to their server. Local servers do not need one. Paid APIs bill your key.
- With another provider the CLI runs with its own config folder (`%LOCALAPPDATA%\DilanCodeVS\provider-config`) that never contains your Claude login, so the Claude session is not sent to other servers. Your `settings.json`, `CLAUDE.md`, skills, agents, commands and rules are copied there; conversations are kept separately per provider.
- The bridge listens only on 127.0.0.1 and requires a random token, so other programs cannot use your key through it.
- Local models need a large context: load them with at least 64k tokens (in LM Studio: `lms load <model> -c 65536`). Claude Code's instructions and tools alone take many thousands of tokens.
- Plan usage, Remote Control and Claude in Chrome only work with Claude.

### Without internet or GitHub

With a local model (LM Studio, Ollama or another server on your network) everything works offline and without a GitHub or Claude account: the CLI runs with telemetry, error reports, updates and other external checks turned off, and only talks to your server. An automated test runs a turn with tools through a proxy that refuses every outbound connection and checks that the CLI attempted none (a control test confirms the proxy does see the traffic of the Claude provider).

Things that use the network only when you click them: the installation guide link, pull requests and GitHub issues (`gh`), updating the CLI, downloading a voice model and `git pull` before the first message (off by default). Needed once, while online: the extension (a local `.vsix`) and the Claude Code CLI; neither needs GitHub. User-level MCP servers (in `~/.claude.json`) are not used with other providers; project `.mcp.json` servers are.

Verified: Claude Code reading a file with a tool and answering, with Gemma 4 12B in LM Studio both directly and through the OpenAI bridge; and that another provider receives its own key and not the Claude session (automated tests).

## Company model server, no internet

For a setup where Visual Studio and the model server are in the company network and neither has internet access.

**On a computer with internet (once)**

1. Get `DilanCodeVS.vsix` (build it with `build.ps1`; the build needs NuGet).
2. Get the Claude Code CLI binary (`claude.exe`, a single file), following Anthropic's terms and your company's policy.
3. Optional, for voice: download the model file from the voice settings and copy it from `%LOCALAPPDATA%\DilanCodeVS\models`.

**On each developer computer**

1. Copy `claude.exe` to `%USERPROFILE%\.local\bin\` (or anywhere, and set Extensions > Dilan > Settings > Claude > claude.exe path).
2. Close Visual Studio and install the extension:
   ```powershell
   & "C:\Program Files\Microsoft Visual Studio\18\Professional\Common7\IDE\VSIXInstaller.exe" /quiet DilanCodeVS.vsix
   ```
   The WebView2 runtime is part of Windows 11; on Windows 10 use Microsoft's offline WebView2 installer.
3. In Extensions > Dilan > Settings > Providers and models, **Add…**:
   - **Other server with the OpenAI API** for vLLM, TGI, LiteLLM, llama.cpp, or **Other server with the Anthropic API** if the server offers `/v1/messages` (recent vLLM, LM Studio, Ollama, LiteLLM).
   - Server: `http://llm-server:8000/v1` (your address). API key if the server needs one.
   - **Get models from the server**, choose the model in use, **Use this provider**, **OK**.
   - **Network** (in the same page): the internal CA certificate (`.pem`) if the server uses HTTPS with a company certificate; **Max output tokens** (for example 8192) if the server has a small context; the server is reached directly, without the system proxy, unless you tick it.

No GitHub, Claude account or sign-in is needed. Nothing is downloaded at startup.

**The model server**

- Tool calling must be on. vLLM: `--enable-auto-tool-choice --tool-call-parser <parser for your model>`. LM Studio: a model with tool support. Ollama: a model with tools.
- Context of 64k tokens or more (vLLM `--max-model-len`, LM Studio context length, Ollama `num_ctx`): Claude Code's instructions and tools take many thousands of tokens.
- Reachable from the developer computers: LM Studio "Serve on Local Network"; Ollama `OLLAMA_HOST=0.0.0.0`.
- Bigger models follow the agent instructions better. In our tests Gemma 4 12B sometimes answered without using the tool it was asked to use; prefer the largest model the server can run.

**Not available without internet**: Claude-only features (plan usage, Remote Control, Claude in Chrome), downloading voice models (copy them instead), Windows dictation (it is an online service), GitHub pull requests and issues. Client certificates (mutual TLS) are not supported.

Verified with automated tests: a turn with tools against a local model while a proxy refuses every outbound connection (no connection attempted); a company proxy in `HTTPS_PROXY` that does not exclude the model server is bypassed, directly and through the OpenAI bridge; only chains ending in the configured CA are trusted.

## Voice

Speech is transcribed on your computer with Whisper; audio is not sent anywhere and the temporary file is deleted after each phrase. Nothing extra ships in the VSIX: the first time, choose a model in the voice settings and download it (from huggingface.co, checked by SHA-256, stored in `%LOCALAPPDATA%\DilanCodeVS\models`).

| Model | Download |
|---|---|
| Tiny | 32 MB |
| Base | 60 MB |
| Small (default) | 190 MB |
| Small full | 488 MB |

Interaction, model, language and microphone can be changed at any time (voice settings or Extensions > Dilan > Settings > Voice):

- **Shortcut, spoken reply** (default): press, talk while you stay in the editor; it is sent when you pause. The start of the reply is read aloud.
- **Shortcut, written reply**: the same without reading aloud.
- **Always listening**: the microphone stays on until you press again; only phrases starting with "Dilan" are sent ("Claude" still works). "Dilan, stop" interrupts.
- **Windows dictation**: Win+H in the input box, no download.

Reading aloud uses the Windows voices; to hear Spanish, install a Spanish voice (Windows Settings > Time & language > Speech). Choosing a language instead of Auto makes transcription about twice as fast (about 3 s per phrase with Small on a 12-thread CPU; Auto about 6 s). Permissions are never approved by voice. Each spoken request uses quota like a typed one.

## Reviewing changes in the editor

Anything the agent changes (chat, light bulb, inline chat, next edit) is marked: new lines in green, removed lines in red, with **✓ Keep** and **✗ Undo** on each block. The panel lists the pending files with "Keep all" and "Undo all". The change is already in the file; keeping only removes the mark. Changes made by shell commands are not marked, and the list is cleared when you switch solutions or close Visual Studio.

## Panel

- Several conversations in tabs (double-click to rename), restored when the solution is reopened.
- History with search, rename and archive.
- Messages sent while the agent works are queued; "Send now" steers the current turn.
- `@` files, `#` context (`#errors`, `#solution`, `#tests`, `#output`, `#changes`, C#/VB symbols), `/` commands, ↑↓ earlier messages, paste or drag files and images, dictation.
- Permission mode, model and effort per tab. `Shift+Tab` cycles the mode, `Esc` stops.
- Permission cards with a risk level; multi-block edits can be accepted block by block.
- Per-turn change summary, context usage, plan limit warnings, subagent activity, ↶ to rewind.
- Code blocks: insert in the editor, ask to apply, copy. Copy a whole answer.
- `/btw question` asks on the side without interrupting. Suggested next request (`Tab`), off by default.
- The current request stays pinned while scrolling; token estimate for long messages.
- `⋯` > Usage and limits, Agents and background tasks (with Stop), My prompts, Remote Control, pull requests on GitHub or Azure DevOps, Settings.
- Skills, agents, commands and rules: install from a folder or `.zip`, disable, remove (moved to a backup).
- Group conversations and auto-archive old ones.
- `⋯` menu, only for the conversation: duplicate, own git worktree, focus view, bookmarks, export, build, review, PR description, conflicts, GitHub issues, failing tests. Everything that is configuration is in Settings.

## Cost

Uses your subscription. `ANTHROPIC_API_KEY` and `ANTHROPIC_AUTH_TOKEN` are hidden from the CLI (configurable). Every request uses quota, including inline chat, suggestions, fixes and `/compact`. Automatic suggestions are off. If you enabled paid extra usage on claude.ai, turn it off to avoid paying when your quota runs out.

The interface and the prompts sent by menus are in English. If you want answers in another language, say so in your `CLAUDE.md`.

## Agent tools

| Area | Tools |
|---|---|
| Solution and build | `getSolutionInfo`, `getProjectGraph`, `buildSolution`, `getDiagnostics` |
| Navigation (Roslyn, C#/VB) | `findSymbols`, `findReferences`, `findImplementations`, `callHierarchy`, `typeHierarchy` |
| Tests | `listTests`, `runTests` (can repeat to catch flaky tests), `debugTest` |
| Debugger | `debugStart`, `debugControl`, `debugState`, `debugThreads`, `debugProcesses`, `debugAttach`, `setBreakpoint` (conditional, when-changed, tracepoint), `breakOnException`, `evaluateExpression` |
| Performance and crashes | `profileSample`, `openDump` |
| Coverage and refactoring | `testCoverage`, `renameSymbol`, `formatDocument`, `addFileToProject` |
| The app being debugged | `uiTree`, `uiAction` (UI Automation) |
| Observation and results | `readOutput`, `captureWindow`, `reportFindings`, `setClipboard` |

Read-only tools do not ask. The first time the agent runs in a folder you are asked to confirm that you trust it.

## Settings by block

- **General**: initial permission mode, bypass permissions (off), open diffs automatically, protect secret files (on), external terminal, shell commands in the Output window.
- **Providers and models**: the providers, their keys and models, and the one in use.
- **Chat panel**: send with Ctrl+Enter, show thinking, pin the current request, text size, restore conversations, taskbar notification, sound, suggest the next request, archive after days.
- **Instructions and tools**: open your and the project's `CLAUDE.md` and `settings.json` (permission rules, hooks), the project's `.mcp.json`; skills, agents, commands and rules (enable, disable, remove, install a skill); list MCP servers and plugins; update and diagnose Claude Code.
- **Claude**: `claude.exe` path, initial Claude model, another account folder (`CLAUDE_CONFIG_DIR`), allow `ANTHROPIC_API_KEY` (off), Claude in Chrome.
- **Editor**: automatic suggestions (off), model for suggestions, help on exceptions.
- **Automation**: build, run tests or a command after a turn with changes, `git pull` before the first message.
- **Voice**: interaction, model size, language, microphone.

## What it does not do

- Copilot-like completions: suggestions are slower because each goes through the CLI. "Next edit" is on demand and limited to the current file.
- Buttons inside the Visual Studio exception popup (it does not accept third-party buttons).
- Test Explorer buttons act on all failing tests, not on the selected one.
- Managed data breakpoints and decompilation. `profileSample` is a coarse sampler, not the Visual Studio profiler.
- Math formulas are shown as plain text.
- Fast mode (billed as extra usage) and paid providers are deliberately not offered.
- `openDump` only opens the dump; you start debugging it from its summary page.
- Voice needs an x64 CPU with AVX, and transcribes on the CPU only.
- Other agents (Codex, Cursor…), more UI languages or Claude Design from the panel.
- `debugTest` needs SDK-style projects without Microsoft.Testing.Platform.
- In a worktree session, Visual Studio's build, tests and debugger still act on your main checkout.

The Git Changes and Test Explorer buttons are added to menus found by name; a Visual Studio update could stop them from appearing.

## Verification status

Verified in Visual Studio Professional 2026 without calling the model: agent tools (called directly), editor review marks and Undo, panel pending list, Error List findings, exception bar, docked terminal (rendering and keyboard), menu buttons present in Git Changes and Test Explorer, value-change breakpoint, sampling profiler.

Verified with automated tests and a fake CLI (`tests/FakeClaude`): snapshot before each edit, quick-fix protocol, review logic, pseudo console.

Voice: the transcription helper was verified with synthesized English audio, and the settings panel inside Visual Studio. Recording from a microphone, spoken replies, the in-panel model download and Spanish recognition are not verified.

Added in 0.8.0. Verified in Visual Studio without the model: `renameSymbol`, `testCoverage`, opening a second chat window. Verified only by tests, a browser preview of the panel or control requests to the real CLI: the new panel features. Not verified: side questions, prompt suggestions, Remote Control, Claude in Chrome, change navigation, after-turn actions, `formatDocument` on a file that needs changes, `addFileToProject`, `uiTree` and `uiAction` against a running app.

**Not verified**: a conversation with real edits, light bulb fix, inline chat, suggestions and next edit, clicking the new menu buttons, drag and drop, `#` references, `debugAttach`, `openDump`, dictation.

```powershell
dotnet test tests\DilanCodeVS.Tests
```

`CLAUDE_VS_LIVE=1` adds tests against the real CLI (no cost); `CLAUDE_VS_LIVE_MODEL=1` adds turns that use quota.

## Layout

- `src/DilanCodeVS.Core`: IDE protocol (MCP over WebSocket), stream-json session, pseudo console and logic independent of Visual Studio.
- `src/DilanCodeVS.Voice`: separate transcription process, so its native libraries and dependencies stay out of Visual Studio.
- `src/DilanCodeVS`: VSIX package, editor integration and panel (`Web/`).

Code comments are in Spanish. The CLI protocols have no official specification; a CLI update could break them.

## License

MIT. See [LICENSE.txt](LICENSE.txt).
