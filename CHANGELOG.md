# Changelog

## 1.3.7

- **runTests shows where one failing test went.** When a single test runs and fails, Dilan runs it again alone under Visual Studio's code coverage (Microsoft.CodeCoverage.Console, C++ and .NET, no breakpoints) and adds to the failure the functions and lines of the solution it ran, the lines of those functions it skipped (the branch not taken), and the changed lines it ran (changedAndRan: committed or not yet, the first suspects). Libraries in _deps or third-party folders are left out.
- **No more full rebuilds.** The build prompts said "until it builds cleanly", and models asked for a clean rebuild after every edit; buildSolution now always builds incrementally, as Visual Studio does (a rebuild asked by a model is done as an incremental build, and the answer says so).
- **A crash from mixed debug and release builds is told.** When the debugger stops at an exception and the program has loaded both the debug and the release C++ runtime, debugState says so and names the release DLLs: passing std::string or std::vector between them corrupts memory.
- **The debugger tools no longer run the program's functions.** evaluateExpression refuses an expression that calls a function of the program (a model called a merge and a factory of the code under test from the debugger, which ran them inside the test); accessors and getters (size, c_str, get…, is…, ToString…) still work, and the answer says to read the members or step instead.
- **Values not set yet are explained.** 0xcccc… (and the same fill read as an int, a double or a float), 0xcdcd…, 0xdddd… and 0xfeee… say what they are (a local not assigned yet, memory never set, freed memory) instead of being taken for a pointer; a paused debugger says that the line shown has not run yet and that stepOver runs it.
- **Conversations can be deleted from the history.** Each row has a delete button (click it twice: it asks first); the conversation goes to the Recycle Bin, so one deleted by mistake can be restored. A conversation open in a tab is not deleted.
- **The history no longer squeezes the conversation.** It opens as its own page in place of the conversation, with a title, a search box and a close button (Esc); the buttons of a row show on hover, and the scrollbars are dark.
- **/context shows its answer, and what takes the context.** The answer of a command that does not ask the model (/context, /cost, /mcp...) was not drawn in the panel. /context now also says how much the instructions, the tool definitions (the largest ones), the conversation, the tool results and the IDE state take, and where the context window comes from.

## 1.3.6

