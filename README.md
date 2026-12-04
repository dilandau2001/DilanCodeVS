# Dilan Code for Visual Studio

An AI coding agent for Visual Studio 2026 (also 2022 17.14), with a chat panel, change review in the editor, editor commands and more than 30 Visual Studio tools for the agent (build, tests, debugger, Roslyn...).

**It works with any model**: a local model (LM Studio, Ollama), your company's model server, an API key (OpenAI, Gemini, Mistral, DeepSeek, the Anthropic API...) or your Claude subscription. Claude is optional: Dilan has its own built-in agent and needs neither Claude Code nor a Claude account, nor internet when the model is local. If you have Claude, Dilan can also use the Claude Code CLI, which adds a few Claude services (see [With or without Claude](#with-or-without-claude)).

Dilan is an independent project, not an Anthropic product. It was called "Claude Code for Visual Studio" until version 0.9; from 1.0.3 it is a different package (`DilanCode.VisualStudio`): uninstall "Claude Code for Visual Studio" or earlier Dilan builds first (Extensions > Manage Extensions). Settings, voice models and conversations are kept (the data moves from `%LOCALAPPDATA%\ClaudeCodeVS` to `%LOCALAPPDATA%\DilanCodeVS` the first time it starts).

## With or without Claude

Dilan has two agent engines (Extensions > Dilan > Settings > General > **Agent engine**):

| | Built-in agent | Claude Code |
|---|---|---|
| What it is | Dilan's own agent, inside the extension | Anthropic's Claude Code CLI (`claude.exe`), driven by Dilan |
| Models | Any provider except the Claude subscription: local models, company servers, API keys | Your Claude subscription, and also the other providers |
| Needs | Nothing else | Claude Code installed; a Claude account for the Claude provider |
| Good for | Computers where Claude Code cannot be installed, offline networks, small local models (its instructions are short) | Claude Pro, Max, Team or Enterprise users |

**Auto** (the default) uses Claude Code when it is installed and the built-in agent otherwise; you can also force either one.

### Works without Claude

Everything below works with the built-in agent and any model, without Claude Code or a Claude account:

- **Chat panel**: tabs, history with search, queued messages and steering, `@` files, `#` context, `/` commands, images, permission modes and cards with diffs, per-turn change summary, context meter, ↶ to undo the changes made since a message, `/btw` side questions.
- **Agent tools**: `Read`, `Glob`, `Grep`, `Edit`, `MultiEdit`, `Write`, `NotebookEdit`, `PowerShell` (also in the background), `WebFetch` (also intranet pages), `TodoWrite`, plus every Visual Studio tool: build, tests, debugger, Roslyn navigation and rename, coverage, profiler, dumps, UI automation of the app being debugged.
- **Subagents** (`general-purpose`, `Explore` and yours from `.claude/agents`), in the foreground or in the background.
- **Skills**, **hooks**, **MCP servers** (stdio and HTTP), **permission rules**, **plugins** and **output styles**, read from the same `.claude` folders, `settings.json` and `.mcp.json` as Claude Code, so a project set up for Claude Code works as is.
- **Instructions** from `CLAUDE.md`, `AGENTS.md`, `CLAUDE.local.md` and `rules` folders, with `@path` imports; custom `/` commands; `/compact`, `/context`, `/cost`, `/init`, `/review`, `/mcp`, `/agents`, `/skills`, `/hooks`, `/help`.
- **Git worktrees** per conversation; automatic summaries of long conversations.
- **Editor**: review marks with Keep and Undo on every change, light bulb fixes, inline chat, code suggestions, next edit, explain, tests, documentation, review, commit messages, merge conflicts, exception help, failing tests.
- **Voice** (local Whisper transcription) and spoken replies.
- **Offline**: with a local or company model nothing leaves your network.

### Needs Claude

Only these need Claude Code, and most of them a Claude account, because they are services of Claude Code or Anthropic:

