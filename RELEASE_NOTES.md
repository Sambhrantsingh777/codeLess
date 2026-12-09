# codeLess v3.5.3

## Faster autocomplete (Rymiq AI)

- **Suggestions come sooner**: instead of always waiting 120 ms after each keystroke, codeLess asks at once at natural pauses (a new line, after `{ ( [ :` or `= `, right after you accept a suggestion, or when you press ⌥\ / Alt+\), and otherwise waits only slightly longer than your own typing rhythm (50-150 ms).
- **No connection wait on the first suggestion**: the realtime connection to Rymiq AI opens while you type, so the first suggestion no longer waits for connect and sign-in.
- **Ready for the faster Rymiq AI service**: codeLess now lets the service size each answer (short for a single line, longer when you press ⌥\ / Alt+\) and shows the first line of a multi-line suggestion as soon as it arrives; keep typing it and the rest still follows. These take effect as the service update rolls out, with no further app update needed.

## Fixed

- **macOS, several windows**: switching between codeLess windows could leave one window stuck in front of the other, and clicking the window behind did not bring it forward (most often after opening a folder with `codeless <folder>` from a terminal). The focused window is now always the front one.
- **Terminal overwriting typed text**: programs that type into the middle of a line with insert mode on overwrote the rest of the line, and enlarging the terminal could move the cursor onto the previous line so the next output overwrote it. Both are fixed (macOS, Linux and Windows); line editing is now checked against real zsh and bash sessions.

# codeLess v3.5.2

## Rymiq AI

- **One-click sign-in**: when you sign in to Rymiq AI from codeLess, the browser now shows an **Authorize** button; there is no code to type on the computer that started the sign-in. The code shown in codeLess (now with a **Copy code** button) is only asked for when the link is opened somewhere else, so a sign-in link someone sends you still can't be approved with a click.
- **Account panel**: Balanced and High Thinking show how many requests used your credits ("40 requests · uses credits") instead of "unlimited"; a tier your plan doesn't include is no longer listed under usage; amounts under a cent read "<$0.01".

## Faster

- **Find in Files is ~2.7× faster** (3.4 s → 1.3 s on a 38,000-file repository, within ~15% of ripgrep), and the first results appear almost immediately instead of after the whole folder walk. Results and their order are unchanged.
- **Smoother typing and scrolling**: the editor no longer creates dozens of brushes and pens on every repaint (Windows, macOS, Linux), cutting repaint garbage by about 70% and with it garbage-collection pauses. Autocomplete no longer copies 16 KB of context on every keystroke; it does that only once you pause.
- **Faster cold start**: macOS and Linux builds ship precompiled (ReadyToRun) code for codeLess and its UI framework, and every platform warms up the code it needs on spare cores from the second launch on (no admin rights needed).

## Changed

- **Open Folder in the same window starts clean**, like VS Code: all open files close (you are asked about unsaved changes first) and the previous folder's terminals end; a fresh terminal opens in the new folder. Adding a folder to the workspace keeps everything open.
- Performance claims in the README and docs were re-checked by an outside review and trimmed to what holds up; the desktop comparison with VS Code is being re-measured with a stricter method.

## Fixed

- **Autocomplete while signed in to Rymiq AI**: suggestions follow your Rymiq AI sign-in rather than the chat's provider picker, as Copilot does in VS Code. Before, picking a chat provider without a key (for example Anthropic with no key) silently stopped every suggestion. To use your own key for suggestions instead, set Settings → AI → **Autocomplete model**.
- **Detached HEAD in the status bar** always shows the same 8-character hash; it no longer switches between 7 and 8 characters.

---

# codeLess v3.5.1

> v3.5.0 was tagged but never published; this is the first 3.5 release.

AI built in: ghost-text autocomplete for every provider, live-streaming chat on macOS and Linux, and optional signed-in Rymiq AI models. Bring-your-own-key and local models stay free, unlimited and account-free.

## New

- **Ghost-text autocomplete** (Windows, macOS, Linux): inline suggestions as you type, from any provider: your own API key, local Ollama / LM Studio, or Rymiq AI. Multi-line suggestions, `Tab` to accept (`Ctrl/Cmd+Right` for the next word on Windows), `Esc` to dismiss, and typing through a suggestion keeps the rest. `Alt+\` / `⌥\` asks for a suggestion immediately; *Toggle Inline Suggestions* turns them off. Results are cached, cancelled when you move on, and skipped where they would not help. Settings → AI → **Autocomplete** sets the model, delay and excluded files; secrets (`.env`, keys and certificates, SSH keys, credential files, codeLess's own settings) are never sent for suggestions.
- **Rymiq AI** (optional): sign in through your browser (*Rymiq AI: Sign In*, or the account icon in the activity bar) and enter the code shown in codeLess. Then pick **Economy**, **Balanced** or **High Thinking** in the chat composer; the service chooses the model per request. The account panel shows your plan, credits and usage; the status bar shows `Rymiq · <plan>`. Your session is stored in the macOS Keychain, Windows (encrypted with DPAPI for your user account) or Linux Secret Service and renews itself. Errors explain themselves and offer **Upgrade** or **Switch to Economy**.
- **Live chat streaming on macOS and Linux**: replies appear as they are written, as on Windows.
- **Settings**: the Rymiq AI provider shows a sign-in row and tier picker instead of key fields.
- New commands: *Rymiq AI: Sign In / Sign Out / Show Account*, *Trigger / Hide / Toggle Inline Suggestion(s)*.

## Fixed

- **False syntax and bracket errors**: valid ES modules, top-level `await` and React/JSX `.js` files are no longer reported as JavaScript syntax errors (which could block an agent's edits); Ruby (`%w()`, `%r{}`, `#{}` interpolation, heredocs, `=begin/=end`), PHP heredocs, Rust raw and multi-line strings, Java/Kotlin/Scala/Dart text blocks and TOML multi-line strings no longer produce bogus unmatched-bracket marks.
- Notifications on Windows no longer stack up click handlers from earlier notifications.
- **Auto Save (macOS / Linux)**: changing `files.autoSave` from the UI or Command Palette takes effect immediately (it could keep the previous mode until settings were reloaded), and a workspace that sets `"files.autoSave": "off"` is respected.
- **Language server detection**: a server whose version check printed a lot to stderr on a slow machine could be reported as missing; the check now waits for its full output.

