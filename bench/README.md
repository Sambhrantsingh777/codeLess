# codeLess benchmarks

Reproducible performance measurements. Results and methodology are summarised in `docs/BENCHMARKS.md`.
Nothing in here is shipped with the app; generated data goes to `/tmp` and `bench/results/` (git-ignored).

| Script | Launches a GUI? | What it measures |
|---|---|---|
| `run_largefile_bench.sh [sizes_mb] [runs]` | no (headless) | Large-file viewer engine: open, first screen, full line index, go to line, streaming search, copy, tail -f / truncation; opening through the headless workbench; the old "load into EditorTabBuffer" path for files <= 300 MB |
| `run_monorepo_bench.sh [files] [node_modules] [runs]` | no (headless) | Big repo: workspace walk (old vs new), Quick Open per-keystroke cost, Find in Files, BM25 candidate indexing, file-watcher burst inside `node_modules` |
| `run_bench.py` | **yes** | Real app: cold start to first rendered frame, idle memory (process-tree phys_footprint), idle CPU / wake-ups, like-for-like open of a 40 MB editable file, open of a 100 MB file and behaviour with a 1 GB file (codeLess read-only viewer vs VS Code editable buffer). codeLess only by default; VS Code only with `--apps codeless,vscode --include-vscode` |

Helpers: `gen_logfile.py` (stream-writes a synthetic service log of N MB, never held in memory), `gen_monorepo.py`
(deterministic synthetic monorepo with `node_modules/`, `dist/`, nested `.gitignore` files, a git history and a
manifest of needle files / deep Quick Open targets), `proc_metrics.py` (process-tree RSS / phys_footprint / CPU via
`proc_pid_rusage`, no sudo), `cdp_client.py` (minimal Chrome DevTools client used to observe VS Code's renderer).

## Headless benchmarks (safe on small machines)

```bash
bench/run_largefile_bench.sh "100 1024" 3   # one file at a time, deleted right after its run
bench/run_monorepo_bench.sh 38000 10000 5    # ~55k files on disk, deleted afterwards
```

Both drive the shared engine through xunit tests that are skipped unless their environment variables are set
(`tests/codeLess.Avalonia.Tests/LargeFileBench.cs`, `MonorepoScaleBench.cs`). Timings are medians of `runs`.
Note: the large-file numbers are with the file in the OS page cache (it was just written); macOS needs `sudo purge`
for a cold cache, which the script does not do.

## GUI benchmark (`run_bench.py`)

Run it on an idle machine with enough free RAM (it launches the app repeatedly; with `--include-vscode` also
VS Code, which is several Electron processes). `python3 bench/run_bench.py -h` lists all options.

```bash
python3 bench/run_bench.py                                          # codeLess only (builds into /tmp/cl-bench-pub), n=7
python3 bench/run_bench.py --apps codeless,vscode --include-vscode  # comparison with VS Code, n=7
python3 bench/run_bench.py -n 2 --skip-huge                         # quick check only: the report flags n < 5
```

### Idle-machine checklist (before publishing numbers)

1. Quit other apps, **including your own VS Code / Cursor / other Electron apps** and any running codeLess. The harness
   uses an isolated profile, but a personal VS Code still competes for CPU, memory and the GPU.
2. No builds or tests running (`dotnet`, `node`, MSBuild / Roslyn build servers). The harness's own build uses
   `--disable-build-servers` so it leaves nothing behind.
3. AC power connected (on battery macOS changes CPU frequency / scheduling).
4. Wait for Spotlight to finish indexing (after a reboot, an OS update or a big checkout: `mds_stores` / `mdworker`
   busy in Activity Monitor) and for Time Machine / iCloud sync to go quiet.
5. Let the machine settle a minute after closing apps so the 1-minute load average drops.

The harness checks this itself before the first launch and records it in the report (see "Environment honesty").

### Method

Per app: fresh profile per launch, same workspace folder and same file open, launches interleaved
(codeLess, VS Code, codeLess, ...), first launch per app discarded as warm-up.

* **codeLess** is published like `build-mac.sh` (self-contained, single file) into `/tmp/cl-bench-pub` unless
  `--codeless-bin` is given. Launched with an isolated `$HOME` and `CODELESS_SETTINGS_DIR`, plus
  `--bench-ready <file>` (written after the window opened and two chained `RequestAnimationFrame` callbacks, i.e. the
  first frame with the workspace and file has been committed; may overshoot by one frame) and
  `--bench-open-file/--bench-open-report` (opens a file through the normal `OpenFileInTab` path and stamps the next
  rendered frame). Hooks: `src/codeLess.Avalonia/MainWindow.BenchHooks.cs`.
* **VS Code** runs with a fresh `--user-data-dir` and `--extensions-dir` under `/tmp`, `--disable-extensions
  --skip-welcome --skip-release-notes --disable-workspace-trust --disable-telemetry --disable-crash-reporter
  --disable-updates --disable-experiments`, and a pre-seeded settings.json (updates, telemetry, experiments, startup
  editor off). Ready = max(first-contentful-paint, `didStartWorkbench`) read from the renderer over the Chrome
  DevTools Protocol (CDP) (a lower bound that favours VS Code). File open = `code -r <file>` into the running
  instance, observed over CDP until the text is painted (or the large-file warning is shown, which is recorded as
  such; by default the harness clicks "Open Anyway" and keeps waiting up to `--open-timeout`).
* **Memory = phys_footprint only.** The headline is the sum of macOS `phys_footprint` (Activity Monitor's "Memory"
  column: dirty + compressed + IOKit/GPU memory, excluding clean shared file-backed pages) over the app's whole
  process tree, sampled after `--settle` (30 s) idle and `--post-open-settle` (10 s) after a file open. RSS is still
  recorded in `results.json` but only shown in a report appendix labelled "not comparable across apps": summing RSS
  over a multi-process tree (Electron's helpers) counts every shared page once per process.
* **Idle CPU / wake-ups** = process-tree CPU time and package-idle + interrupt wake-ups over a `--cpu-window` (30 s)
  idle window, as % of one core.
* **No debugger attached during idle windows.** VS Code's CDP connection is closed as soon as readiness has been
  read, and a guard (`detach_debugger`) runs before the settle period ends: it closes any connection still open and
  checks that DevTools lists the workbench as unattached. Nothing talks to the app over CDP during the idle memory
  sample or the CPU window, and nothing reconnects in an idle session. The same guard runs before the post-open
  memory sample. (The `--remote-debugging-port` listener itself stays open but idle; it is needed for readiness.)
* **Sample sizes.** `-n 7` launches per metric by default, `--huge-iterations 3` for the 1 GB file. Every metric is
  reported as median (min - max, sample stdev, n). The report carries a warning when n < 5 (small `-n`, the 1 GB file,
  or failed runs).

### File-open scenarios: editable vs viewer

codeLess opens files of 50 MB or more (or an estimated 2M+ lines) in a read-only paged viewer
(`src/codeLess.Core/LargeFilePolicy.cs`); VS Code always builds an editable text model. So:

* **Editable, like-for-like** (`--editable-mb`, default 40, below the 50 MB threshold; `--skip-editable` to skip):
  both apps load an editable buffer. Reported: time to content (in-app request -> painted; for VS Code also from the
  `code -r` spawn) and phys_footprint after open. The report shows how many codeLess runs used the viewer (must be 0;
  the harness refuses `--editable-mb` >= 50). Either app may still switch off some features at this size (VS Code's
  `editor.largeFileOptimizations`, codeLess's per-buffer large-file flag, `is_large_file` in `results.json`).
* **Big / huge** (`--big-mb` 100, `--huge-mb` 1024): labelled in the report as "codeLess read-only large-file viewer
  vs VS Code editable buffer - not a like-for-like comparison". They show what a user experiences when opening such a
  file, not the cost of the same work.

All scenarios share one code path: files are generated by `gen_logfile.py` (with a unique marker on the first line
that both apps must paint), opened through the same hooks, with the same `--open-timeout`.

### Environment honesty

Before the first launch the harness records, prints and puts at the top of the report: CPU model and core counts,
total RAM, macOS version/build, power source (first line of `pmset -g batt`), the 1/5/15-minute load average and
all-core CPU usage after a 5 s quiet window (`top -l 2 -s 5`; macOS has no 5 s load average), the top 5 processes by
CPU (`ps -Ao pid,pcpu,rss,comm -r`) and any other heavy processes not launched by the harness (VS Code / Code Helper
/ Electron / Cursor, `dotnet`, `node`, MSBuild / VBCSCompiler, another codeLess). Ancestors of the harness (the
terminal, editor or agent that started it) are listed and flagged, and count too. The report starts with
**MACHINE NOT IDLE** if the 1-minute load average is above 1.5 or any such process is found, and with
**ON BATTERY POWER** when not on AC. It also records the codeLess version (no `--version` flag exists: from the
`.app`'s Info.plist, else `<Version>` in `src/codeLess.Avalonia/codeLess.Avalonia.csproj` plus the git SHA) and the
VS Code version (`CFBundleShortVersionString` of the `.app`, plus commit and Electron version).

Results: `bench/results/<timestamp>/results.{json,md}` (raw per-iteration data, process lists, RSS, versions and
hardware in the JSON).
