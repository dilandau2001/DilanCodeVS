# Claude Code for Visual Studio (unofficial)

Visual Studio 2026 extension (also targets 2022 17.14) that integrates Claude Code. It drives your own `claude` CLI; it is not an Anthropic product.

## Build and install

```powershell
.\build.ps1
```

Close Visual Studio and double-click `src\ClaudeCodeVS\bin\Release\net472\ClaudeCodeVS.vsix`. To uninstall: Extensions > Manage Extensions.

Requirements: Claude Code CLI signed in, and the WebView2 Runtime (included in Windows 11). When changing the version number, delete `bin` and `obj` before building.

## Where things are

| Action | How |
|---|---|
| Open the chat panel | Tools > Claude Code, or `Ctrl+Shift+Alt+Q` |
| Mention the selection | Editor context menu, or `Ctrl+Shift+Alt+M` |
| Inline chat (edit the selection) | `Ctrl+Shift+Alt+Enter`, or editor > Claude > Edit with Instructions |
| Suggest code at the caret | `Ctrl+Alt+Space`; `Tab` accepts, `Esc` dismisses |
| Suggest the next edit (based on what you just changed) | `Ctrl+Shift+Alt+N` |
| Explain, fix, tests, document, simplify, review, names, adapt pasted code, conditional breakpoint | Editor context menu and its Claude submenu |
| Explain an identifier | Link in the hover tooltip |
| Fix an error or warning | Light bulb > "Fix with Claude" (or "Explain"); Error List context menu |
| Exception while debugging | Bar above the editor: "Ask Claude" / "Fix with Claude" |
| Failing tests | Test Explorer context menu |
| Review, commit message, merge conflicts | Git Changes menus, or Tools > Claude: Tests and Git |
| Add files and projects to the chat, explain, review, test them | Solution Explorer > Claude, or drop them on the strip under the panel |
| Talk to Claude by voice | `Ctrl+Shift+Alt+V` or the 🎤 button (right-click it for voice settings) |
| CLI in a docked terminal connected to the IDE | Tools > Claude Code in Terminal (click inside it to type) |
| Next / previous change to review | `Ctrl+Shift+Alt+J` / `Ctrl+Shift+Alt+K` |
| Another chat window | Tools > Claude: New Chat Window |

## Model provider

By default the extension uses Claude Code with your Claude account. In `⋯` > Model provider (or the button with the model name in the header) you can switch to another model; Claude Code keeps doing the agent work (tools, permissions, edits, review marks) with that model:

| Provider | Server | How |
|---|---|---|
| LM Studio | `http://localhost:1234` | Anthropic API, direct |
| Ollama | `http://localhost:11434` | Anthropic API, direct |
| Other Anthropic-compatible server or gateway | your address | direct |
| OpenAI, Azure OpenAI, vLLM, llama.cpp and other OpenAI-compatible servers | your address (`/v1`) | through a local bridge that translates the API |

- **List models** asks the server for its models; choose one. It is used for everything, including subagents, suggestions and inline chat.
- The API key is stored encrypted for your Windows user (DPAPI). Local servers do not need one.
- With another provider the CLI runs with its own config folder (`%LOCALAPPDATA%\ClaudeCodeVS\provider-config`) that never contains your Claude login, so the Claude session is not sent to other servers. Your `settings.json`, `CLAUDE.md`, skills, agents, commands and rules are copied there; conversations are kept separately per provider.
- The bridge listens only on 127.0.0.1 and requires a random token, so other programs cannot use your key through it.
- Local models need a large context: load them with at least 64k tokens (in LM Studio: `lms load <model> -c 65536`). Claude Code's instructions and tools alone take many thousands of tokens.
- Plan usage, Remote Control and Claude in Chrome only work with Claude. Paid APIs (OpenAI…) bill your key.

### Without internet or GitHub

With a local model (LM Studio, Ollama or another server on your network) everything works offline and without a GitHub or Claude account: the CLI runs with telemetry, error reports, updates and other external checks turned off, and only talks to your server. An automated test runs a turn with tools through a proxy that refuses every outbound connection and checks that the CLI attempted none (a control test confirms the proxy does see the traffic of the Claude provider).

