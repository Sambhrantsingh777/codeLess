<div align="center">

<img src="assets/savatarr_bolt.png" width="88" alt="codeLess logo">

# codeLess

**The native, open-source AI code editor. No Electron. No lock-in. No telemetry.**

An autonomous coding agent, ghost-text autocomplete, LSP, a debugger, git and a real terminal, built into a native editor that idles at about a fifth of VS Code's memory. Bring your own API key, run local models, or sign in to Rymiq AI.

[![GitHub stars](https://img.shields.io/github/stars/Sambhrantsingh777/codeLess?style=flat&logo=github&color=f5b301)](https://github.com/Sambhrantsingh777/codeLess/stargazers)
[![Latest release](https://img.shields.io/github/v/release/Sambhrantsingh777/codeLess?color=0ea5e9)](https://github.com/Sambhrantsingh777/codeLess/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Sambhrantsingh777/codeLess/total?color=10b981)](https://github.com/Sambhrantsingh777/codeLess/releases)
[![CI](https://github.com/Sambhrantsingh777/codeLess/actions/workflows/build-and-sign.yml/badge.svg)](https://github.com/Sambhrantsingh777/codeLess/actions/workflows/build-and-sign.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](./LICENSE)
[![Platforms](https://img.shields.io/badge/Windows%20%C2%B7%20macOS%20%C2%B7%20Linux-native-8b5cf6.svg)](#-install)

**[Download](#-install)** · **[Features](#-features)** · **[AI agent](#-an-ai-agent-you-can-trust)** · **[Performance](#-performance-measured-not-marketed)** · **[FAQ](#-faq)** · **[Website](https://savatarr.com/codeless/)**

<img src="docs/images/hero.png" alt="codeLess: the agent proposes an edit and you review it as an inline diff, with Accept / Reject per hunk" width="100%">

<sub>The agent's edit is staged as an inline diff: accept or reject each hunk, or undo the whole turn later. Rendered from the real app.</sub>

</div>

---

## ✨ Why codeLess

- **🪶 Native, not a browser.** No Chromium, no Node.js. Native GDI+ on Windows (a **3 MB portable `.exe`**), .NET 8 + Skia on macOS and Linux. **199 MB idle** across 2 processes vs **1,062 MB** across 10 for VS Code ([measured](./docs/BENCHMARKS.md)).
- **🤖 An agent that shows its work.** Build and Plan modes, 14 tools, MCP servers, custom agents. Every edit is a reviewable diff, every turn can be undone, and it can run your tests before anything touches disk.
- **🔑 Your models, your keys.** Anthropic, OpenAI, Gemini, OpenRouter, DeepSeek, Groq, Mistral, xAI, Ollama, LM Studio or any OpenAI-compatible endpoint. BYOK and local models are **free and unlimited, with no account**. Requests go straight from your machine to the provider.
- **⌨️ Feels like VS Code.** VS Code keybindings, `settings.json`, themes, snippets, multi-cursor, Command Palette, CLI flags, multi-window, and hundreds of audited editor and workbench behaviours.
- **🧰 Batteries included.** LSP code intelligence, a DAP debugger, git with blame and history, a truecolor terminal, a `.http` client, Markdown preview and Emmet, with **no extensions to hunt for**.
- **🔒 Private by design.** Zero telemetry, a live log of every network request, Offline Mode and Workspace Trust. MIT licensed and fully open source.

<table>
  <tr>
    <td width="50%"><img src="docs/images/search.png" alt="Find in Files across the workspace"><br><sub><b>Find in Files</b>: <code>.gitignore</code>-aware, first results in milliseconds, 38k-file repos in ~1.3 s.</sub></td>
    <td width="50%"><img src="docs/images/light.png" alt="Light Modern theme with the Command Palette"><br><sub><b>Command Palette</b> with 170+ commands, VS Code's Dark/Light Modern themes and more.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/images/git.png" alt="Source Control view with change markers in the gutter"><br><sub><b>Source Control</b>: stage, commit, amend, blame, history, hunks from the gutter.</sub></td>
    <td width="50%">

**Try it in 30 seconds**

1. [Download](#-install) for your OS and open a folder.
2. Add an API key in Settings (`Cmd/Ctrl+,`) **or** start [Ollama](https://ollama.com) locally **or** sign in to Rymiq AI.
3. Open the agent panel, pick **Build** or **Plan**, and ask for a change.

If codeLess is useful to you, **[⭐ star the repo](https://github.com/Sambhrantsingh777/codeLess/stargazers)**. It really helps the project.

</td>
  </tr>
</table>

---

## 📦 Install

| Platform | Download | Size |
| :--- | :--- | :--- |
| **Windows 10 / 11** (x64) | [`codeLess-Setup.msi`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-Setup.msi) (recommended) · [`Setup.exe`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-Setup.exe) · [portable `.exe`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess.exe) | 2–3 MB |
| **macOS** Apple Silicon | [`codeLess-mac-arm64.dmg`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-mac-arm64.dmg) · [`.zip`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-mac-arm64.zip) | 56 MB (includes .NET runtime) |
| **macOS** Intel | [`codeLess-mac-x64.dmg`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-mac-x64.dmg) · [`.zip`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-mac-x64.zip) | 57 MB |
| **Linux** x64 | [`.deb`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-linux-x64.deb) · [`.tar.gz`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-linux-x64.tar.gz) | 41 MB |
| **Linux** ARM64 | [`.deb`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-linux-arm64.deb) · [`.tar.gz`](https://github.com/Sambhrantsingh777/codeLess/releases/latest/download/codeLess-linux-arm64.tar.gz) | 38 MB |

codeLess updates itself in place (Help → Check for Updates). Every release ships a Sigstore-signed `SHA256SUMS.txt` and GitHub build-provenance attestations; Linux packages are OpenPGP-signed. Windows code signing by [SignPath Foundation](https://signpath.org/) is in review (until it's approved, Windows binaries are unsigned). The macOS build isn't notarized yet: see [`docs/MAC.md`](./docs/MAC.md) for the first-run Gatekeeper step. Details: [code signing policy](./docs/CODE_SIGNING_POLICY.md).

<details>
<summary><b>Build from source</b></summary>

**Windows** (no SDK needed: Windows ships the .NET Framework 4.8 compiler)
```powershell
git clone https://github.com/Sambhrantsingh777/codeLess.git
cd codeLess
.\Compile.ps1          # add -Install (with Inno Setup 6) to build and install the setup package
.\codeLess.exe
```

**macOS**
```bash
git clone https://github.com/Sambhrantsingh777/codeLess.git && cd codeLess
./build-mac.sh         # codeLess.app, .zip and .dmg in dist/
```

**Linux**
```bash
git clone https://github.com/Sambhrantsingh777/codeLess.git && cd codeLess
./cross-platform/build-linux.sh
```

**Any OS with the .NET 8 SDK**: build and run the 1,200+ tests
```bash
dotnet build codeLess.sln -c Release
dotnet test codeLess.sln -c Release
```
</details>

---

## 🤖 An AI agent you can trust

The agent harness is adapted from [sst/opencode](https://github.com/sst/opencode) (MIT) for a desktop IDE ([architecture](./docs/HARNESS_OPENCODE.md), [70-row spec audit](./docs/HARNESS_SPEC_AUDIT.md)).

- **Build and Plan modes** (`Tab` to switch). Plan is read-only: file edits are denied and the terminal only allows inspection commands such as `ls`, `rg` and `git diff`.
- **Review before anything is written.** Edits are staged as inline diffs with Accept / Reject per hunk, per file or for everything.
- **Undo any turn.** `/undo` and `/redo` restore staged changes; turns already written to disk revert from per-turn checkpoints.
- **Verify and auto-repair.** Optionally run your test or build command on a copy of the workspace before accepting. On failure, the agent gets the diagnostics and output and tries again (up to 5 rounds). See [agent trust](./docs/AGENT_TRUST.md).
- **Best-of-N.** Run one request on several models at once and keep the best result.
- **14 built-in tools**: read, write, edit (a 9-strategy fuzzy matcher with read-before-edit guards), multi-edit (atomic), list, grep, glob, terminal, diagnostics, AST outline, todo list, web fetch, and read-only sub-agents.
- **Extensible.** Local MCP servers (stdio), custom agents and slash commands as Markdown files (`.codeless/agent/*.md`, `.opencode/agent/*.md`), `@file` mentions, and project rules from `AGENTS.md`, `CLAUDE.md`, `.cursorrules` or `.github/copilot-instructions.md`.
- **Robust loop.** Native function calling for OpenAI- and Anthropic-style APIs with automatic text-mode fallback, retries that honour `retry-after`, a doom-loop guard, context compaction, and LSP diagnostics fed back after each edit.
- **Five tuned harness profiles** for Claude, OpenAI, Gemini, DeepSeek R1 and Qwen/Codestral/local models.
- **Inline AI.** `Cmd/Ctrl+I` edits the selection in place as a diff, and the terminal turns a plain-English description into a command.

### Ghost-text autocomplete
Multi-line suggestions as you type, from any provider: your key, local Ollama / LM Studio, or Rymiq AI. `Tab` accepts, `Esc` dismisses, `Alt+\` / `⌥\` asks for one now.

### Bring your own key, or don't
| | **BYOK & local models** | **Rymiq AI** (optional) |
| :--- | :--- | :--- |
| Cost | Free, unlimited | Plans at [rymiqai.savatarr.com](https://rymiqai.savatarr.com/#ide) |
| Account | None | Browser sign-in, one click |
| Providers | Anthropic, OpenAI, Google Gemini, OpenRouter, DeepSeek, Groq, Mistral / Codestral, xAI, Ollama, LM Studio, any OpenAI-compatible `/v1` endpoint | Pick **Economy**, **Balanced** or **High Thinking**; the service chooses the model |
| Traffic | Directly from your machine to the provider | To Rymiq AI ([open protocol](./docs/RYMIQ_AI_PROTOCOL.md)) |

Keys and sessions are stored in the macOS Keychain, Linux Secret Service, or DPAPI-encrypted storage on Windows.

---

## 🧩 Features

Everything below is built in and works on Windows, macOS and Linux.

<details open>
<summary><b>Editor</b></summary>

- Virtualized canvas that stays smooth on 50,000-line files, with minimap, sticky scroll, indent guides, bracket pairs, folding and word wrap
- Multi-cursor (`Alt+Click`, `Cmd/Ctrl+D`, `Cmd/Ctrl+Shift+L`, box selection, cursor undo), column moves and line copy
- Expand / shrink selection, subword navigation, drag-and-drop text, transpose, join, sort and case transforms
- Snippets with tab stops, Emmet, auto-closing pairs, linked HTML/JSX tag editing, `.editorconfig`
- Syntax highlighting from VS Code's TextMate grammars (C#, Python, JS/TS/JSX/TSX, Go, Rust, Ruby, SQL, Shell, YAML, JSON, Markdown, CSS/SCSS, XML, Makefile and more)
- Hot exit (unsaved work survives restarts), lossless encodings (UTF-8/BOM, UTF-16, Latin-1), EOL and final-newline handling, crash-safe atomic saves
- 58 of 58 audited VS Code editing behaviours ([parity matrix](./docs/EDITOR_PARITY.md))
</details>

<details>
<summary><b>Code intelligence (LSP)</b></summary>

- Completion with docs, hover, signature help, go to definition / type definition / implementation, references, rename across files, format, quick fixes, live diagnostics, outline and breadcrumbs
- Auto-detects `pyright`, `typescript-language-server`, `gopls`, `rust-analyzer`, `clangd`, `csharp-ls`, `jdtls` and more, with one-click installs into a private folder (never global)
- Without a server you still get heuristic outlines, word-based suggestions and import-aware `Cmd/Ctrl+Click`
</details>

<details>
<summary><b>Run & debug</b></summary>

- Debug Adapter Protocol: breakpoints with conditions, hit counts and logpoints; variables, watch, call stack and debug console
- `launch.json` with `preLaunchTask`; `debugpy`, `dlv`, `lldb-dap` / `codelldb`, `netcoredbg`
- Zero-setup Python: finds `venv`, `uv`, `poetry`, `pipenv`, `conda` and `pyenv` interpreters and activates them in new terminals
- `tasks.json` tasks with problem matchers
</details>

<details>
<summary><b>Git</b></summary>

- Staged / unstaged / untracked / merge groups, stage or discard per file or per hunk from the gutter
- Commit and amend, branch picker, sync / pull / push / publish, merge-conflict actions
- Inline blame, file history and a commit graph with diffs
</details>

<details>
<summary><b>Terminal</b></summary>

- Native PTY (ConPTY on Windows, `forkpty` on macOS/Linux) with a truecolor VT100 renderer, so TUI apps work properly
- Split panes, named sessions, `Cmd/Ctrl+Click` on URLs and `file:line:col`
- Open Folder starts a fresh terminal in the new folder
</details>

<details>
<summary><b>Search, big repos and huge files</b></summary>

- Find in Files with regex, case and whole-word options, include / exclude globs, replace, and results that stream as they're found
- Quick Open across 50k+ files in ~6 ms per keystroke, `.gitignore`-aware
- Files of 50 MB and larger open instantly in a streaming read-only viewer with search, go to line and `tail -f`; a 1 GB log is readable in 0.3 ms
</details>

<details>
<summary><b>Workbench & VS Code compatibility</b></summary>

- VS Code keybindings (multi-chord, `when` clauses) with a searchable shortcuts editor and conflict detection
- `settings.json` and `keybindings.json` in the usual places, plus `.vscode/settings.json` overrides
- Multi-window and single-instance forwarding, plus the `code`-style CLI: `codeLess <path>`, `-n`, `-r`, `-g file:line`, `-d a b`, `-a`, `-w`
- Session restore, split editors, Zen Mode, Open Editors, Problems, Output, Notifications
- VS Code Dark Modern, Dark+, Light Modern and Light+, plus other built-in themes and Seti file icons
- VSIX themes and snippets from a local file or [OpenVSX](https://open-vsx.org)
- 49 of 49 workbench behaviours and 105 keybindings audited ([workbench](./docs/WORKBENCH_PARITY.md), [keybindings](./docs/KEYBINDING_AUDIT.md))
</details>

<details>
<summary><b>Built-in dev tools</b></summary>

- `.http` / `.rest` request files (REST Client syntax) with a **Send Request** code lens
- Native Markdown preview
- Git blame, graph and file history without extensions
</details>

<details>
<summary><b>Privacy & safety</b></summary>

- **Zero telemetry**
- **View → Network Activity** lists every outbound request codeLess makes
- **Offline Mode** blocks everything except localhost, so local models keep working
- **Workspace Trust** puts unfamiliar folders in Restricted Mode and switches agent permissions to "ask"
- See [`SECURITY.md`](./SECURITY.md)
</details>

---

## ⚡ Performance, measured not marketed

Every number below comes with its method in [`docs/BENCHMARKS.md`](./docs/BENCHMARKS.md), and claims that didn't survive an outside review were removed.

**Desktop, same Apple M3 (8 GB), same workspace, VS Code 1.147 with extensions disabled.** Measured on codeLess 3.3.1 (median of 3); a stricter re-run on 3.5.2 is in progress.

| | codeLess | VS Code |
| :--- | ---: | ---: |
| Idle memory, whole process tree (macOS `phys_footprint`) | **199 MB** | 1,062 MB |
| Processes | **2** | 10 |
| Cold start to first frame | 993 ms | 1,089 ms (within noise) |

**Engine benchmarks, v3.5.2** (headless, reproducible with `bench/run_monorepo_bench.sh`)

| | v3.5.1 | **v3.5.2** | Reference |
| :--- | ---: | ---: | :--- |
| Find in Files, 38,000-file monorepo | 3,420 ms | **1,279 ms**, first result after ~1 ms | ripgrep: 1,100 ms |
| Typing in a 50,000-line file, keystroke to repaint | 5.25 ms p95 | **~4.5 ms p95** (~2.7 ms median) | 120 Hz frame: 8.3 ms |
| Repaint garbage per frame | 232 KB | **66 KB** | fewer GC pauses |

Large files are a different feature, not a like-for-like race: codeLess opens 100 MB in 74 ms in a read-only viewer, while VS Code loads an editable buffer (355 ms). Editing a file that size in codeLess ("Open in Editor", up to 128 MB) is slower.

<details>
<summary>Managed-heap profile and package sizes</summary>

| Lifecycle step (in-process .NET heap, [`docs/MEMORY.md`](./docs/MEMORY.md)) | Live heap |
| :--- | ---: |
| Empty window | 17.6 MB |
| Workspace open | 18.1 MB |
| + 10 source files and all panels | 29.2 MB |
| After closing every window | 6.7 MB (windows and tabs collected) |

| Package | Size |
| :--- | ---: |
| Windows portable `codeLess.exe` | 3.2 MB |
| Windows `.msi` / `Setup.exe` | 2.2 MB / 3.2 MB |
| macOS `.dmg` arm64 / x64 (includes .NET runtime) | 55.6 / 57.4 MB |
| Linux `.deb` x64 / arm64 | 41.1 / 38.5 MB |
</details>

### How it's built

| | Electron IDEs (VS Code, Cursor, Windsurf) | **codeLess** |
| :--- | :--- | :--- |
| UI | Chromium + V8 + Node.js, multi-process | Native Win32 + GDI+ (.NET Framework 4.8, built into Windows) · .NET 8 + Skia via Avalonia on macOS/Linux |
| Terminal | `node-pty` + `xterm.js` | Direct ConPTY / `forkpty` + native VT100 grid |
| Code search for AI | Cloud indexing in several AI forks | Local in-process BM25 + symbol graph; no code uploaded for indexing |
| AI routing | Vendor account or proxy in commercial AI forks | Direct from your machine with BYOK, or optional Rymiq AI |

One shared core library (`codeLess.Core`, targeting `net48` / `netstandard2.0` / `net8.0`) holds the LSP, DAP, git, search, keybinding and agent engines for every platform. See [`CONTRIBUTING.md`](./CONTRIBUTING.md) for the layout.

---

## ❓ FAQ

<details>
<summary><b>Is this a VS Code fork?</b></summary>
No. It's a native editor written from scratch in C#, with no Chromium or Node.js. It adopts VS Code's keybindings, settings files, TextMate grammars, themes, snippets and CLI so you feel at home, and it is audited against VS Code behaviour by behaviour.
</details>

<details>
<summary><b>Does my code go to your servers?</b></summary>
Not with BYOK or local models: requests go straight from your machine to the provider you chose, and codeLess has no telemetry. If you sign in to Rymiq AI, only the requests you send go to Rymiq AI. <b>View → Network Activity</b> shows every request either way.
</details>

<details>
<summary><b>Can I use it fully offline with local models?</b></summary>
Yes. Run Ollama or LM Studio, choose it in Settings, and turn on Offline Mode: everything except localhost is blocked.
</details>

<details>
<summary><b>Do VS Code extensions work?</b></summary>
Color themes, snippets and grammars from VSIX packages work (local file or OpenVSX). Extensions that need VS Code's JavaScript extension host mostly don't, which is why language servers, debugging, git, a REST client and Markdown preview are built in instead.
</details>

<details>
<summary><b>Is it free?</b></summary>
Yes. The editor is MIT licensed, and BYOK and local models are free and unlimited. Rymiq AI is an optional paid service for people who don't want to manage API keys.
</details>

<details>
<summary><b>What's not there yet?</b></summary>
An inline peek-definition widget, undo for files deleted to the Trash, notarized macOS builds, and editing (rather than viewing) files over 128 MB. Release-by-release known gaps are listed in <a href="./RELEASE_NOTES.md">RELEASE_NOTES.md</a>.
</details>

---

## 🤝 Contributing

Bug reports, feature ideas and pull requests are welcome; start with [`CONTRIBUTING.md`](./CONTRIBUTING.md). Every fix ships on both the Windows and the macOS/Linux UI and is covered by the 1,200+ test suite that runs on all three OSes in CI.

**Docs:** [Benchmarks](./docs/BENCHMARKS.md) · [Memory](./docs/MEMORY.md) · [Agent trust](./docs/AGENT_TRUST.md) · [Harness](./docs/HARNESS_OPENCODE.md) · [Keybindings](./docs/KEYBINDINGS.md) · [Editor parity](./docs/EDITOR_PARITY.md) · [Workbench parity](./docs/WORKBENCH_PARITY.md) · [Files parity](./docs/FILES_PARITY.md) · [Regression hunt](./docs/REGRESSION_HUNT.md) · [UI guidelines](./docs/UI_GUIDELINES.md) · [macOS](./docs/MAC.md) · [Signing](./docs/SIGNING.md) · [Rymiq AI protocol](./docs/RYMIQ_AI_PROTOCOL.md) · [Security](./SECURITY.md) · [Release notes](./RELEASE_NOTES.md)

## ⭐ Star history

<a href="https://star-history.com/#Sambhrantsingh777/codeLess&Date">
  <img src="https://api.star-history.com/svg?repos=Sambhrantsingh777/codeLess&type=Date" alt="Star history chart" width="600">
</a>

If codeLess saves you some RAM or a subscription, a ⭐ helps other developers find it.

## License

[MIT](./LICENSE) © 2026 Sambhrant Singh · Agent harness portions derived from [sst/opencode](https://github.com/sst/opencode) (MIT) · Screenshots are rendered from the real app with [`tools/ReadmeScreenshots`](./tools/ReadmeScreenshots).