- Using your **Claude Pro, Max, Team or Enterprise subscription** (Claude models through your account).
- **Plan usage and limits** of your subscription.
- **Remote Control** (continuing the conversation from claude.ai or the Claude app).
- **Claude in Chrome**.
- **Web search** (`WebSearch` runs on Anthropic's servers; `WebFetch` works without Claude).
- The **Claude Code terminal** docked in Visual Studio (Agent in Terminal), and updating or diagnosing the CLI.

With the built-in agent the chat hides these actions.

## Build and install

```powershell
.\build.ps1
```

Close Visual Studio and double-click `src\DilanCodeVS\bin\Release\net472\DilanCodeVS.vsix`. To uninstall: Extensions > Manage Extensions.

Requirements: Visual Studio 2026 or 2022 17.14 and the WebView2 Runtime (included in Windows 11). Nothing else for the built-in agent. Optional: the Claude Code CLI (`claude.exe`, free to install) and a Claude account, to use your Claude subscription.

## Getting started

**With a local model, a company server or an API key** (no Claude needed)

1. Start your model server (for example LM Studio with a model that supports tools, loaded with a large context) or get your API key.
2. Extensions > Dilan > Settings > Providers and models > **Add…** the provider, paste its API key if it needs one, **Get models from the server** and **Use this provider**.
3. If Claude Code is not installed, nothing else is needed. If it is, you can choose General > Agent engine > **Built-in agent** or leave **Auto** (which then uses Claude Code with your provider's model).
4. Open the chat (Extensions > Dilan > Chat) and write.

**With your Claude subscription** (optional)

1. Install Claude Code ([setup guide](https://code.claude.com/docs/en/setup); on Windows, in PowerShell: `irm https://claude.ai/install.ps1 | iex`).
2. Extensions > Dilan > Settings > Providers and models > Claude > **Sign in with your Claude account…**. A console opens and then your browser; Claude Code keeps the login, Dilan never sees your password. If Claude Code is not signed in, the chat also shows a **Sign in** card.
3. Open the chat and write. You can switch between Claude and your other providers at any time with the provider combo at the bottom of the chat.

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
| Fix an error or warning | Hover its squiggle > "Fix with Dilan" (or "Explain with Dilan"); light bulb > "Fix with Dilan"; Error List context menu |
| Explain, edit, document, test, simplify, review or rename the method, property or class at the caret, or the selection | Light bulb (`Ctrl+.`) > Dilan: name > the action |
| Exception while debugging | Bar above the editor: "Ask Dilan" / "Fix with Dilan" |
| Failing tests | Test Explorer context menu |
| Review, commit message, merge conflicts | Git Changes menus, or Extensions > Dilan > Tests and Git |
| Add files and projects to the chat, explain, review, test them | Solution Explorer > Dilan, or drop them on the strip under the panel |
| Talk by voice | `Ctrl+Shift+Alt+V` or the 🎤 button (right-click it for voice settings) |
| Claude Code in a docked terminal connected to the IDE (needs Claude Code) | Extensions > Dilan > Agent in Terminal (click inside it to type) |
| Next / previous change to review | `Ctrl+Shift+Alt+J` / `Ctrl+Shift+Alt+K` |
| Another chat window | Extensions > Dilan > New Chat Window |

## Privacy

- The extension has no telemetry and sends nothing to its author.
- Your prompts and the code the agent reads go to the provider you choose (your own server, your API provider, or Anthropic for Claude). With a local model nothing leaves your computer or network.
- API keys are stored encrypted for your Windows user (DPAPI) and only sent to their provider. Your Claude login stays in Claude Code and is never sent to other providers.
- If you use Claude Code, it has its own data and telemetry settings, described by Anthropic. The built-in agent has none.

Details in [PRIVACY.md](PRIVACY.md).

## Settings

Extensions > Dilan > Settings opens a window with the settings in blocks: **General**, **Providers and models**, **Chat panel**, **Instructions and tools**, **Claude**, **Editor**, **Automation** and **Voice**. Hovering or selecting a setting shows at the bottom what it does and its default value. Changes apply with OK or Apply. The settings are no longer in Tools > Options.

## Agent engine

Extensions > Dilan > Settings > General > **Agent engine** chooses who runs conversations, inline chat, suggestions, quick fixes and next edits:

- **Auto** (default): Claude Code when it is installed, otherwise the built-in agent.
- **Claude Code**: always the CLI.
- **Built-in agent**: always Dilan's own agent. It calls the model of the provider directly.

The built-in agent works with every provider except the Claude subscription (that only works through Claude Code). In detail:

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

What it does not have is listed in [Needs Claude](#needs-claude). Old SSE MCP servers are not supported (HTTP and stdio are).

Hooks, MCP servers and permission rules come from the solution's `.claude` folder and `.mcp.json` too, so they run only after you trust the solution, as with Claude Code.

Its instructions are much shorter than Claude Code's, which suits local models with a small context; small models still sometimes skip tools.

To feel part of Visual Studio, the built-in agent:

- Gets an `<ide_state>` block with each message (when *Include IDE context* is on): active document, caret, selection and the code on screen, the member at the caret, the symbol and warning under the mouse, the Error List and the compiler problems of the file, the last build, the debugger (exception, call stack, locals) and the Output window. Only the latest one stays in the conversation; `getIdeState` refreshes it.
- Knows the solution from the start: its instructions include the projects and the source folders, without bin and obj.
- Finds code like Ctrl+T with `searchCode` and asks the editor tooltip with `quickInfo`.
- Starts with the essential tools only (files, search, shell, build, diagnostics, IDE state) and loads the others by domain (debugger, code, refactoring, testing, editor, profiling, ui, MCP servers) with `LoadTools`.

## Providers and models

The provider is where the model runs; the [agent engine](#agent-engine) is who does the agent work (tools, permissions, edits, review marks) with it. Settings > Providers and models lists the providers; **Claude** (your subscription, through Claude Code) is always in the list but only used if you choose it:

| Provider (Add…) | Server | How |
|---|---|---|
| LM Studio, Ollama (local, free) | `http://localhost:1234`, `http://localhost:11434` | Anthropic API |
| Anthropic API (API key) | `https://api.anthropic.com` | Anthropic API |
| OpenAI, Google Gemini, Mistral, DeepSeek, Groq, OpenRouter | their address | OpenAI API |
| Other server with the OpenAI API (vLLM, llama.cpp, LiteLLM, Azure OpenAI…) | your address (`/v1`) | OpenAI API |
| Other server with the Anthropic API or gateway | your address | Anthropic API |
| Claude (your subscription) | Anthropic | only with Claude Code |

The built-in agent talks both APIs directly. Claude Code only talks the Anthropic API, so for OpenAI servers Dilan runs a local bridge that translates.

- Each provider has a name, its address, its API key and its list of models. **Get models from the server** fills the list (it is not a model request and costs nothing); you can also type model ids.
- In the chat, the first combo at the bottom chooses the provider and the second one its model. With Claude the model is per conversation (Default, Opus, Sonnet, Haiku); with other providers the chosen model is used for everything, including subagents, suggestions and inline chat. Changing provider restarts the open conversations from their next message.
- To go back to your Claude account, choose **Claude** in the provider combo.
- API keys are stored encrypted for your Windows user (DPAPI) and only sent to their server. Local servers do not need one. Paid APIs bill your key.
- With Claude Code and another provider, the CLI runs with its own config folder (`%LOCALAPPDATA%\DilanCodeVS\provider-config`) that never contains your Claude login, so the Claude session is not sent to other servers. Your `settings.json`, `CLAUDE.md`, skills, agents, commands and rules are copied there; conversations are kept separately per provider.
- The bridge listens only on 127.0.0.1 and requires a random token, so other programs cannot use your key through it.
- Local models need a large context: load them with at least 64k tokens (in LM Studio: `lms load <model> -c 65536`). The built-in agent's instructions are short; Claude Code's instructions and tools alone take many thousands of tokens.
- Plan usage, Remote Control and Claude in Chrome only work with Claude.

### Without internet or GitHub

With a local model (LM Studio, Ollama or another server on your network) everything works offline and without a GitHub or Claude account. The built-in agent only talks to your model server (and to MCP servers or pages you configure or ask for). If you use Claude Code with a local model, it runs with telemetry, error reports, updates and other external checks turned off. An automated test runs a turn with tools through a proxy that refuses every outbound connection and checks that nothing was attempted.

Things that use the network only when you click them: the installation guide link, pull requests and GitHub issues (`gh`), updating Claude Code, downloading a voice model and `git pull` before the first message (off by default). Needed once, while online: the extension (a local `.vsix`).

Verified with Gemma 4 12B in LM Studio: the built-in agent reading and editing a file over the Anthropic and the OpenAI APIs, loading a skill and using a subagent; Claude Code reading a file with a tool, directly and through the OpenAI bridge; and that another provider receives its own key and not the Claude session (automated tests).

## Company model server, no internet

For a setup where Visual Studio and the model server are in the company network and neither has internet access.

**On a computer with internet (once)**

1. Get `DilanCodeVS.vsix` (build it with `build.ps1`; the build needs NuGet).
2. Optional, for voice: download the model file from the voice settings and copy it from `%LOCALAPPDATA%\DilanCodeVS\models`.

Claude Code is not needed: the built-in agent is used.

**On each developer computer**

1. Close Visual Studio and install the extension:
   ```powershell
   & "C:\Program Files\Microsoft Visual Studio\18\Professional\Common7\IDE\VSIXInstaller.exe" /quiet DilanCodeVS.vsix
   ```
   The WebView2 runtime is part of Windows 11; on Windows 10 use Microsoft's offline WebView2 installer.
2. In Extensions > Dilan > Settings > Providers and models, **Add…**:
   - **Other server with the OpenAI API** for vLLM, TGI, LiteLLM, llama.cpp, or **Other server with the Anthropic API** if the server offers `/v1/messages` (recent vLLM, LM Studio, Ollama, LiteLLM).
   - Server: `http://llm-server:8000/v1` (your address). API key if the server needs one.
   - **Get models from the server**, choose the model in use, **Use this provider**, **OK**.
   - **Network** (in the same page): the internal CA certificate (`.pem`) if the server uses HTTPS with a company certificate; **Max output tokens** (for example 8192) if the server has a small context; **Connection to the server**: *Direct* (default, usual for a server in the company network) or *Through the proxy*.

No GitHub, Claude account or sign-in is needed. Nothing is downloaded at startup.

**The model server**

- Tool calling must be on. vLLM: `--enable-auto-tool-choice --tool-call-parser <parser for your model>`. LM Studio: a model with tool support. Ollama: a model with tools.
- Context of 64k tokens or more (vLLM `--max-model-len`, LM Studio context length, Ollama `num_ctx`).
- Reachable from the developer computers: LM Studio "Serve on Local Network"; Ollama `OLLAMA_HOST=0.0.0.0`.
- Bigger models follow the agent instructions better. Gemma 4 12B works with the built-in agent but sometimes answers without using a tool; prefer the largest model the server can run.

**Not available without internet**: the features that [need Claude](#needs-claude), downloading voice models (copy them instead), Windows dictation (it is an online service), GitHub pull requests and issues. Client certificates (mutual TLS) are not supported.

Verified with automated tests: a turn with tools against a local model while a proxy refuses every outbound connection (no connection attempted); a company proxy in `HTTPS_PROXY` that does not exclude the model server is bypassed, directly and through the OpenAI bridge; only chains ending in the configured CA are trusted.

## Company proxy

For providers on the internet (OpenAI, the Anthropic API, Gemini...) behind a company proxy. In Extensions > Dilan > Settings > Providers and models, **Network and proxy** (at the end of the list):

- **Proxy**: *Windows proxy* (default: the one of Windows, also an automatic configuration script or WPAD, or `HTTPS_PROXY`), *Manual address* (`http://proxy.company.com:8080`, with addresses reached directly such as `*.corp.local, 10.*`) or *No proxy*.
- **Authentication**: *None*, *Windows user* (NTLM or Kerberos, nothing to type) or *User and password* (Basic, NTLM or Negotiate; `DOMAIN\user` works; the password is stored encrypted with DPAPI).
- **Test these settings** connects to an address (a simple GET, no model request) and says whether the proxy asked for credentials (407, with the schemes it offers), rejected them, or the certificate failed (proxies that inspect HTTPS: set the company CA in the provider or install it in Windows). **Try every combination** tries direct, the Windows proxy without and with the Windows user, and the manual address and user and password if filled in; **Use this** keeps the one that works.

Then set **Connection to the server** to *Through the proxy* in each provider that needs it. WebFetch, HTTP MCP servers and the voice model download always use these settings.

Claude Code (the Claude provider, or Anthropic API providers with the Claude Code engine) gets the proxy in `HTTPS_PROXY`, with the user and password in the address. It cannot use the Windows user with a proxy: use a user and password, or the built-in agent (and the OpenAI bridge), which can. The Claude provider has its own option, *Send Claude Code through the proxy*; off, Claude Code uses the proxy of the environment as in a terminal.

Verified with automated tests on .NET 9 and .NET Framework 4.8: a proxy that asks for Basic authentication answers 407 without credentials and with wrong ones, and lets the request through with the right ones (also `DOMAIN\user`); the provider connection uses it only when set to; manual exceptions and local addresses go direct; `HTTPS_PROXY` and `NO_PROXY` for Claude Code. The Windows user (NTLM/Kerberos) against a real company proxy is not verified.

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

Reading aloud uses the Windows voices; to hear Spanish, install a Spanish voice (Windows Settings > Time & language > Speech). Choosing a language instead of Auto makes transcription about twice as fast (about 3 s per phrase with Small on a 12-thread CPU; Auto about 6 s). Permissions are never approved by voice. Each spoken request is a model request like a typed one.

## Reviewing changes in the editor

Anything the agent changes (chat, light bulb, inline chat, next edit) is marked: new lines in green, removed lines in red, with **✓ Keep** and **✗ Undo** on each block. The panel lists the pending files with "Keep all" and "Undo all". The change is already in the file; keeping only removes the mark. Changes made by shell commands are not marked, and the list is cleared when you switch solutions or close Visual Studio.

## Panel

- Several conversations in tabs (double-click to rename), restored when the solution is reopened.
- History with search, rename and archive.
- Messages sent while the agent works are queued; "Send now" steers the current turn.
- `@` files, `#` context (`#errors`, `#solution`, `#tests`, `#output`, `#changes`, C#/VB symbols), `/` commands, ↑↓ earlier messages, paste or drag files and images, dictation.
- Permission mode, model and effort per tab. `Shift+Tab` cycles the mode, `Esc` stops.
- Permission cards with a risk level; multi-block edits can be accepted block by block.
- Per-turn change summary, context usage, plan limit warnings (Claude), subagent activity, ↶ to rewind.
- Code blocks: insert in the editor, ask to apply, copy. Copy a whole answer.
- `/btw question` asks on the side without interrupting. Suggested next request (`Tab`), off by default.
- The current request stays pinned while scrolling; token estimate for long messages.
- `⋯` > Usage and limits (plan limits with Claude, tokens of the conversation with the built-in agent), Agents and background tasks (with Stop), My prompts, Remote Control (Claude), pull requests on GitHub or Azure DevOps, Settings.
- Skills, agents, commands and rules: install from a folder or `.zip`, disable, remove (moved to a backup).
- Group conversations and auto-archive old ones.
- `⋯` menu, only for the conversation: duplicate, own git worktree, focus view, bookmarks, export, build, review, PR description, conflicts, GitHub issues, failing tests. Everything that is configuration is in Settings.

## Cost

- **Local and company models**: free; Dilan adds no cost.
- **API keys**: every request is billed to your key by its provider, including inline chat, suggestions, fixes and summaries. No paid provider is set up by default.
- **Claude subscription**: requests use your plan's quota. `ANTHROPIC_API_KEY` and `ANTHROPIC_AUTH_TOKEN` are hidden from the CLI (configurable), so it does not bill an API key by mistake. If you enabled paid extra usage on claude.ai, turn it off to avoid paying when your quota runs out.

Automatic suggestions are off by default.

The interface and the prompts sent by menus are in English. If you want answers in another language, say so in your `CLAUDE.md` or `AGENTS.md`.

## Agent tools

| Area | Tools |
|---|---|
| What the user is doing | `getIdeState` (also sent with each message as `<ide_state>`) |
| Solution and build | `getSolutionInfo`, `getProjectGraph`, `buildSolution`, `getDiagnostics` |
| Navigation (Roslyn, C#/VB) | `searchCode` (Go to All, Ctrl+T), `quickInfo`, `findSymbols`, `findReferences`, `findImplementations`, `callHierarchy`, `typeHierarchy` |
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
- **General** also has the **Agent engine** (Auto, Claude Code, Built-in agent).
- **Instructions and tools**: open your and the project's `CLAUDE.md` and `settings.json` (permission rules, hooks), the project's `.mcp.json`; skills, agents, commands and rules (enable, disable, remove, install a skill); list MCP servers and plugins; update and diagnose Claude Code.
- **Claude** (only for Claude Code): `claude.exe` path, initial Claude model, another account folder (`CLAUDE_CONFIG_DIR`), allow `ANTHROPIC_API_KEY` (off), Claude in Chrome.
- **Editor**: automatic suggestions (off), model for suggestions, help on exceptions.
- **Automation**: build, run tests or a command after a turn with changes, `git pull` before the first message.
- **Voice**: interaction, model size, language, microphone.

## What it does not do

- Copilot-like completions as you type: suggestions are on demand and take a full model request. "Next edit" is on demand and limited to the current file.
- Buttons inside the Visual Studio exception popup (it does not accept third-party buttons).
- Test Explorer buttons act on all failing tests, not on the selected one.
- Managed data breakpoints and decompilation. `profileSample` is a coarse sampler, not the Visual Studio profiler.
- Math formulas are shown as plain text.
- Claude's fast mode (billed as extra usage) is deliberately not offered, and no paid provider is enabled by default.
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

Built-in agent (1.1 and 1.2): verified with automated tests against a scripted model server (tools, permissions, rewind, plan mode, commands, compaction, subagents, skills, hooks, permission rules, stdio and HTTP MCP servers, plugins, output styles, worktrees, background commands) and live with Gemma 4 12B in LM Studio. Visual Studio loads it without errors; its use from the panel inside Visual Studio is not verified yet.

**Not verified**: a conversation with real edits inside Visual Studio, light bulb fix, inline chat, suggestions and next edit, clicking the new menu buttons, drag and drop, `#` references, `debugAttach`, `openDump`, dictation.

```powershell
dotnet test tests\DilanCodeVS.Tests
```

`CLAUDE_VS_LMSTUDIO=<model>` adds tests of the built-in agent against a local LM Studio (free); `CLAUDE_VS_LIVE=1` adds tests against the real Claude Code CLI (no cost); `CLAUDE_VS_LIVE_MODEL=1` adds turns that use Claude quota.

## Layout

- `src/DilanCodeVS.Core`: the built-in agent (`Agent/`), providers, IDE protocol (MCP over WebSocket), Claude Code stream-json session, pseudo console and logic independent of Visual Studio.
- `src/DilanCodeVS.Voice`: separate transcription process, so its native libraries and dependencies stay out of Visual Studio.
- `src/DilanCodeVS`: VSIX package, editor integration and panel (`Web/`).

Code comments are in Spanish. The Claude Code CLI protocols have no official specification; a CLI update could break the Claude Code engine (the built-in agent does not depend on them).

## License

MIT. See [LICENSE.txt](LICENSE.txt). Third-party components: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