Things that use the network only when you click them: the installation guide link, pull requests and GitHub issues (`gh`), updating the CLI, downloading a voice model and `git pull` before the first message (off by default). Needed once, while online: the extension (a local `.vsix`) and the Claude Code CLI; neither needs GitHub. User-level MCP servers (in `~/.claude.json`) are not used with other providers; project `.mcp.json` servers are.

Verified: Claude Code reading a file with a tool and answering, with Gemma 4 12B in LM Studio both directly and through the OpenAI bridge; and that another provider receives its own key and not the Claude session (automated tests).

## Company model server, no internet

For a setup where Visual Studio and the model server are in the company network and neither has internet access.

**On a computer with internet (once)**

1. Get `ClaudeCodeVS.vsix` (build it with `build.ps1`; the build needs NuGet).
2. Get the Claude Code CLI binary (`claude.exe`, a single file), following Anthropic's terms and your company's policy.
3. Optional, for voice: download the model file from the voice settings and copy it from `%LOCALAPPDATA%\ClaudeCodeVS\models`.

**On each developer computer**

1. Copy `claude.exe` to `%USERPROFILE%\.local\bin\` (or anywhere, and set Tools > Options > Claude Code > claude.exe path).
2. Close Visual Studio and install the extension:
   ```powershell
   & "C:\Program Files\Microsoft Visual Studio\18\Professional\Common7\IDE\VSIXInstaller.exe" /quiet ClaudeCodeVS.vsix
   ```
   The WebView2 runtime is part of Windows 11; on Windows 10 use Microsoft's offline WebView2 installer.
3. In the panel, `⋯` > Model provider:
   - **Other server with the OpenAI API** for vLLM, TGI, LiteLLM, llama.cpp, or **Other server with the Anthropic API** if the server offers `/v1/messages` (recent vLLM, LM Studio, Ollama, LiteLLM).
   - Server: `http://llm-server:8000/v1` (your address). API key if the server needs one.
   - **List models**, choose one, **Save**.
   - **Company network** (in the same card): the internal CA certificate (`.pem`) if the server uses HTTPS with a company certificate; **Max output tokens** (for example 8192) if the server has a small context; the server is reached directly, without the system proxy, unless you tick it.

No GitHub, Claude account or sign-in is needed. Nothing is downloaded at startup.

**The model server**

- Tool calling must be on. vLLM: `--enable-auto-tool-choice --tool-call-parser <parser for your model>`. LM Studio: a model with tool support. Ollama: a model with tools.
- Context of 64k tokens or more (vLLM `--max-model-len`, LM Studio context length, Ollama `num_ctx`): Claude Code's instructions and tools take many thousands of tokens.
- Reachable from the developer computers: LM Studio "Serve on Local Network"; Ollama `OLLAMA_HOST=0.0.0.0`.
- Bigger models follow the agent instructions better. In our tests Gemma 4 12B sometimes answered without using the tool it was asked to use; prefer the largest model the server can run.

**Not available without internet**: Claude-only features (plan usage, Remote Control, Claude in Chrome), downloading voice models (copy them instead), Windows dictation (it is an online service), GitHub pull requests and issues. Client certificates (mutual TLS) are not supported.

Verified with automated tests: a turn with tools against a local model while a proxy refuses every outbound connection (no connection attempted); a company proxy in `HTTPS_PROXY` that does not exclude the model server is bypassed, directly and through the OpenAI bridge; only chains ending in the configured CA are trusted.

## Voice

Speech is transcribed on your computer with Whisper; audio is not sent anywhere and the temporary file is deleted after each phrase. Nothing extra ships in the VSIX: the first time, choose a model in the voice settings and download it (from huggingface.co, checked by SHA-256, stored in `%LOCALAPPDATA%\ClaudeCodeVS\models`).