- **The context meter measures what the conversation takes with every model.** With a server that speaks the OpenAI API (LM Studio, vLLM, a company server) the meter stayed at 0-2% while the conversation was summarized again and again: the size of each request that the server counts was lost on the way, and only the answers were counted. Now it gets through, and the built-in agent tells the meter what it summarizes by (the larger of what the server counted and an estimate from the text, for servers that count nothing); after a summary the meter shows what is left instead of disappearing.
- **The context window of each model.** A provider has a new setting, Context window: the tokens its model takes (for example 200000). When it is empty, the built-in agent asks the server for its list of models, which costs nothing and sends nothing to the model, and takes the window from it when it says it (LM Studio the context the model was loaded with, vLLM, OpenRouter); otherwise it assumes 128k for a remote server and 64k for a local one.
- **An approved plan stays approved.** After the plan was approved, a conversation started again (after a server error, "continue") went back to plan mode and refused to run tests; the mode the agent is in is now kept.
- **A copy of a source file in the build folder is not taken for the source.** With CMake the solution opens in the build folder; a relative path that also exists there as a file outside the solution now reads, edits and gives to the Visual Studio tools the solution's file, with a note.
- **debugTest says why no breakpoint was hit.** When a test runs to the end under the debugger without stopping and no tracepoint logged anything, it explains that those lines did not run in the test's process (another path, a program the test starts, an old binary) instead of letting the model set the same breakpoints again.
- **readOutput leaves out Test Explorer's warnings.** The stack traces Visual Studio writes in the Tests pane when Dilan asks for the tests no longer hide the output of the tests.
- **The effort selector works with the other providers.** With an OpenAI-compatible provider (LM Studio, vLLM, the company server) it is sent as `reasoning_effort` (Low, Medium, High; Very high and Max are High), which reasoning models such as gpt-oss follow; it changes on the next request without restarting the conversation, and a model that does not know the parameter gets the request again without it.
- **A test broken by a change is fixed in that change.** Run and Fix This Test and the agent's instructions say to correct or undo the part of the change that broke the test, and to leave the code the change did not touch and the test alone unless the change is right and the expectation outdated.
- **Build and Fix does not build again for nothing.** When the last build (yours or Dilan's) failed and no file changed since, buildSolution returns its errors at once; a build you started is waited for instead of failing with "a build is already running".
- **Investigating a failing test looks at your local changes.** runTests, branchChanges and the failure clues now mark which changes are not committed yet (staged, not staged or new files) apart from the commits of the branch, list them first, and show the uncommitted part of a file's diff on its own; the test prompts point at them first.
- **Reviewing the changes includes the staged ones.** Review Changes asked for `git diff`, which leaves out what was already added with `git add`; it now reviews `git diff HEAD` (staged and not staged) and the new files. Write Commit Message describes what will be committed (`git diff --cached`, or everything when nothing is staged), and the agent's instructions say which command gives which changes, also when you ask in your own words.
- **A tool called by its short name runs.** Some models (gpt-oss) called the Visual Studio tools as the instructions name them, `searchCode` instead of `mcp__visualstudio__searchCode`, got "Unknown tool" with the list of every tool, and tried the same again. The built-in agent now runs the tool a name means when it is only one: without the prefix, with another case, or with the prefix some models add (`functions.Read`).
- **A clearer sound when the agent finishes.** The setting Sound when done or asking permission (Settings > Chat panel, off by default) now plays the Windows notification sound, the one of Settings > Sound > Notification, instead of the Asterisk sound, which many sound schemes leave silent.
- **The package to publish carries its version in the name.** The build leaves it in `dist\DilanCodeVS-<version>.vsix`; PUBLISHING.md and `publish.ps1` use that one.

## 1.3.5

- **The editing keys work in the chat box.** Ctrl+A, Home, End, Page Up and Page Down (also with Shift or Ctrl) did nothing in the box where you write: Visual Studio took them for its own commands. They now go to the chat.
- **Many failing tests, one group at a time.** Asked to fix many failing tests (more than three), the agent groups them by likely cause, keeps the groups in a to-do list and gives each group to a subagent that starts with a fresh context, instead of filling one conversation with the output of every test until it stopped. It applies to *Fix Failing Tests*, to *Fix with Dilan* in Test Explorer and to the same request in your own words.
- **Evaluating values while debugging a test, without a question each time.** `evaluateExpression` no longer asks for permission for every value (it reads like the Watch window; assignments, which would change the program, are refused). When an expression is not valid, it says in which frame it looked and which variables are there, instead of leaving the model to guess other names again and again; `frameIndex` evaluates in another frame of the call stack. The value comes with its members expanded as in the Watch window, with the type's visualizer (the elements of a container, the fields of each one, strings as text; `depth` up to 6 levels), so the model can see inside an object without calling its functions: in C++ the debugger does not apply default arguments or implicit conversions (`json.dump()`, `json.at("key")` fail), and when a call fails like that the answer now says to read the members instead of trying again. Removing a breakpoint finds it also when the path is written with `/`.
- **No more turns that just stop.** A turn of Claude Code that ended with an error but no text (the maximum of steps, an error during the turn), a Claude Code process that ended in the middle of a turn, and an unexpected error in the built-in agent now say so in the chat, with the hint to write "continue".
- **A long turn is summarized on the way instead of filling the context.** The built-in agent summarized only the earlier turns, never the one in progress: a long task (fixing a test with the debugger and long files) filled the model's context until the turn failed, and the summary came only after you wrote "continue". Now the oldest steps of the turn are summarized too (with what was tried and what it gave), the latest are kept as they are, and the user's request is written into the summary, so the turn goes on. The tokens counted by the model server are used as well as the estimate, a server that answers that the conversation does not fit gets it summarized and sent again, and one huge tool output keeps its start and end instead of filling the context.
- **It does not give up when it goes round in circles.** When the model repeats the same call, reads again what it already read or reconsiders without acting, the conversation is summarized (listing what failed) and the model is sent another way, up to three times, before the turn stops.
- **It does not stop with the work half done.** When the model ends a turn in which it used tools, one short request checks whether what you asked is done; if it is not (it stopped to summarize what is still to do), it is sent back to work with the next step, up to three times. A question answered without tools is not checked.
- **A tool that fails says how to get the same in another way.** Each Visual Studio tool that fails now answers with another way to get what it gives, even if slower (the tests with `dotnet test` or the test executable, a temporary print instead of the debugger, Grep instead of Roslyn...). `evaluateExpression` does it itself: when the whole expression cannot be evaluated, it returns the longest part that can (`metaData` for `metaData.at("bands").at(0)`), expanded three levels. `debugTest` asks Test Explorer once more when the build was fine but the debugger did not start.
- **Objects without a visualizer can be read in the debugger.** A type whose visualizer does not apply (nlohmann::json 3.11.3 ships one for 3.11.2 only) came back as its raw members, a union of pointers that took minutes to expand and broke on a character like `'\x2'`. `evaluateExpression` now reads members one by one within a time limit, leaves out empty base classes and the plumbing of containers (comparator, allocator), does not count levels with a single member, expands only the member a tagged union's tag names (`m_type: object` → `object`), shortens template type names, and `path` goes down by the member names that came back, also `["bands"]` and `[0]`, which are not expressions.
- **Values of any type in the debugger, also those it shows badly.** Measured on some thirty kinds of values (standard containers, optional, variant, any, smart pointers, linked lists, unions, pimpl, polymorphic objects, character arrays, deep nesting, nlohmann::json), `evaluateExpression` now reads by itself what the debugger alone does not show: the text behind a `char*`/`wchar_t*` (it showed only the first character), the elements of a pointer next to the member that counts them (`data` with `count`), and the real class of an object seen through its base, from its RTTI (`Animal*` that is a `Dog`, with `barks`). Long containers go on with `from` (the next 30); an empty value says it is empty; a `void*` says how to cast it or read its bytes; a pointer to one element says how to see it as an array (`pointer,N`); the table of virtual functions is no longer expanded. `debugTest` also takes the name of the class Google Test generates, as the call stack shows it (`Types_AllKindsOfValues_Test`), and when no test matches the filter it says so instead of ending without stopping.
- **The context meter measures against the model you use.** With the built-in agent the meter divided by Claude's 200k tokens until the first turn ended, so with a local model of 64k it showed about a third of the real use during a long turn, and the summary at 75% came as a surprise. Each answer now brings the model's window, a subagent's tokens no longer move the meter of the conversation, and /context counts the tokens the server reported.
- **Stopping a background command says "killed".** It could say "failed" when the command ended at once on being stopped.
- **Long investigations are no longer cut short.** The built-in agent stopped after twenty reads in a row without an edit, even when every read was new (the next part of a long file, another value in the debugger), and after 100 steps in a turn. Now only reading again what it had already read counts as going round in circles (waiting on the debugger or on a running command does not count), a turn can take 400 steps, and when the model stops with items of its to-do list not done (it summarizes what is still to do), it is sent back to do them (twice at most).

## 1.3.4

- **Running tests in a branch with renamed files no longer fails.** After the tests ran, working out what the branch changed failed with "Illegal characters in path" when the branch renamed a file (git writes it as `old => new`) or had file names with accents (git quotes them), and the whole `runTests` failed, so the agent ran the tests again. Those names are now read correctly, an odd name is skipped instead of stopping the rest, and if the clues about the branch cannot be worked out, `runTests` still returns the results of the tests.

## 1.3.3

- **Test Explorer menu like Copilot's.** Right-clicking tests shows *Explain Failure with Dilan*, *Debug with Dilan*, *Profile with Dilan* and *Fix with Dilan*. They act on the selected tests (a class or project selected counts as its tests); Explain and Fix are enabled when one of them failed, and with nothing selected they take the tests that failed in Test Explorer. Each request names the tests with their last result and duration, and the agent runs only those: it no longer runs the whole suite at the end (a solution can have thousands of tests). `listTests` with `onlyFailed` lists the tests whose last run failed, with the message.
- **Solutions generated in a build folder (CMake, makefiles).** The agent's tools know every file of the solution as Solution Explorer shows it, also when the sources are outside the solution folder (a solution in `buildDebug` whose projects point to `..\src`). `Read`, `LS`, `Glob`, `Grep` and the Visual Studio tools that take a file look a wrong or relative path up by its name; searching without a folder covers the solution's source folders; the solution map lists them; and the Claude Code engine gets them with `--add-dir`. When nothing is found, the tools say where they looked and what to try next.
- **C++ and Google Test.** `searchCode` (Ctrl+T) also finds C/C++ classes, functions, macros and Google Tests (`TEST(Suite, Name)`). `runTests` finds C++ projects by name (before: "Project not found"), runs Google Tests through Test Explorer or, when it cannot, through the test executables with `--gtest_filter`, and reports failures with the file and line. `debugTest` debugs a Google Test with the native debugger. A run in which no test ran says why and lists the most similar tests, instead of an empty result. `failsAt` and `changedInBranch` also work when the solution is generated in a build folder and the sources are elsewhere, and the report names the current branch. `listTests` lists Google Tests (from Test Explorer, or the `TEST(...)` of the source), and `debugTest` no longer needs `projectName`.
- **Fewer wasted calls, no silent endings.** The agent no longer repeats an action (run the tests, a command) that gave the same result twice with no edit in between. When Dilan stops the model (repeating itself, too many reads or steps) the reason is shown in the chat and the model summarizes what it found; a turn that ends without an answer asks the model for one; a tool or server that times out no longer ends the turn in silence as if Stop had been pressed.
- **Answers in your language.** The built-in agent answers in the language of your latest message (a local Gemma answered a question in Spanish in Italian).
- **Shorter debugger results.** The call stack collapses long runs of frames of one file (a test framework, a library) into one line, and each frame keeps its index for `debugState`. The Debug output no longer includes the lines about loaded modules and threads that ended.

## 1.3.2

- **Fix with Dilan on warnings, reliably.** The tooltip now finds the error or warning under the mouse also when it is drawn by Roslyn or an analyzer (view squiggles), and falls back to the compiler and the Error List. "Fix with Dilan" fixes it in the editor (Keep or Undo); "Explain with Dilan" sends the actual message of the warning.
- **Failing tests.** `runTests` says for each failure where it fails in the solution's code (`failsAt`) and whether the current branch changed that code (`changedInBranch`), and accepts several tests separated by `|`. The new `branchChanges` tool shows the branch's commits and changed lines since it left main/master (with uncommitted changes) and the diff of a file. `debugTest` returns the test output and what the tracepoints logged when the test runs to the end.
- Light bulb (Ctrl+.) on a test method or class: **Investigate Why This Test Fails** and **Run and Fix This Test**. Investigating runs the test, looks at what changed in the code it runs or in the test (the branch, then the history of those lines), debugs it with breakpoints or tracepoints when the cause is not clear, and says whether the test or a change in the code is wrong and why, without changing anything.
- **Better clues for a failing assertion.** Changes of spaces or line endings no longer count as changes (a test file saved with other line endings looked as if every line had changed, and the test was blamed). `runTests` also lists in `otherChangesInBranch` the rest of the code the branch changed, where the code under test is when an assertion fails, and `runTests` and `branchChanges` show the commits that changed each file with their messages, so the agent can compare what a commit intended with what it does.
- The IDE state says when the program being debugged is a unit test, and shows the last test run of the agent with its failures.
- **Why each change.** Next to Keep and Undo, each change of the agent says why it was made (💡, the whole explanation on hover): the agent explains each fix before making it (the built-in agent can also give it in the `reason` of Edit and Write, saying whether the code or the test was wrong), and "Fix with Dilan" says what causes the problem and why its change fixes it.
- **Tests run in Test Explorer.** `runTests` and `debugTest` run the tests through Visual Studio's Test Explorer, so you see them running and their results there (with `dotnet test` as fallback).
- **No more loops with small models.** `runTests` and `debugTest` are always offered to the built-in agent (before, they had to be loaded with LoadTools and small models never did); a tool named in the request loads its group; `debugTest` loads the debugger tools. The built-in agent nudges and then stops a model that repeats the same read, or that reads 20 times in a row without changing anything. With the Claude Code CLI engine and other providers, MCP tools are no longer hidden behind ToolSearch. An answer that goes round in circles ("Wait… But wait… Hmm…", or the same paragraph again and again) is cut while it streams and the model must then act with a tool; if it happens again, the turn stops. `Edit` works on text the model saw in a test failure or a diff without reading the whole file first (it still fails if the text is not in the file).
- **Build and fix with small models.** When the agent builds a single project, the result says which projects were not built, so it builds the whole solution before saying it is done. `Edit` accepts the old text copied from `Read` with its line numbers or with another indentation, when it matches only one place. A model that writes its fix as a diff in the answer (`<<<< … ==== … >>>>`) instead of calling `Edit`, and goes round in circles, gets that edit made (with permission and Keep or Undo as usual). Reads that are not run because they repeat also count towards stopping a model that only reads.
- **OpenRouter: "Get models from the server" lists every model with its real id.** Before, it got only 20, named like `anthropic/qwen/qwen4-35b-a3b[1m]`, and the server rejected them as wrong model names. Getting the models again replaces the wrong ids.
- **Only free models unless you turn on paid ones.** Paid models are off by default. Until you turn on *Allow paid models* (Providers and models, on a paid provider), the chat only offers and uses what costs nothing: your Claude account, models on this computer, your company server, `:free` models of OpenRouter and Gemma in the Gemini API. No request is sent to a paid model; the chat says why and how to turn them on. If you were already using a paid model, it stays on.
- **The same action has the same name everywhere.** The editor context menu, the light bulb, Solution Explorer, Test Explorer and Git Changes now share one list of actions with the same names and the same requests: Explain, Find Bugs, Find and Fix Bugs (before "Fix", which was easy to confuse with *Fix with Dilan*), Write Unit Tests (run in Test Explorer), Add Documentation, Simplify, Suggest Better Names, Review Changes, Write Commit Message. *Write Commit Message* shows the message and copies it; *Review Changes* puts the problems in the Error List: the separate "Commit Message to Clipboard" and "Review Changes into Error List" are gone. *Explain with Dilan* on an error asks the same in the light bulb and in the tooltip, with the message of the error. *Suggest Code Here* (Ctrl+Alt+Space) and *Suggest Next Edit* (Ctrl+Shift+Alt+N) left the context menu and stay on their keys.
- **One Dilan entry in the editor context menu.** Add to Chat, Explain, Find and Fix Bugs and Write Unit Tests moved from the top of the menu into the *Dilan* submenu, first and separated from the other actions.
- **Suggestions with thinking models.** "Suggest Code Here", inline chat and quick fixes ask a model on this machine not to think first: Gemma 4 took 80 s before a three-line suggestion and the suggestion was dropped without a word; now it answers in about 3 s. When a suggestion takes more than a minute or fails, the status bar says why. Tab accepts the suggestion also in C# files, where another Tab handler took the key first and indented the code instead.
- **Stop works at once with slow servers.** With the built-in agent, Stop used to wait until the model finished its answer (a remote server such as the Gemini API kept writing); now it stops right away.
- **Busy servers.** When the model server answers that it is busy or limits the requests (429, 502, 503, 529: free OpenRouter models, a shared company server), the built-in agent waits and tries again up to four times (5 s, 15 s, 30 s, 60 s, or what the server asks), and the chat says so. Errors from OpenRouter include what the provider behind it answered, not only "Provider returned error".
- **Local models with less context.** With a model on this machine (LM Studio), the built-in agent reads the context the model was loaded with, at the start of each turn, and summarizes the conversation at 75% of it (before, it always assumed 64k). `/context` shows it.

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
- The `â‹¯` menu of the chat only has conversation actions; configuration is in Settings.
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