# codeLess v3.4.2

A reliability release: dropped keystrokes on macOS, memory growth in long sessions, the automatic update check, and readability of accent colours.

> **macOS and Linux users on 3.4.0 / 3.4.1:** the automatic update check did not run in those versions (see below), so install 3.4.2 manually once (codeLess → Check for Updates… on macOS, Help → Check for Updates… on Linux, or download it); later updates are found automatically again.

## Fixed

- **Letters not typed on macOS**: with an input method attached (editor, terminal), macOS delivers plain letters as text without a key-down event, so the flag that swallows the Option symbol after a handled shortcut (`⌥Z` → `Ω`) was never cleared when a shortcut produced no symbol, and it ate the next letter typed: after `⌥Z` / find toggles in the editor, and after `Ctrl+C`, `Ctrl+L`, `Ctrl+D`… in the terminal. The suppression is now scoped to the keystroke that armed it (`TextInputSuppression`). A composition interrupted by a focus change no longer leaves `Enter` / `Backspace` / arrows unresponsive.
- **Automatic update check (macOS / Linux)**: since the multi-window rework the main window was shown before the app subscribed to its `Opened` event, so the startup update check (and its periodic re-check) never ran. Startup hooks now run whether or not the window is already open (`App.WhenOpened`).
- **Memory growth in long sessions**:
  - Language servers started for files outside the workspace folder now stop 60 s after their last file closes (previously they ran until exit, 150–600 MB each).
  - Staged agent turn history is capped at 50 turns and settled change sets at 20 (each turn copied all staged file contents).
  - The Markdown preview reuses decoded images through a bounded cache and decodes wide images at preview size instead of decoding every image again after each edit.
  - The Output panel is capped at 256 KB; the per-file undo budget drops from 160 MB to 64 MB.
- **Accent colour contrast**: primary buttons, badges and Accept actions now meet WCAG AA (4.5:1) in every built-in theme — white text on Sublime Mariana's teal was 2.4:1 and 3.2–4.3:1 on several blue accents. Hand-made accent buttons (Save, OK, Run in Terminal, Download and Install, Generate Diff…) follow the theme instead of fixed colours.
- **Chat composer**: the Build / Plan selector now shows the active mode.
- **Open Editors**: rows have a real close button (on hover and on the active row, a dot for unsaved files) instead of a "✕" glyph that opened the file when clicked.

## Polish

- macOS shortcut symbols (`⇧⌘P`, `⌘K ⌘O`, `⌥Z`) in tooltips, the Welcome page, context menus and Settings, matching the menus.
- Plainer Welcome page and About text; the theme walkthrough shows the real number of built-in themes.

# codeLess v3.4.1

A visual polish, editor selection parity, and cross-platform CI reliability release.

## New

- **Seti file icons everywhere**: Embedded the VS Code Seti UI icon font and mapping (`SetiIconTheme`, `seti.ttf`) and wired file-type icons across the Explorer tree (`AvaloniaExplorerTree`, `CodeLessExplorerTree`), editor tabs, breadcrumbs, Open Editors list, Source Control (SCM) changed files, Problems panel entries, Quick Open / location pickers (`AvaloniaCommandPaletteOverlay`), and AI chat composer context pills.
- **VS Code Dark Modern, Dark+, Light Modern & Light+ themes**: Added VS Code's **Dark Modern** (now the default theme), **Dark+**, **Light Modern**, and **Light+** themes (`VsCodeDefaultThemes`, `StudioTheme`, `TextMateTheme`), along with pixel-rounded glyph draw coordinates (`Math.Round`), `UseLayoutRounding`, and `TextRenderingMode.SubpixelAntialias` on `AvaloniaVirtualEditorCanvas`.

## Fixed

