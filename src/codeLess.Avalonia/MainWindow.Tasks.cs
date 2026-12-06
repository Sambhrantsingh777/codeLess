using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Tasks (Run Task..., Run Build Task Ctrl/Cmd+Shift+B, Run Test Task, Terminate Task, Rerun Last Task) running in
    /// named integrated terminals with problem matchers feeding the Problems panel and editor squiggles, plus save
    /// participants (format on save via the language server, trim trailing whitespace, final newlines) and the
    /// files.autoSave modes (afterDelay / onFocusChange / onWindowChange). Shared logic: TaskConfiguration,
    /// ProblemMatcherEngine, TaskExecution, SaveActions (codeLess.Core).
    /// </summary>
    public partial class MainWindow
    {
        private sealed class RunningTask
        {
            public TaskExecution Exec;
            public TerminalSessionEntry Terminal;
            public TaskPipeProcess Pipe;
        }

        private readonly List<RunningTask> runningTasks = new List<RunningTask>();
        private TaskDefinition lastRunTask;
        private DispatcherTimer taskProblemsDebounce;
        private DispatcherTimer autoSaveTimer;
        private readonly HashSet<EditorTabBuffer> pendingAutoSave = new HashSet<EditorTabBuffer>();
        private int autoSaveDepth;
        private readonly List<DiagnosticItem> problemsPanelExtra = new List<DiagnosticItem>();

        public List<PaletteEntryItem> LastTaskPickerEntries { get; private set; } = new List<PaletteEntryItem>();
        public TaskExecution LastTaskExecution { get; private set; }
        public IReadOnlyList<TaskExecution> RunningTaskExecutions => runningTasks.Select(r => r.Exec).ToList();
        public IReadOnlyList<DiagnosticItem> ProblemsPanelTaskItems => problemsPanelExtra;

        private static bool IsWindowsHost => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private void InitializeTasksAndSaveParity()
        {
            taskProblemsDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            taskProblemsDebounce.Tick += (s, e) => { taskProblemsDebounce.Stop(); ApplyTaskProblemsToUi(); };
            autoSaveTimer = new DispatcherTimer();
            autoSaveTimer.Tick += (s, e) => { autoSaveTimer.Stop(); FlushPendingAutoSave(); };
            Opened += (s, e) => TaskProblemStore.Changed += OnTaskProblemsChanged;
            Closed += (s, e) =>
            {
                TaskProblemStore.Changed -= OnTaskProblemsChanged;
                foreach (var rt in runningTasks.ToList()) { try { rt.Exec.Terminate?.Invoke(); } catch { } }
            };
            Deactivated += (s, e) => { if (AutoSavePolicy.SavesOnWindowFocusLoss(settings)) SaveAllDirtyFileBuffers(autoSave: true); };
            // files.autoSave = onFocusChange: focus moving from an editor to any other part of the workbench saves it.
            AddHandler(GotFocusEvent, OnWorkbenchGotFocusForAutoSave, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        }

        // ------------------------------------------------------------------------------------------------
        // Task discovery and pickers
        // ------------------------------------------------------------------------------------------------

        public List<TaskDefinition> LoadWorkspaceTasks()
        {
            if (string.IsNullOrEmpty(workspaceRoot)) return new List<TaskDefinition>();
            var tasks = TaskConfiguration.LoadAll(workspaceRoot, out string err);
            if (err != null) { SetStatusMessage(err); AppendOutputLog("[Tasks] " + err); }
            return tasks.Where(t => !t.Hide).ToList();
        }

        public void OpenRunTaskPicker() => ShowTaskPicker(LoadWorkspaceTasks(), "Select the task to run");

        private void ShowTaskPicker(List<TaskDefinition> tasks, string hint)
        {
            var entries = new List<PaletteEntryItem>();
            foreach (var t in tasks)
            {
                var task = t;
                entries.Add(new PaletteEntryItem
                {
                    Id = "task:" + task.DisplayLabel,
                    Category = task.Source == "Workspace" ? (task.Group == "build" ? "Build" : task.Group == "test" ? "Test" : "Task") : task.Source,
                    Title = task.Label,
                    stringSubtitleOrPath = string.IsNullOrEmpty(task.Detail) ? task.Command : task.Detail,
                    Execute = () => RunTask(task)
                });
            }
            entries.Add(new PaletteEntryItem { Category = "Tasks", Title = File.Exists(TaskConfiguration.TasksJsonPath(workspaceRoot) ?? "") ? "Open tasks.json" : "Configure Tasks (create tasks.json)", Execute = ConfigureTasksJson });
            LastTaskPickerEntries = entries;
            if (tasks.Count == 0) SetStatusMessage("No tasks found. Add .vscode/tasks.json or a package.json / Makefile / project file.");
            else SetStatusMessage(hint);
            CommandPalette.Open(">", entries, currentTheme?.Id);
        }

        /// <summary>Ctrl/Cmd+Shift+B: the default build task, else the build group (picker when several), else all tasks.</summary>
        public void RunBuildTask() => RunGroupTask("build");

        public void RunTestTask() => RunGroupTask("test");

        private void RunGroupTask(string group)
        {
            var tasks = LoadWorkspaceTasks();
            var def = TaskConfiguration.FindDefault(tasks, group);
            if (def != null) { RunTask(def); return; }
            var inGroup = TaskConfiguration.InGroup(tasks, group);
            if (inGroup.Count > 0) { ShowTaskPicker(inGroup, "Select the " + group + " task to run"); return; }
            ShowTaskPicker(tasks, "No " + group + " task found. Select a task to run");
        }

        public void RerunLastTask()
        {
            if (lastRunTask == null) { SetStatusMessage("No task has been run yet."); return; }
            RunTask(lastRunTask);
        }

        public void ConfigureTasksJson()
        {
            string path = TaskConfiguration.TasksJsonPath(workspaceRoot);
            if (path == null) { SetStatusMessage("Open a folder first."); return; }
            if (!File.Exists(path))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path,
                        "{\n  // See https://code.visualstudio.com/docs/editor/tasks for the tasks.json format\n  \"version\": \"2.0.0\",\n  \"tasks\": [\n    {\n      \"label\": \"build\",\n      \"type\": \"shell\",\n      \"command\": \"echo Hello\",\n      \"group\": { \"kind\": \"build\", \"isDefault\": true },\n      \"problemMatcher\": []\n    }\n  ]\n}\n");
                }
                catch (Exception ex) { SetStatusMessage("Could not create tasks.json: " + ex.Message); return; }
            }
            OpenFileInTab(path, preview: false);
        }

        // ------------------------------------------------------------------------------------------------
        // Running
        // ------------------------------------------------------------------------------------------------

        /// <summary>
        /// Runs a task (its dependsOn graph first, via the shared <see cref="TaskChainRunner"/>). Returns the execution of a
        /// task without dependencies (null for chains / composite tasks, which complete asynchronously).
        /// </summary>
        public TaskExecution RunTask(TaskDefinition task) => RunTask(task, null);

        /// <summary>Runs <paramref name="task"/> with its dependencies; <paramref name="completed"/> gets (success, message).</summary>
        public TaskExecution RunTask(TaskDefinition task, Action<bool, string> completed)
        {
            if (task == null) { completed?.Invoke(false, "No task."); return null; }
            if (string.IsNullOrEmpty(workspaceRoot)) { SetStatusMessage("Open a folder to run tasks."); completed?.Invoke(false, "Open a folder to run tasks."); return null; }
            if (WorkspaceTrust.IsRestricted(workspaceRoot))
            {
                // Restricted Mode: tasks run commands chosen by the workspace.
                string msg = WorkspaceTrust.RestrictedMessage("Tasks");
                SetStatusMessage(msg);
                AppendOutputLog("[Tasks] " + msg);
                completed?.Invoke(false, msg);
                return null;
            }
            // task.saveBeforeRun "always" (VS Code default): save modified files first.
            SaveAllDirtyFileBuffers(autoSave: false);
            TaskExecution leafExec = null;
            var runner = new TaskChainRunner
            {
                LoadTasks = LoadWorkspaceTasksIncludingHidden,
                StartLeaf = t => { var ex = StartTask(t); if (ReferenceEquals(t, task)) leafExec = ex; return ex; },
                PostToUi = a => PostUi(a)
            };
            runner.Run(task, (ok, msg) =>
            {
                if (!ok && msg != null)
                {
                    SetStatusMessage("Task '" + task.Label + "': " + msg);
                    AppendOutputLog("[Tasks] " + task.DisplayLabel + ": " + msg);
                }
                completed?.Invoke(ok, msg);
            });
            return task.DependsOn.Count == 0 ? leafExec : null;
        }

        /// <summary>Runs the task with this label (or display label) and its dependencies (preLaunchTask / postDebugTask).</summary>
        public void RunTaskByLabel(string label, Action<bool, string> completed)
        {
            var task = TaskConfiguration.FindByLabel(LoadWorkspaceTasksIncludingHidden(), label);
            if (task == null) { completed?.Invoke(false, "Could not find the task '" + label + "'."); return; }
            RunTask(task, completed);
        }

        private List<TaskDefinition> LoadWorkspaceTasksIncludingHidden()
        {
            if (string.IsNullOrEmpty(workspaceRoot)) return new List<TaskDefinition>();
            return TaskConfiguration.LoadAll(workspaceRoot, out string _);
        }

        private TaskExecution StartTask(TaskDefinition task)
        {
            lastRunTask = task;
            // A second run of the same task restarts it (VS Code offers Terminate/Restart).
            foreach (var running in runningTasks.Where(r => r.Exec.Task.DisplayLabel == task.DisplayLabel).ToList())
                TerminateRunningTask(running);

            var ctx = new DebugVariableContext
            {
                WorkspaceFolder = workspaceRoot,
                File = activeTab?.FilePath,
                LineNumber = activeTab != null ? activeTab.CursorLine + 1 : 0,
                SelectedText = activeTab != null && activeTab.HasSelection() ? activeTab.GetSelectedText() : "",
                PythonInterpreter = PythonInterpreterService.GetSelected(workspaceRoot)?.Path
            };
            var exec = TaskExecution.Prepare(task, ctx, IsWindowsHost);
            LastTaskExecution = exec;
            var rt = new RunningTask { Exec = exec };
            runningTasks.Add(rt);
            exec.MarkStarted();
            exec.Exited += ex => PostUi(() => OnTaskExited(rt));
            SetStatusMessage("Running task '" + task.Label + "'…");
            AppendOutputLog("[Tasks] " + task.DisplayLabel + ": " + exec.CommandLine + "  (cwd " + exec.Cwd + ")");

            SwitchBottomTab("terminal");
            var term = GetTaskTerminal(task, exec.Cwd);
            rt.Terminal = term;
            string header = "\x1b[1m> Executing task: " + exec.CommandLine + " <\x1b[0m\r\n\r\n";
            string termCmd = TaskConfiguration.BuildTerminalCommandLine(exec.CommandLine, exec.Env, IsWindowsHost, IsWindowsHost ? null : ConPtyTerminalSession.GetUserUnixShell());
            bool started = false;
            // The problem matcher, exit handler and header are attached before the process starts: a task that fails
            // immediately used to lose its first output (and errors) before RawOutputTap was set (QA #7).
            var hooks = new PtyStartHooks { RawOutputTap = exec.OnOutputBytes, ProcessExited = code => exec.OnExited(code), InitialText = header };
            try { started = term.Control.StartShell(exec.Cwd, termCmd, hooks); } catch { started = false; }
            var session = term.Control.Session;
            if (started && session != null)
            {
                exec.Terminate = () => { try { term.Control.StopShell(notifyExit: false); } catch { } exec.WasTerminated = true; exec.OnExited(-1); };
                if (!session.IsRunning) exec.OnExited(session.ExitCode);
            }
            else
            {
                // Headless / no PTY: run with pipes and mirror the output into the terminal view.
                term.Control.SeedInitialPrompt(header);
                var pipe = new TaskPipeProcess();
                rt.Pipe = pipe;
                var ctrl = term.Control;
                exec.Terminate = () => { exec.WasTerminated = true; pipe.Terminate(); };
                pipe.Start(exec.CommandLine, exec.Cwd, exec.Env, IsWindowsHost,
                    chunk =>
                    {
                        exec.OnOutputText(chunk);
                        PostUi(() => ctrl.SeedInitialPrompt(chunk.Replace("\r\n", "\n").Replace("\n", "\r\n")));
                    },
                    code =>
                    {
                        PostUi(() => ctrl.SeedInitialPrompt("\r\n\x1b[90m[process exited with code " + code + "]\x1b[0m\r\n"));
                        exec.OnExited(code);
                    });
            }
            return exec;
        }

        /// <summary>A terminal named after the task, reused when its previous run has finished ("shared" panel).</summary>
        private TerminalSessionEntry GetTaskTerminal(TaskDefinition task, string cwd)
        {
            string title = "Task - " + task.Label;
            bool reusable = task.Panel != "new";
            var existing = reusable ? terminalSessions.FirstOrDefault(t => t.TaskLabel == task.DisplayLabel && !runningTasks.Any(r => ReferenceEquals(r.Terminal, t) && r.Exec.IsRunning)) : null;
            if (existing != null)
            {
                ActivateTerminalSession(existing);
                return existing;
            }
            var termCtrl = new AvaloniaTerminalEmulatorControl();
            if (currentTheme != null) termCtrl.ApplyTheme(currentTheme);
            var entry = new TerminalSessionEntry { Title = title, ShellCommand = "task", Control = termCtrl, KeepOpenOnExit = true, TaskLabel = task.DisplayLabel };
            termCtrl.WorkspaceRootProvider = () => workspaceRoot;
            termCtrl.FileLinkActivated += (path, line, col) =>
            {
                if (OpenFileInTab(path, preview: false) != null && line > 0) PrimaryEditor.GoToLine(line, Math.Max(1, col));
            };
            terminalSessions.Add(entry);
            ActivateTerminalSession(entry);
            return entry;
        }

        private void OnTaskExited(RunningTask rt)
        {
            runningTasks.Remove(rt);
            var ex = rt.Exec;
            string label = ex.Task.Label;
            int errs = ex.ErrorCount, warns = ex.WarningCount;
            string probs = ex.Matchers.HasMatchers ? "  (" + errs + " error" + (errs == 1 ? "" : "s") + ", " + warns + " warning" + (warns == 1 ? "" : "s") + ")" : "";
            if (ex.WasTerminated) SetStatusMessage("Task '" + label + "' terminated.");
            else if (ex.ExitCode == 0) SetStatusMessage("Task '" + label + "' finished" + probs + ".");
            else SetStatusMessage("Task '" + label + "' failed with exit code " + ex.ExitCode + probs + ".");
            try
            {
                var session = rt.Terminal?.Control?.Session;
                if (session != null) session.Buffer.ProcessText("\r\n\x1b[90m *  Terminal will be reused by tasks.\x1b[0m\r\n");
                rt.Terminal?.Control?.InvalidateVisual();
            }
            catch { }
            ApplyTaskProblemsToUi();
        }

        public void TerminateTask()
        {
            var live = runningTasks.Where(r => r.Exec.IsRunning).ToList();
            if (live.Count == 0) { SetStatusMessage("No task is running."); return; }
            if (live.Count == 1) { TerminateRunningTask(live[0]); return; }
            var entries = live.Select(r => new PaletteEntryItem { Category = "Terminate", Title = r.Exec.Task.DisplayLabel, Execute = () => TerminateRunningTask(r) }).ToList();
            entries.Insert(0, new PaletteEntryItem { Category = "Terminate", Title = "All Running Tasks", Execute = () => { foreach (var r in live) TerminateRunningTask(r); } });
            CommandPalette.Open(">", entries, currentTheme?.Id);
        }

        private void TerminateRunningTask(RunningTask rt)
        {
            try { rt.Exec.Terminate?.Invoke(); } catch { }
            runningTasks.Remove(rt);
        }

        // ------------------------------------------------------------------------------------------------
        // Problems from tasks
        // ------------------------------------------------------------------------------------------------

        private void OnTaskProblemsChanged()
        {
            PostUi(() => { taskProblemsDebounce?.Stop(); taskProblemsDebounce?.Start(); });
        }

        /// <summary>Re-merges task problems into open buffers (squiggles) and refreshes the Problems panel now.</summary>
        public void ApplyTaskProblemsToUi()
        {
            foreach (var t in openTabs)
            {
                if (t == null || string.IsNullOrEmpty(t.FilePath) || t.IsLargeFileViewer) continue;
                LspDiagnosticsStore.MergeInto(t);
            }
            RefreshOutlineAndProblems(activeTab);
            PrimaryEditor?.Canvas?.InvalidateVisual();
            if (isEditorSplit) SplitEditor?.Canvas?.InvalidateVisual();
        }

        /// <summary>Problems panel hook: task problems of files other than the active editor.</summary>
        private void AppendTaskProblemsForOtherFiles(List<Control> items, EditorTabBuffer tab, ref int errCount, ref int warnCount)
        {
            problemsPanelExtra.Clear();
            string filter = (ProblemsFilterText ?? "").Trim();
            string activeKey = tab != null && !string.IsNullOrEmpty(tab.FilePath) ? LspText.PathKey(tab.FilePath) : null;
            foreach (var d in TaskProblemStore.All())
            {
                if (activeKey != null && LspText.PathKey(d.FilePath) == activeKey) continue;
                bool isErr = string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase);
                if (isErr) errCount++; else warnCount++;
                string rel = !string.IsNullOrEmpty(d.RelativePath) ? d.RelativePath : Path.GetFileName(d.FilePath);
                string rowText = (isErr ? "⊗" : "△") + " [" + d.Severity + "] " + rel + ":" + d.Line + ":" + d.Column + " — " + d.Message + "  (" + d.Source + ")";
                if (!string.IsNullOrEmpty(filter) && rowText.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                problemsPanelExtra.Add(d);
                string pFileName = Path.GetFileName(d.FilePath ?? rel);
                var probRow = new StackPanel { Orientation = global::Avalonia.Layout.Orientation.Horizontal, Spacing = 5, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
                probRow.Children.Add(AvaloniaExplorerTree.CreateSetiFileIconControl(pFileName, currentTheme));
                probRow.Children.Add(new LiteralTextBlock(rowText)
                {
                    SetiFileName = pFileName,
                    SetiIsLight = currentTheme != null && currentTheme.IsLight,
                    FontFamily = new FontFamily("Cascadia Code, Consolas, Menlo, monospace"),
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(isErr ? Color.FromRgb(248, 113, 113) : Color.FromRgb(250, 204, 21)),
                    VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center
                });
                items.Add(probRow);
            }
        }

        private bool TryNavigateTaskProblem(int extraIndex)
        {
            if (extraIndex < 0 || extraIndex >= problemsPanelExtra.Count) return false;
            var d = problemsPanelExtra[extraIndex];
            if (string.IsNullOrEmpty(d.FilePath) || !File.Exists(d.FilePath)) { SetStatusMessage(d.FilePath + " not found."); return true; }
            MainUi.Post(() => OpenFileAtLocation(d.FilePath, Math.Max(1, d.Line), Math.Max(1, d.Column), 0, preview: false, focusEditor: true));
            return true;
        }

        // ------------------------------------------------------------------------------------------------
        // Save participants and auto save
        // ------------------------------------------------------------------------------------------------

        /// <summary>Hook in SaveBufferToDisk: trim trailing whitespace / final newlines before writing.</summary>
        private void ApplySaveParticipants(EditorTabBuffer tab)
        {
            if (tab == null || tab.IsLargeFileViewer) return;
            bool changed = false;
            bool formatOnSave = (settings != null && settings.FormatOnSave) || (effectiveWorkspaceSettings != null && effectiveWorkspaceSettings.FormatOnSave);
            if (formatOnSave && autoSaveDepth == 0)
            {
                string path = LspPathFor(tab);
                if (path == null || lsp == null || !lsp.Supports(path, "documentFormattingProvider"))
                {
                    int baseTabSize = effectiveWorkspaceSettings != null ? effectiveWorkspaceSettings.TabSize : settings.TabSize;
                    bool baseSpaces = effectiveWorkspaceSettings != null ? effectiveWorkspaceSettings.InsertSpaces : settings.InsertSpaces;
                    int tabSize = EditorIndentation.EffectiveTabSize(tab, baseTabSize);
                    bool spaces = EditorIndentation.EffectiveInsertSpaces(tab, baseSpaces);
                    if (SaveActions.FormatBufferFallback(tab, tabSize, spaces))
                        changed = true;
                }
            }
            var opts = SaveActionOptions.FromSettings(settings, autoSaveDepth > 0);
            if (effectiveWorkspaceSettings != null)
            {
                opts.TrimTrailingWhitespace |= effectiveWorkspaceSettings.TrimTrailingWhitespaceOnSave;
                opts.InsertFinalNewline |= effectiveWorkspaceSettings.InsertFinalNewlineOnSave;
                opts.TrimFinalNewlines |= effectiveWorkspaceSettings.TrimFinalNewlinesOnSave;
            }
            EditorConfigResolver.ApplyBeforeSave(tab, opts); // end_of_line, charset, final newline / trailing whitespace
            if (opts.Any && SaveActions.ApplyToBuffer(tab, opts))
                changed = true;
            if (changed)
            {
                if (ReferenceEquals(PrimaryEditor?.CurrentBuffer, tab)) PrimaryEditor.Canvas.InvalidateVisual();
                if (isEditorSplit && ReferenceEquals(SplitEditor?.CurrentBuffer, tab)) SplitEditor.Canvas.InvalidateVisual();
            }
        }

        /// <summary>
        /// Hook in SaveActiveTab: editor.formatOnSave with a running language server formats first (1.5 s budget, like
        /// VS Code's formatOnSaveTimeout), then saves. Returns true when the save was taken over.
        /// </summary>
        private bool TryFormatThenSave(EditorTabBuffer tab)
        {
            bool formatOnSave = (settings != null && settings.FormatOnSave) || (effectiveWorkspaceSettings != null && effectiveWorkspaceSettings.FormatOnSave);
            if (tab == null || !formatOnSave || tab.IsLargeFileViewer || string.IsNullOrEmpty(tab.FilePath)) return false;
            string path = LspPathFor(tab);
            if (path == null || lsp == null || !lsp.Supports(path, "documentFormattingProvider")) return false;
            _ = FormatThenSaveAsync(tab, path);
            return true;
        }

        private async Task FormatThenSaveAsync(EditorTabBuffer tab, string path)
        {
            string before = LspEditing.BufferText(tab);
            List<LspTextEdit> edits = null;
            try
            {
                using (var cts = new CancellationTokenSource(1500))
                {
                    int tabSize = EditorIndentation.EffectiveTabSize(tab, settings.TabSize);
                    bool spaces = EditorIndentation.EffectiveInsertSpaces(tab, settings.InsertSpaces);
                    var req = lsp.RequestFormattingAsync(path, null, tabSize, spaces, cts.Token);
                    var done = await Task.WhenAny(req, Task.Delay(1600));
                    if (done == req) edits = req.Result;
                }
            }
            catch { edits = null; }
            if (edits != null && edits.Count > 0 && LspEditing.BufferText(tab) == before)
            {
                if (LspEditing.ApplyEditsToBuffer(tab, edits, true) && ReferenceEquals(PrimaryEditor.CurrentBuffer, tab))
                    PrimaryEditor.Canvas.CommitExternalEdit();
            }
            SaveBufferToDisk(tab);
        }

        /// <summary>Set when the workspace's .vscode/settings.json sets files.autoSave / files.autoSaveDelay.</summary>
        private bool workspaceOverridesAutoSave;

        /// <summary>
        /// The workspace snapshot only when the workspace itself sets files.autoSave (including "off"), as in VS Code.
        /// Otherwise the live user settings: the snapshot is rebuilt only when settings files reload, so a mode changed
        /// from the UI or palette would keep the old behaviour until then.
        /// </summary>
        private IdePersistentSettings EffectiveAutoSaveSettings =>
            (effectiveWorkspaceSettings != null && workspaceOverridesAutoSave) ? effectiveWorkspaceSettings : settings;

        /// <summary>files.autoSave = afterDelay: called on edits; saves after files.autoSaveDelay of inactivity.</summary>
        private void ScheduleAutoSave(EditorTabBuffer buf)
        {
            if (buf == null || string.IsNullOrEmpty(buf.FilePath) || !File.Exists(buf.FilePath)) return;
            if (!AutoSavePolicy.IsEligible(buf)) return;
            var eff = EffectiveAutoSaveSettings;
            pendingAutoSave.Add(buf);
            if (autoSaveTimer == null) { FlushPendingAutoSave(); return; }
            autoSaveTimer.Stop();
            autoSaveTimer.Interval = TimeSpan.FromMilliseconds(eff != null ? eff.EffectiveAutoSaveDelayMs : settings.EffectiveAutoSaveDelayMs);
            autoSaveTimer.Start();
        }

        /// <summary>Saves buffers waiting for the auto-save delay now (also used by tests: DispatcherTimer doesn't tick headless).</summary>
        public void FlushPendingAutoSave()
        {
            var list = pendingAutoSave.ToList();
            pendingAutoSave.Clear();
            foreach (var b in list)
            {
                if (b.IsDirty && openTabs.Contains(b) && !string.IsNullOrEmpty(b.FilePath) && File.Exists(b.FilePath)) AutoSaveBuffer(b);
            }
        }

        private void AutoSaveBuffer(EditorTabBuffer b)
        {
            if (!AutoSavePolicy.IsEligible(b)) return; // never writes an inline proposal that is still under review
            autoSaveDepth++;
            try { SaveBufferToDisk(b); }
            finally { autoSaveDepth--; }
        }

        private void SaveAllDirtyFileBuffers(bool autoSave)
        {
            foreach (var t in openTabs.ToList())
            {
                if (t == null || !t.IsDirty || t.IsUntitled || t.IsLargeFileViewer || string.IsNullOrEmpty(t.FilePath) || !File.Exists(t.FilePath)) continue;
                if (autoSave) AutoSaveBuffer(t); else SaveBufferToDisk(t);
            }
        }

        /// <summary>Hook in ActivateTab: files.autoSave = onFocusChange saves the editor being left.</summary>
        private void OnEditorFocusLeaving(EditorTabBuffer leaving, EditorTabBuffer next)
        {
            if (leaving == null || ReferenceEquals(leaving, next) || !AutoSavePolicy.SavesOnEditorFocusLoss(EffectiveAutoSaveSettings)) return;
            if (AutoSavePolicy.IsEligible(leaving) && openTabs.Contains(leaving))
                AutoSaveBuffer(leaving);
        }

        private EditorTabBuffer focusedEditorBufferForAutoSave;

        /// <summary>
        /// Tracks which editor has keyboard focus; when focus moves to anything outside the editors (explorer, search,
        /// terminal, panels, chat, …) the buffer that was being edited is saved (onFocusChange). Widgets inside an editor
        /// (find / inline AI bars) keep the editor focused, as in VS Code.
        /// </summary>
        private void OnWorkbenchGotFocusForAutoSave(object sender, Avalonia.Input.GotFocusEventArgs e)
        {
            var src = e.Source as Avalonia.Visual;
            AvaloniaEditorControl editor = null;
            for (var v = src; v != null; v = v.GetVisualParent())
            {
                if (ReferenceEquals(v, PrimaryEditor)) { editor = PrimaryEditor; break; }
                if (ReferenceEquals(v, SplitEditor)) { editor = SplitEditor; break; }
            }
            var leaving = focusedEditorBufferForAutoSave;
            focusedEditorBufferForAutoSave = editor?.CurrentBuffer;
            if (leaving == null || ReferenceEquals(leaving, focusedEditorBufferForAutoSave)) return;
            if (AutoSavePolicy.SavesOnEditorFocusLoss(EffectiveAutoSaveSettings) && openTabs.Contains(leaving) && AutoSavePolicy.IsEligible(leaving))
                AutoSaveBuffer(leaving);
        }

        private List<PaletteEntryItem> BuildTaskPaletteCommands()
        {
            return new List<PaletteEntryItem>
            {
                new PaletteEntryItem { Category = "Tasks", Title = "Run Task...", Execute = OpenRunTaskPicker },
                new PaletteEntryItem { Category = "Tasks", Title = "Run Build Task", Shortcut = "Ctrl+Shift+B", Execute = RunBuildTask },
                new PaletteEntryItem { Category = "Tasks", Title = "Run Test Task", Execute = RunTestTask },
                new PaletteEntryItem { Category = "Tasks", Title = "Rerun Last Task", Execute = RerunLastTask },
                new PaletteEntryItem { Category = "Tasks", Title = "Terminate Task", Execute = TerminateTask },
                new PaletteEntryItem { Category = "Tasks", Title = "Configure Tasks...", Execute = ConfigureTasksJson },
                new PaletteEntryItem { Category = "Problems", Title = "Clear Task Problems", Execute = () => { TaskProblemStore.ClearAll(); ApplyTaskProblemsToUi(); } },
                new PaletteEntryItem { Category = "Files", Title = "Toggle Auto Save (afterDelay)", Execute = () => { settings.SetAutoSaveMode(settings.EffectiveAutoSaveMode == IdePersistentSettings.AutoSaveOff ? IdePersistentSettings.AutoSaveAfterDelay : IdePersistentSettings.AutoSaveOff); try { settings.Save(); } catch { } SetStatusMessage("Auto Save: " + settings.EffectiveAutoSaveMode); } },
            };
        }
    }
}
