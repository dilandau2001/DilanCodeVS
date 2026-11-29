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