- **Syntax highlighting (C# numeric literals & Python f-strings)**: Truncated capture sub-tokenization line text at the capture end in `TextMateTokenizer.HandleCaptures` so `$`-anchored capture patterns (such as C# and Go numeric literals) match instead of falling through to `invalid.illegal.numeric.cs`; and stripped balanced `(?#...)` Oniguruma comment groups across newlines before `#` line-comment stripping in `OnigurumaTranslator.StripExtended` (`TextMateRegex`) so Python f-string (`f"...{expr}..."`) literal rules compile and highlight properly.
- **Line & word boundary selection parity (`Cmd+Shift+Right/Left`, `Shift+End/Home`)**: `Cmd+Shift+Right/Left` and `Shift+End/Home` (`cursorEndSelect` / `cursorHomeSelect`) now match VS Code's `_moveToLineEnd` and `_moveToLineStart` semantics in both UIs (`AvaloniaVirtualEditorCanvas` and `CodeLessVirtualCanvas`)—stopping at the wrapped visual row boundary first (with row-end caret affinity) before advancing to the model line boundary, toggling between the first non-whitespace column and column `0` (`EditorWrapNavigation.FirstNonWhitespaceColumn`, moving directly to column `0` on all-whitespace lines), preserving forward and backward selection anchors, merging overlapping multi-cursor selections into their union range (`EditorWrapNavigation.NormalizeAndMergeCarets`), and stepping cleanly across UTF-16 surrogate pairs and folded regions. Added `Ctrl+A`/`Ctrl+E` (`cursorLineStart`/`cursorLineEnd` and `cursorLineStartSelect`/`cursorLineEndSelect`) model-line movement on macOS, and registered all `cursor*Select` and word-navigation commands (`cursorHomeSelect`, `cursorEndSelect`, `cursorTopSelect`, `cursorBottomSelect`, `cursorWordLeft`, `cursorWordLeftSelect`, `cursorWordEndRight`, `cursorWordEndRightSelect`) in `DefaultCommands` and `KeybindingManager`.
- **Windows & Linux keymap, file-locking & shell reliability**: Fixed per-platform default keybindings (`KeybindingManager` platform-aware defaults) and duplicate shortcut collisions in `DefaultCommands`; eliminated a 5,000 ms stall on Windows caused by `CrossProcessFile.ReadModifyWrite` attempting to delete `.lock` files before closing the lock `FileStream`; wrote long (`> 8,000` char) Windows PowerShell commands in `LlmAgentEngine.Terminal.cs` to a temporary `codeless-cmd-<guid>.ps1` script executed via `-File`; skipped `WindowsApps` stub shims during language-server binary discovery (`LanguageServerRegistry.FindInDirs`); and fixed `IdeSettingsWatcher` / `FileSystemWatcher` race conditions and `WeakReference` window lifecycle cleanup.
- **Windows `netstandard2.0` build**: Guarded `WindowsIdentity.GetCurrent()` in `ApplicationSession.cs` with `#if !NETSTANDARD2_0` so the `netstandard2.0` target of `codeLess.Core` compiles cleanly in Release solution builds without extra package dependencies.
- **False syntax errors eliminated**: Matched VS Code's live diagnostics model in `LlmHarnessAndAgentEngine.ComputeBufferAstAndDiagnostics` by removing heuristic bracket-imbalance, `TODO`, and `eval`/`exec` squiggles and emitting live non-LSP diagnostics only for JSON / JSONC via an exact recursive-descent validator (`SyntaxVerifier.TryValidateJsonc` / `ValidateJsoncDiagnostics`, supporting `//`, `/* */`, and trailing commas); upgraded `EditorBracketCache` (`BracketLexProfile`) for C# 12 raw/verbatim/interpolated strings with nested quotes, Python 3.12 nested f-string quotes, JS/TS `${...}` templates and `/.../flags` regex literals, JSX text apostrophes and prose parentheses, Go raw backtick strings ending with `\`, Rust lifetimes and `r#"..."#` raw strings, HTML/XML (`MarkupText`), and POSIX shell (`ShellMode`); unified `SyntaxVerifier` onto `VerifyBracketsWithProfile`, lazy-loaded Roslyn (`VerifyCSharpSyntaxWithRoslyn`, `LanguageVersion.Preview` syntax errors only), and Python ≥ 3.12 `py_compile` gating; and added Python 3.12 PEP 695 `[T]` type-parameter support in `python.tmLanguage.json.gz`.

## Trust audit vs VS Code

- **Editor core & multi-cursor (`A`, `A2`)**: Matched VS Code multi-cursor `Alt+Up/Down` (`EditorMultiCaret.MoveLines`), `Shift+Alt+Up/Down` (`EditorMultiCaret.CopyLines`), and `Shift+Alt+A` (`EditorMultiCaret.ToggleBlockComments`) with adjacent-block merging and single-step undo (`EditorUndoReveal.ApplyUndoRedoSelection`); aligned `Cmd/Ctrl+L` (`SelectCurrentLine`), `Shift+Alt+I` (`AddCursorsToLineEnds`), multi-cursor clipboard paste (`EditorMultiCaret.TrySplitPasteForCarets`, `PasteFromClipboard`), auto-closing pair and tab-stop backspace (`EditorAutoClosing.ShouldDeletePair`, `EditorIndentation.BackspaceDeleteCount`), `Enter` between braces (`EditorIndentation.SplitForEnter`), and `Cmd/Ctrl+D` (`AddNextOccurrenceOrSelectWord`).
- **Workbench, files, search, terminal & settings (`B`, `B2`)**: Prevented data loss on read-only/failed saves (`EditorTabBuffer.WriteToDisk`) and external disk conflicts (`AutoSavePolicy.IsEligible`); added Explorer undo (`UndoLastExplorerOperation` for file/folder create, rename, and move with hot-exit backup migration), error-tolerant JSONC settings loading that preserves last known good values on live reload (`JsoncParser.Parse`, `VscodeSettingsManager.ApplySettings`, `MainWindow.ReloadAllVscodeSettingsFromDisk`), batch Replace-in-Files undo across open tabs and closed disk files with post-replace modification guards (`UndoLastWorkspaceReplace`, `WorkspaceSearchEngine.HasFileChangedSinceReplace`), and CJK wide-glyph continuation cell handling in `Vt100TerminalBuffer` (`GetLineText`, `GetVirtualLineText`) and `TaskOutputLineSplitter.FeedBytes`.
- **Language intelligence, folding & formatting (`C`)**: Wired LSP completion `commitCharacters` (`LspCompletionSession.IsCommitCharacter`), atomic cross-file undo/redo for `WorkspaceEdit` rename and code actions (`BufferSnapshot.LinkedUndoRedo` in `LspEditing.ApplyWorkspaceEdit`), `.gitignore`-respecting whole-word `FindAllReferences` fallback when no LSP server is running (`LspEditing.FindWordReferencesFallback`), whitespace-only `SaveActions.FormatBufferFallback` preserving multiline strings and Makefiles, docstring-safe Python indent folding (`EditorFoldingModel.ComputeIndentRanges`), language-aware folding on untitled buffers (`EditorSyntaxSession.EffectiveSyntaxPathFor`), and HTML/C++ fallback coloring (`FallbackTokenizer.TokenizeMarkup`).
- **Navigation, Command Palette & Status Bar (`D`)**: Added fuzzy subsequence + MRU command ranking and live prefix switching (`>` ↔ `` ↔ `@` ↔ `@:` ↔ `#` ↔ `:` ↔ `?`) in `AvaloniaCommandPaletteOverlay`; added live symbol preview on `Up`/`Down` with `Escape` restore and `@:` category grouping; extended `:line[:col]` Go to Line to parse columns and record history; ordered empty-query Quick Open open editors by `EditorMruOrder`; preserved exact `(FilePath, Line, Column)` in `NavigateBack`/`NavigateForward`; added `Go to Last Edit Location` (`NavigateToLastEditLocation`, `workbench.action.navigateToLastEditLocation`, `Cmd/Ctrl+K Cmd/Ctrl+Q`); stopped the editor `Escape` chain after clearing selection without closing the bottom panel; and updated Status Bar `Ln X, Col Y` to show 1-based visual columns (`EditorTextLayout.VisualColumn`) and total multi-cursor selected character counts (`WorkbenchParityHelper.FormatStatusLnCol`).
- **Robustness & stress (`E`)**: Implemented crash-safe atomic saves via sibling `.codeless-tmp-*` files that never truncate existing files on mid-stream failure while preserving symlinks, Unix mode bits, and Windows file attributes/ACLs (`EditorTabBuffer.WriteBytesInPlace`, `ResolveSymlinkTargetPath`, `IsAtomicSaveTempFile`); added thread-safe self-save watcher echo suppression (`IsSelfSaveEcho`, `IsSelfSaveEchoWin`, `openTabsSnapshot`) and coalesced 1,000-file watcher storms (`FlushFsChanges`) that reload clean tabs while never overwriting dirty buffers; bounded per-keystroke work on 200,000-line files (`EditorBracketCache.DeadlineForInteractiveLine`, `WordBasedSuggestions.ScanWordsWindow`, `EditorSyntaxSession.Prepare`, `EditorTabBuffer.PushUndoSnapshot`); eliminated 200-tab open/close memory leaks; rejected corrupt hot-exit backups (`HotExitService.LoadBackups`); and made 50,000-file workspace search and enumeration promptly cancellable (`WorkspaceSearchEngine.EnumerateSearchFiles`, `WorkspaceIgnoreRules.EnumerateFiles`).
- **Zero false-positive syntax sweep (`F`)**: Eliminated false-positive red brackets, `invalid` TextMate scopes, and save-time syntax errors across 22 languages and all repository source files by adding `#if`/`#elif`/`#else`/`#endif` conditional branch stack tracking (`PreprocBranchFrame` in `EditorBracketCache`, preprocessor symbol retry in `SyntaxVerifier.VerifyCSharpSyntaxWithRoslyn`), 4+ quote C# 12 raw string delimiters, multi-line Python 3.12 PEP 701 f-string and backslash-continued string tracking (`HasInterpolatedStringPrefix`), shell/YAML heredocs (`TryParseShellHeredoc`), `case` patterns (`IsShellCasePatternParen`), YAML `''` single-quote escapes, SCSS/LESS `url(https://...)` guards, multi-line JSX list markers (`IsJsxProseParen`), and updated `csharp.tmLanguage.json.gz` and `python.tmLanguage.json.gz`.

### Known gaps

- **Delete-to-trash undo**: `UndoLastExplorerOperation` undoes file/folder creation, rename, and move, while files deleted to the OS Trash / Recycle Bin (`DeletePathToTrashOrRecycleBin`) must be restored from the OS Trash / Recycle Bin.
- **`WorkspaceEdit` resource operations**: Multi-file text edits in `LspEditing.ApplyWorkspaceEdit` undo and redo atomically across open tabs and closed disk files, whereas file create/rename/delete resource operations inside a `WorkspaceEdit` are not undoable via `Cmd/Ctrl+Z`.
- **Peek Definition (`Alt+F12`)**: `editor.action.peekDefinition` navigates to the definition (or opens the location picker when multiple definitions exist) instead of opening an embedded inline peek widget.
- **Fallback tokenizer languages**: 18 languages use bundled TextMate grammars (`.tmLanguage.json.gz`), while C, C++, Java, and HTML use `FallbackTokenizer` unless a VSIX grammar extension is installed.
- **C/C++ `#define` macros hiding brackets**: `EditorBracketCache` tracks `#if`/`#elif`/`#else`/`#endif` conditional branches (`PreprocBranchFrame`), but does not expand C/C++ `#define` macros whose replacement body hides an unmatched `{` or `}`.
- **Hard links (`nlink > 1`) on atomic save**: Atomic save via sibling temp file and rename (`EditorTabBuffer.WriteBytesInPlace`) creates a new inode on POSIX and breaks hard links when `nlink > 1` (symlinks are resolved via `ResolveSymlinkTargetPath` and remain intact).
- **Unix group-writable ownership & Windows `File.Move` fallback ACLs**: On Unix, atomic save of a file owned by another user in a group-writable directory creates the replacement file owned by the current user; on Windows, `EditorTabBuffer.WriteBytesInPlace` uses `File.Replace` to preserve ACLs and creation time, but if `File.Replace` falls back to `File.Move` on a special filesystem or network share, the replacement file inherits the temp file's creation time and ACLs.
- **Empty-window hot-exit bucket**: Hot-exit backups are keyed by `HotExitService.GetWorkspaceBackupDir` (`WorkspaceSessionStore.GetWorkspaceHash`), so unsaved buffers in windows with no workspace folder open share a single empty-workspace backup directory rather than per-window empty buckets.

---

# codeLess v3.4.0

A major feature and performance release bringing full VS Code multi-window/multi-instance parity (`W1`), data-driven keybindings and settings (`W3`), a complete `sst/opencode`-derived autonomous agent harness (`M1–M9d` including local stdio MCP servers, custom Markdown agents/commands, `@file` fuzzy completion, and per-turn `/undo` & `/redo`), 100% audited editor, workbench, cross-cutting QA, and file/hot-exit parity (`W5`, `W6`, `W7`, `W10`), and a 74%–99% reduction in in-process managed memory usage (`W4`, `docs/MEMORY.md`).

## Highlights in v3.4.0

### 1. Multi-Window & Multi-Instance Parity (`W1`)
- **Single-instance IPC forwarding (`ApplicationSession` / `NamedPipeIpcTransport` / `AvaloniaWindowManager`)**: Launching a second `codeLess` process forwards CLI arguments over a per-user named pipe (`NamedPipeIpcTransport`) to the primary instance and exits cleanly; if a folder or file is already open in an existing window, that window is focused instead of duplicating it.
- **VS Code CLI flags (`ApplicationSession.ProcessArgs`)**: Full support for `<folder|file>`, `-n` / `--new-window`, `-r` / `--reuse-window`, `-g` / `--goto <file:line[:col]>`, `-d` / `--diff <left> <right>`, `-a` / `--add <folder>`, `-w` / `--wait` (blocks caller until the target tab or window closes), `--new-instance`, `--user-data-dir <dir>`, and `--workspace <dir>`.
- **Window session restore (`window.restoreWindows` & `WorkspaceSessionStore`)**: Restores open windows, bounds, maximised/fullscreen state, split editors, and tabs on startup (`all`, `one`, or `none`), with cascading placement for new windows and macOS dock stay-alive semantics when the last window closes.
- **Live cross-window settings sync (`IdeSettingsWatcher`)**: Editing settings or themes in one window or on disk propagates live to all open windows without clobbering per-window layout or MRU state.

### 2. VS Code Keybindings & Settings (`W3`)
- **Data-driven `KeybindingManager` & `WhenParser`**: Every shortcut in `DefaultCommands` (`CommandRegistry.AllCommands`) is evaluated through boolean `when`-clauses (`editorTextFocus`, `terminalFocus`, `suggestWidgetVisible`, `inQuickOpen`, `findInputFocussed`, `inDebugMode`, etc.) with multi-chord dispatch (`Cmd/Ctrl+K ...`) and `TerminalCommands.CommandsToSkipShell` pass-through (`DataDrivenRegistryTests.AllRegistryDefaults_AreDispatchable`, `DataDrivenRegistryTests.KeybindingsDocMatchesCode`).
- **Keyboard Shortcuts editor (`Cmd/Ctrl+K Cmd/Ctrl+S`) & `keybindings.json`**: Searchable shortcut table with live conflict detection, key-recording modal, and round-trip persistence to `keybindings.json` (preserving JSONC comments and `-command` unbind entries).
- **Layered `settings.json` (JSONC, `VscodeSettingsManager`)**: Two-way synchronisation between the Settings UI (`Cmd/Ctrl+,`) and `settings.json`, plus workspace overrides in `.vscode/settings.json`.

### 3. `opencode`-Derived Agent Harness (`M1–M9d`)
- **14 built-in agent tools (`LlmHarnessAndAgentEngine.Tools`, guarded by `HarnessDocsAuditM8Tests.HarnessDocToolTableMatchesCode`)**: `read_file` [alias `read`] (0-based `offset` or 1-based `start_line`, default `limit` 2,000 lines, 2,000-char line cap, `BinaryDetector` guard, Levenshtein `MissingFileSuggestions`), `write_file` [alias `write`], `edit_file` [alias `edit`] (9-stage fuzzy `EditReplacers` cascade + `FileTimeTracker` read-before-edit guard), `multiedit` (atomic all-or-nothing batch edits with `FileTimeTracker` read-before-edit guard), `list_dir` [alias `list`], `grep_search` [alias `grep`], `glob`, `run_terminal` [aliases `run_command`, `bash`] (30,000-character head+tail truncation), `get_diagnostics`, `ast_outline`, `todowrite`, `todoread`, `webfetch` (HTML-to-Markdown/text via `LedgerHttp` / `NetworkLedger`), and `task` (depth-1 read-only subagent, `MaxSubagentIterations = 6`, optional `subagent_type`).
- **Plan vs. Build modes & `AgentPermissions`**: Switch between `Build`, `Plan`, and custom primary agents from the chat header or with `Tab` in the chat input (`AgentUiParity.CycleBuildPlanMode`); `Plan` mode denies all file edits (`write_file`, `edit_file`, `multiedit`) and restricts `run_terminal` to read-only inspection commands, with configurable `RequireAgentToolApproval`, `AgentPermissionEdit`, `AgentPermissionWebfetch`, `AgentPermissionBash`, and `AgentPermissionMcp`.
- **Resilience, context & diagnostics (`M4`, `M5`, `M7b`, `M7c`)**: Native OpenAI (`tools` / `tool_calls`) and Anthropic (`tool_use` / `tool_result`) streaming function-calling (`codeless.agent.nativeToolCalling`, `NativeToolCalling`) with automatic text-mode fallback, exponential backoff (`ApiRetryHandler`) honoring `retry-after-ms` / `retry-after`, 3-strike doom-loop detection, automatic context compaction (`/compact`, `AgentContextBuilder.PruneHistory`), hierarchical rules discovery (`AGENTS.md`, `CLAUDE.md`, `.github/copilot-instructions.md`, `.cursorrules`, `.codelessrules`, `.codeless/instructions.md`), and post-edit LSP `<file_diagnostics>` feedback (`LspDiagnosticsProvider`).
- **Local stdio MCP servers (`M9a`, `McpStdioClient`, `McpServerManager`, `McpConfigLoader`)**: Reads `codeless.mcp` server definitions from user `settings.json` and workspace `.vscode/settings.json` (workspace wins); implements newline-delimited JSON-RPC 2.0 over stdio (`initialize`, `notifications/initialized`, `tools/list`, `tools/call`) with request timeouts and stderr capture; exposes tools as `<server>_<tool>` in both native tool calling and text mode with default `"ask"` permission; starts servers lazily on first turn tool request and stops all child processes (`McpServerManager.StopAll`) on workspace change and window close (`McpStdioM9aTests`).
- **Custom Markdown agents & slash commands (`M9b`, `CustomAgentAndCommandRegistry`, `CustomAgentDefinition`, `CustomCommandDefinition`)**: Discovers `.codeless/agent/*.md`, `.opencode/agent/*.md`, and `<settingsDir>/agent/*.md` (and `command/*.md`) with YAML frontmatter (`description`, `model`, `temperature`, `tools`, `permission`, `mode: primary|subagent`) and mtime+size caching (`GetOrParseAgentFile`, `GetOrParseCommandFile`); includes custom primary agents in `Tab` mode cycling, selects custom subagents in `task` via `subagent_type`, and expands `/name args` templates (`$ARGUMENTS`, `$1..$9`, `@file` includes, and `` !`cmd` `` behind `run_terminal` permission; `CustomAgentsCommandsM9bTests`).
- **`@file` fuzzy mentions in chat input (`M9c`, `ChatAtMentionCompleter`)**: Typing `@` in `ChatPromptInput` (`MainWindow.UpdateChatAtMentionPopup` / `AcceptSelectedChatAtMention` and WinForms `CodeLessMainForm`) opens fuzzy file completion reusing `QuickOpenFileIndex` and attaches the selected file's content with `read_file` caps (`2,000` lines, `2,000` chars/line, `50 KB` bytes, and `BinaryDetector.IsBinaryFile` guard; `ChatFileMentionsM9cTests`).
- **Per-turn `/undo` & `/redo` (`M9d`, `StagedTurnHistory`, `StagedTurnSnapshot`, `AgentTurnCheckpointStore`)**: Every agent turn that stages changes records a `StagedTurnSnapshot`; typing `/undo` (or clicking `TurnRevertButton` `"↺ Revert"` on the assistant turn card in `AvaloniaAgentFeedControl`) restores `StagedFileContents` and active `AgentChangeSet` proposals (`MainWindow.HandleSlashUndoAsync`) to the pre-turn state without touching disk, `/redo` (`MainWindow.HandleSlashRedoAsync`) re-applies it, and turns already applied to disk revert/redo via `AgentTurnCheckpointStore` (`UndoAgentTurnAsync` / `RedoAgentTurnAsync`) with confirmation (`PerTurnUndoRedoM9dTests`).

### 4. Editor, Workbench, Cross-Cutting QA & Regression Hunt Parity (`W5`, `W6`, `W7` & `W11`)
- **Editor (`W5`, 58/58 behaviours verified in `docs/EDITOR_PARITY.md`)**: `editor.wordSeparators` word navigation and `camelCase`/`PascalCase`/`snake_case` subword navigation (`EditorWordNavigation`, `Ctrl+Alt+Left/Right` / `Ctrl+Option+Left/Right`), progressive Expand/Shrink Selection with full history stack, drag-and-drop selection move (`Alt`/`Option` to copy), `Sort Lines Ascending/Descending`, `Transpose Letters` (`Ctrl+T`), multi-tabstop snippet navigation (`Tab` / `Shift+Tab` / `Esc`), fuzzy completion highlighting with recency boost, `Fold Level 1..7`, `editor.cursorSurroundingLines`, `editor.useTabStops`, and `editor.emptySelectionClipboard` (`EditorParityW5CoreTests`, `EditorParityW5HeadlessTests`).
- **Workbench & cross-cutting QA (`W6` & `W7`, 49/49 behaviours verified in `docs/WORKBENCH_PARITY.md` and `docs/QA_REPORT.md`)**: Explorer file Copy/Cut/Paste (`Cmd/Ctrl+C/X/V`), drag-and-drop move with open-tab repathing, compact single-child folders (`GetCompactDisplayText`), type-to-filter (`ApplyTypeFilter`), and problem count badges (`ProblemCountByFullPath`); automatic tab parent-folder disambiguation (`ComputeDisambiguatedFolders`) and dirty dot (`●`) to close (`×`) hover swap; Quick Open `?` help prefix, `Cmd/Ctrl+P` & `Tab` cycling (`AvaloniaCommandPaletteOverlay`), `Cmd/Ctrl+Enter` open-to-side, and recently used commands first in `>`; Search single-match replace (`ReplaceSingleSearchMatch` / `ReplaceSingleSearchMatchWin`) and `Delete` to dismiss results/groups (`DismissSearchRow` / `DismissSearchRowWin`); Status Bar `(N selected)` count, Problems text filter (`SetProblemsFilter`), Notification Center with `"Do Not Show Again"` (`ShowWorkbenchNotification` / `ShowWorkbenchNotificationWin`), `Edit → Emoji & Symbols`, `KeybindingManager.Dispatch` `!isTerminalFocus` chord guard (`Cmd/Ctrl+K` in terminal), and strict `Escape` priority cascade (`Suggest -> Find Widget -> Inline AI -> Multi-Cursor -> Selection -> Bottom Panel`; `WorkbenchParityQaW6Tests`, `CrossCuttingQaW7Tests`).
- **15-flow end-to-end regression hunt (`W11`, `docs/REGRESSION_HUNT.md`, `FreshEyesRegressionHuntW11Tests`)**: Verified 15 core hourly VS Code flows (`Flow01_OpenFolder` .. `Flow15_FormatOnSave`) and fixed `HUNT-01`..`HUNT-08`: split-editor auto-close when closing the last tab (`CloseTab`), task problem filtering & column-accurate `F8` jumps (`AppendTaskProblemsForOtherFiles`, `JumpDiagnostic`), whole-word `RenameSymbolFallback` across open buffers with single-step undo, per-window `effectiveWorkspaceSettings` propagation for `.vscode/settings.json` save options without mutating global user settings, Zen Mode pre-Zen panel restoration and double-`Escape` exit (`ToggleZenMode`), `CloseTab`/`ReopenClosedTab` cursor/scroll restoration (`closedTabStates`) and `CloseAllTabs` history recording, `SaveActions.FormatBufferFallback` + `SaveAllTabs` format-on-save (`editor.formatOnSave`), and empty-window disposal verification (`TestCheckDisposed`).

### 5. Hot Exit, External File Changes, Encodings & Large/Binary File Robustness (`W10`)
- **Hot exit (`HotExitService`, `files.hotExit`: `off` | `onExit` | `onExitAndWindowClose`)**: Atomically backs up dirty file and untitled buffers under `<settingsDir>/Backups/<workspace-hash>/` using a single shared 1 s debounced timer (`ScheduleHotExitBackup` / `FlushPendingHotExitBackups`) that stops when idle, restores dirty tabs with content, cursor, selection, and scroll (`RestoreHotExitBackups`), deletes backups on Save/Revert/Don't Save, and flags `HasExternalDiskConflict` if the file was modified on disk while closed (`FilesHotExitParityW10Tests`, `docs/FILES_PARITY.md`).
- **External file changes & conflict resolution**: Clean buffers silently reload on external disk changes while preserving cursor and scroll (`ReloadOpenTabIfChangedOnDisk` / `HandleExternalFileChanged`); dirty buffers surface `Compare`, `Overwrite`, and `Revert` actions (and `Save As`, `Overwrite`, `Compare` on save conflicts via `OpenDiskConflictDiff`); files deleted on disk mark the tab header `(deleted)` with strikethrough (`HandleExternalFileDeleted`).
- **Encodings, EOL & save participants**: Detects and losslessly round-trips `UTF-8`, `UTF-8 BOM`, `UTF-16 LE`, `UTF-16 BE`, and `ISO-8859-1` (`Latin-1`) with `files.autoGuessEncoding` (`ReadFilePreservingMetadata` / `WriteFilePreservingMetadataLossless`), preserves `CRLF`/`LF` with status bar EOL toggling and `files.eol` for new files (`ToggleActiveTabEol`), and applies `files.insertFinalNewline` and `files.trimTrailingWhitespace` via `SaveActions.ApplyToBuffer`.
- **Large & binary file safety**: Opens files >= `files.maxMemoryForLargeFilesMB` (default 50 MB, `LargeFilePolicy`) in the paged read-only viewer (`AvaloniaLargeFileViewer` / `WinFormsLargeFileViewer`), disables expensive TextMate regex tokenization and bracket scans on lines `> 20,000` characters (`EditorSyntaxSession.IsTooLongForTextMate`), and displays a binary warning placeholder with `"Open Anyway"` (`ShowBinaryPlaceholder` / `OpenBinaryFileAnyway`).

### 6. Memory Profiling, Lazy Subsystems & Leak Fixes (`W4` & `W12`, `docs/MEMORY.md`)
- **Lazy subsystems & workspace indexing (`MemoryProfileAndLeakTests.MemoryProfile_EndToEnd_StepsAndRetainers`, `MemoryProfileAndLeakTests.Subsystems_AreLazyAtStartup_AndConstructedOnFirstUse`)**: Deferred BM25/symbol indexing, AI harness, debugger, git blame, LSP manager, and network ledger until first use, cutting `LoadWorkspace` in-process managed heap growth from `+77.24 MB` (`95.35 MB` live) to **`+0.46 MB` (`18.07 MB` live, `-99.4%`)** and 10-file open live managed heap from `109.71 MB` to **`28.20 MB` (`-74.3%`)** (`29.24 MB` live with Search, SCM, Terminal, and AI Chat panels open).
- **Deterministic window, tab & panel collection (`CloseTab_CollectsEditorTabBuffer_WeakReference`, `ClosePanel_CollectsAuxPaneDocumentAndTerminal_WeakReference`, `CloseWindow_CollectsMainWindow_WeakReference`)**: Stopped all background timers (`devToolsPoll`, debounce timers, caret/scroll timers) and cleared MRU/editor/LSP retainers on close, reducing post-close live managed heap from `126.43 MB` to **`6.70 MB` (`-94.7%`)**, guarded by `WeakReference` regression tests.
- **Shared immutable themes & bitmaps (`SharedImmutableThemesAndIcons_ZeroDuplicateAllocations`)**: Cached built-in `StudioTheme` instances (`0 B` allocated across 50 `StudioTheme.GetById` lookups vs. `1,994,000 B` before) and shared window icons/welcome bitmaps across windows.
- **Post-`W4` feature memory guard (`W12`, `docs/MEMORY.md` §6, `NewFeatures_IdleTimersStopped_AndPostCloseHeapWithinW4Budget`, `OpenAndCloseFiveWindows_LeaksNothing_WeakReferences`)**: Verifies that with `files.hotExit`, `codeless.mcp`, `.codeless/{agent,command}` mtime cache, `@file` completer, and `W7`/`W10` features enabled, `IsHotExitTimerRunning` and all background timers stop when idle, zero MCP processes spawn before first use, single-window post-close delta stays at **`+3.95 MB`** (`< 8.0 MB` budget), and opening/closing 5 workspace windows collects `5/5` `MainWindow`s and `5/5` `EditorTabBuffer`s.

---

# codeLess v3.3.5

A focused update for the terminal, and the first version you can install from inside codeLess
(**Help → Check for Updates…**, or the codeLess menu on macOS).

## Fixed

- **Pasting into full-screen terminal apps** (e.g. the Antigravity CLI `agy`, other Bubble Tea / Ink apps): codeLess now
  answers the terminal capability questions these apps ask at startup (device attributes, terminal version, foreground /
  background colour), exactly like VS Code's terminal. Without the answers some apps waited and didn't take input.
- **Edit → Paste / Copy / Select All with the terminal focused** (also ⌘V / ⌘C through the macOS menu) now go straight
  to the focused terminal, including split terminals.

## Trust and verification

Releases include GitHub build-provenance attestations and a Sigstore-signed `SHA256SUMS.txt`; Linux packages are also
OpenPGP-signed (`docs/codeLess-release-signing-key.asc`). See `docs/SIGNING.md`.

## Upgrade notes

- From v3.3.4+: Help → Check for Updates… downloads, verifies and installs this version. From v3.3.3 or older, download
  it once by hand.
- Windows SmartScreen and macOS Gatekeeper may still warn until code-signing certificates are in place.