| Model | Download |
|---|---|
| Tiny | 32 MB |
| Base | 60 MB |
| Small (default) | 190 MB |
| Small full | 488 MB |

Interaction, model, language and microphone can be changed at any time (voice settings or Tools > Options):

- **Shortcut, spoken reply** (default): press, talk while you stay in the editor; it is sent when you pause. The start of the reply is read aloud.
- **Shortcut, written reply**: the same without reading aloud.
- **Always listening**: the microphone stays on until you press again; only phrases starting with "Claude" are sent. "Claude, stop" interrupts.
- **Windows dictation**: Win+H in the input box, no download.

Reading aloud uses the Windows voices; to hear Spanish, install a Spanish voice (Windows Settings > Time & language > Speech). Choosing a language instead of Auto makes transcription about twice as fast (about 3 s per phrase with Small on a 12-thread CPU; Auto about 6 s). Permissions are never approved by voice. Each spoken request uses quota like a typed one.

## Reviewing changes in the editor

Anything Claude changes (chat, light bulb, inline chat, next edit) is marked: new lines in green, removed lines in red, with **✓ Keep** and **✗ Undo** on each block. The panel lists the pending files with "Keep all" and "Undo all". The change is already in the file; keeping only removes the mark. Changes made by shell commands are not marked, and the list is cleared when you switch solutions or close Visual Studio.

## Panel

- Several conversations in tabs (double-click to rename), restored when the solution is reopened.
- History with search, rename and archive.
- Messages sent while Claude works are queued; "Send now" steers the current turn.
- `@` files, `#` context (`#errors`, `#solution`, `#tests`, `#output`, `#changes`, C#/VB symbols), `/` commands, ↑↓ earlier messages, paste or drag files and images, dictation.
- Permission mode, model and effort per tab. `Shift+Tab` cycles the mode, `Esc` stops.
- Permission cards with a risk level; multi-block edits can be accepted block by block.
- Per-turn change summary, context usage, plan limit warnings, subagent activity, ↶ to rewind.
- Code blocks: insert in the editor, ask to apply, copy. Copy a whole answer.
- `/btw question` asks on the side without interrupting. Suggested next request (`Tab`), off by default.
- The current request stays pinned while scrolling; token estimate for long messages.
- `⋯` > Usage and limits, Agents and background tasks (with Stop), My prompts, Claude Code settings (output style, permission rules, hooks, memory), Panel preferences (send key, thinking, text size), Remote Control, pull requests on GitHub or Azure DevOps, update and diagnose the CLI.
- Skills, agents, commands and rules: install from a folder or `.zip`, disable, remove (moved to a backup).
- Group conversations and auto-archive old ones.
- `⋯` menu: duplicate, own git worktree, focus view, bookmarks, export, PR description, conflicts, GitHub issues, MCP servers, plugins, skills and agents, account, settings and `CLAUDE.md`.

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

Read-only tools do not ask. The first time Claude runs in a folder you are asked to confirm that you trust it.

## Options (Tools > Options > Claude Code)

Suggest the next request, sound, shell commands in the Output window, run tests or a command after a turn, archive after days, another account folder (`CLAUDE_CONFIG_DIR`), Claude in Chrome, external terminal, protect secrets (on), restore tabs, taskbar notifications, build after a turn with changes, `git pull` before the first message, offer help on exceptions, automatic suggestions, bypass permissions and API key (off).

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
dotnet test tests\ClaudeCodeVS.Tests
```

`CLAUDE_VS_LIVE=1` adds tests against the real CLI (no cost); `CLAUDE_VS_LIVE_MODEL=1` adds turns that use quota.

## Layout

- `src/ClaudeCodeVS.Core`: IDE protocol (MCP over WebSocket), stream-json session, pseudo console and logic independent of Visual Studio.
- `src/ClaudeCodeVS.Voice`: separate transcription process, so its native libraries and dependencies stay out of Visual Studio.
- `src/ClaudeCodeVS`: VSIX package, editor integration and panel (`Web/`).

Code comments are in Spanish. The CLI protocols have no official specification; a CLI update could break them.
