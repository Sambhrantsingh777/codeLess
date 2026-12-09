using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using codeLess.Core;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    public class TerminalSessionEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "pwsh";
        public string ShellCommand { get; set; } = "";
        public AvaloniaTerminalEmulatorControl Control { get; set; }
        /// <summary>Task terminals stay open after their process exits ("Terminal will be reused by tasks").</summary>
        public bool KeepOpenOnExit { get; set; }
        /// <summary>Display label of the task that owns this terminal (null for shells).</summary>
        public string TaskLabel { get; set; }
    }

    public partial class MainWindow : Window
    {
        // Core State & Engine
        private StudioSettings settings;
        private StudioTheme currentTheme;
        private LlmHarnessAndAgentEngine aiEngine;

        private LlmHarnessAndAgentEngine EnsureAiEngine()
        {
            if (aiEngine == null)
            {
                aiEngine = new LlmHarnessAndAgentEngine(settings);
                if (rymiqAccountOverride != null) aiEngine.RymiqAccount = rymiqAccountOverride;
                aiEngine.OnRequestToolApproval = RequestAgentToolApproval;
                aiEngine.OnEnsureIndexed = EnsureWorkspaceIndexed;
                aiEngine.DiagnosticsProvider = new LspDiagnosticsProvider();
                aiEngine.OnAgentFeedStatus = msg => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!windowClosed && AgentFeed != null)
                        AgentFeed.AddMessage(new AvaloniaAgentFeedItem { Role = "system", Content = msg });
                });
                aiEngine.OnTodosChanged = () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!windowClosed && AgentFeed != null && aiEngine != null)
                        AgentFeed.UpdateTodos(aiEngine.AgentTodos);
                });
            }
            return aiEngine;
        }

        public bool IsAgentEngineCreated => aiEngine != null;
        public bool IsAgentTrustCreated => agentTrust != null;
        public bool IsDebuggerCreated => debugController != null;
        public bool IsBlameServiceCreated => blameService != null;
        public bool IsLanguageServerManagerCreated => lsp != null;
        public bool IsNetworkPanelCreated => networkActivityWindow != null;
        private string workspaceRoot = "";
        private readonly List<string> workspaceFiles = new List<string>();
        private readonly List<string> additionalWorkspaceFolders = new List<string>();
        private readonly List<EditorTabBuffer> openTabs = new List<EditorTabBuffer>();
        private readonly Stack<string> closedTabHistory = new Stack<string>();
        private EditorTabBuffer activeTab;
        private bool showWelcomeTab = true;
        private string activeSidebarView = "explorer";
        private string activeBottomTab = "terminal";
        private string currentAgentMode = "build";
        private bool isZenMode = false;
        private bool isFullScreen = false;
        private bool isBottomDockMaximized = false;
        private double savedBottomDockHeight = 225;
        private DateTime lastCtrlKChordTime = DateTime.MinValue;
        private readonly List<(string FilePath, int Line, int Column)> navHistory = new List<(string, int, int)>();
        private int navHistoryIndex = -1;
        private bool suppressNavRecord = false;
        private (string FilePath, int Line, int Column) lastEditLocation = ("", 0, 0);
        private (EditorTabBuffer Tab, int Line, int Col, int ScrollTop) savedSymbolPreviewState;
        private string selectedForComparePath = "";
        private CancellationTokenSource workspaceLoadCts;
        private int workspaceLoadGeneration = 0;
        private DispatcherTimer debouncedUiSyncTimer;
        private EditorTabBuffer pendingDebouncedBuffer;
        private EditorTabBuffer lastRenderedTabRef;
        private bool lastRenderedTabDirty = false;
        private bool lastRenderedTabPreview = false;
        private int lastRenderedOpenTabCount = -1;

        // Unsaved Prompt Override for Headless Testing
        public Func<IReadOnlyList<EditorTabBuffer>, UnsavedPromptResult> UnsavedPromptOverride { get; set; }
        public bool SuppressUnsavedPrompts { get; set; } = false;

        // Top Title & Menu Bar
        private Border topMenuBarBorder;
        private Menu mainTopMenu;
        private Button commandCenterBtn;
        private TextBlock commandCenterText;

        // Main Workbench Grid
        private Grid workbenchCenterGrid;
        private Border activityBarBorder;
        private readonly Dictionary<string, (Button Btn, VectorIconControl Icon, Border ActiveBar)> activityBarButtons
            = new Dictionary<string, (Button, VectorIconControl, Border)>(StringComparer.OrdinalIgnoreCase);

        // Primary Sidebar
        private Border sidebarBorder;
        private TextBlock sidebarHeaderTitle;
        private StackPanel sidebarHeaderActions;
        private AvaloniaIndeterminateBar sidebarProgressBar;
        private Grid explorerPanelView;
        private Button openEditorsHeaderBtn;
        private StackPanel openEditorsStack;
        private Button workspaceFolderHeaderBtn;
        public AvaloniaExplorerTree ExplorerTree { get; private set; }
        private Button outlineHeaderBtn;
        private ListBox outlineListBox;
        private Grid searchPanelView;
        private TextBox workspaceSearchInput;
        private TextBox workspaceReplaceInput;
        private bool wsSearchMatchCase = false;
        private bool wsSearchWholeWord = false;
        private bool wsSearchRegex = false;
        private Button wsMatchCaseBtn;
        private Button wsWholeWordBtn;
        private Button wsRegexBtn;
        private TextBlock workspaceSearchSummary;
        private ListBox workspaceSearchResultsList;
        private readonly List<(string FilePath, int LineNumber, string Preview)> workspaceSearchHits = new List<(string, int, string)>();

        private Grid scmPanelView;
        private TextBlock scmBranchBanner;
        private TextBox scmCommitInput;
        private TextBlock scmStagedHeader;
        private StackPanel scmStagedListStack;
        private TextBlock scmChangesHeader;
        private StackPanel scmChangesListStack;
        private List<GitStatusEntry> currentGitEntries = new List<GitStatusEntry>();

        private Grid runDebugPanelView;
        private ComboBox runConfigCombo;
        private TextBlock runStatusSummary;

        private Grid extensionsPanelView;
        private TextBox extensionsSearchInput;
        private StackPanel extensionsCardsStack;

        private Grid harnessPanelView;
        private TextBox harnessSystemPromptInput;
        private TextBox harnessVerifyCmdInput;

        // Center Editor Area & Tab Strip
        private Border tabStripBorder;
        private StackPanel tabStripStack;
        private Grid editorSplitGrid;
        public AvaloniaEditorControl PrimaryEditor { get; private set; }
        public KeybindingManager KeybindingManager { get; private set; }
        public bool IsClosed => windowClosed;
        private bool _isApplyingReloadedSettings;

        private void ApplyReloadedSettings(codeLess.Studio.IdePersistentSettings incoming)
        {
            if (windowClosed || _isApplyingReloadedSettings || !IsVisible || PlatformImpl == null || Application.Current == null) return;
            _isApplyingReloadedSettings = true;
            try
            {
                var src = incoming ?? codeLess.Studio.IdePersistentSettings.Load();
                if (this.settings == null || ReferenceEquals(src, this.settings)) return;

                float newFontSize = src.EditorFontSize <= 11f ? 13f : src.EditorFontSize;
                int newTabSize = System.Math.Max(1, System.Math.Min(16, src.TabSize <= 0 ? 4 : src.TabSize));
                bool visualChanged =
                    System.Math.Abs(this.settings.EditorFontSize - newFontSize) > 0.01f ||
                    this.settings.TabSize != src.TabSize ||
                    this.settings.InsertSpaces != src.InsertSpaces ||
                    this.settings.WordWrap != src.WordWrap ||
                    this.settings.ShowMinimap != src.ShowMinimap ||
                    this.settings.ShowBreadcrumbs != src.ShowBreadcrumbs ||
                    (!string.IsNullOrWhiteSpace(src.ActiveThemeId) && !string.Equals(this.settings.ActiveThemeId, src.ActiveThemeId, StringComparison.OrdinalIgnoreCase));

                this.settings.EditorFontSize = newFontSize;
                this.settings.TabSize = src.TabSize;
                this.settings.InsertSpaces = src.InsertSpaces;
                this.settings.WordWrap = src.WordWrap;
                this.settings.ShowMinimap = src.ShowMinimap;
                this.settings.ShowBreadcrumbs = src.ShowBreadcrumbs;
                if (!string.IsNullOrWhiteSpace(src.ActiveThemeId))
                    this.settings.ActiveThemeId = src.ActiveThemeId;
                this.settings.WindowRestoreWindows = src.WindowRestoreWindows;
                if (src.RestoreWindowPaths != null)
                    this.settings.RestoreWindowPaths = new List<string>(src.RestoreWindowPaths);

                if (!visualChanged) return;

                codeLess.Studio.EditorNicetyOptions.ApplyFrom(src);
                if (PrimaryEditor?.Canvas != null) PrimaryEditor.Canvas.DisplayTabSize = newTabSize;
                if (SplitEditor?.Canvas != null) SplitEditor.Canvas.DisplayTabSize = newTabSize;
                codeLess.AvaloniaApp.AvaloniaVirtualEditorCanvas.InsertSpacesSetting = settings.InsertSpaces;
                if (!string.IsNullOrWhiteSpace(settings.ThemeId))
                {
                    var newTheme = codeLess.Studio.StudioTheme.GetById(settings.ThemeId);
                    if (newTheme != null && !string.Equals(newTheme.Id, currentTheme?.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        currentTheme = newTheme;
                        ApplyTheme(currentTheme, persistSetting: false);
                    }
                }
                if (PrimaryEditor != null && PrimaryEditor.Canvas != null)
                {
                    PrimaryEditor.ShowMinimap = settings.ShowMinimap;
                    PrimaryEditor.ShowBreadcrumbs = settings.ShowBreadcrumbs;
                    PrimaryEditor.Canvas.FontSizePx = settings.EditorFontSize;
                    PrimaryEditor.Canvas.InvalidateVisual();
                }
                if (SplitEditor != null && SplitEditor.Canvas != null)
                {
                    SplitEditor.ShowMinimap = settings.ShowMinimap;
                    SplitEditor.ShowBreadcrumbs = settings.ShowBreadcrumbs;
                    SplitEditor.Canvas.FontSizePx = settings.EditorFontSize;
                    SplitEditor.Canvas.InvalidateVisual();
                }
                ApplyEditorIndentAndWrapSettings(this.settings);
            }
            finally
            {
                _isApplyingReloadedSettings = false;
            }
        }

        private void OnSettingsFileChanged(codeLess.Studio.IdePersistentSettings newSettings)
        {
            if (windowClosed) return;
            if (ReferenceEquals(newSettings, this.settings)) return;
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                ApplyReloadedSettings(newSettings);
            }
            else
            {
                int ver = codeLess.Studio.IdePersistentSettings.InProcessSaveVersion;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (windowClosed) return;
                    if (codeLess.Studio.IdePersistentSettings.InProcessSaveVersion != ver) return;
                    ApplyReloadedSettings(newSettings);
                });
            }
        }

        public float GetEditorFontSizeForTests() { return (float)PrimaryEditor.Canvas.FontSizePx; }
        public bool TestCheckDisposed() {
            return windowClosed && terminalSessions.Count == 0 && (workspaceLoadCts == null || workspaceLoadCts.IsCancellationRequested);
        }
        public void TestAddWorkspaceFolder(string path) { workspaceFiles.Add(path); }
        public AvaloniaEditorControl SplitEditor { get; private set; }
        private Border splitEditorBorder;
        private bool isEditorSplit = false;

        // Bottom Panel (Problems / Output / Terminal)
        private Border bottomPanelBorder;
        private Button btmProblemsTabBtn;
        private Button btmOutputTabBtn;
        private Button btmTerminalTabBtn;
        private Button btmDebugConsoleTabBtn;
        private Button btmPortsTabBtn;
        private StackPanel terminalToolbarActions;
        private ComboBox shellProfileSelector;
        private ListBox problemsListBox;
        private TextBox outputStreamBox;
        private ComboBox outputChannelCombo;
        private Grid terminalHostGrid;
        private Grid terminalEmulatorSplitGrid;
        private Border terminalSessionListBorder;
        private StackPanel terminalSessionListStack;
        private readonly List<TerminalSessionEntry> terminalSessions = new List<TerminalSessionEntry>();
        private TerminalSessionEntry activeTerminalSession;
        private TerminalSessionEntry secondarySplitTerminalSession;
        private bool isTerminalSplit = false;

        // Right AI Agent & Composer Dock
        private Border rightChatDockBorder;
        private AvaloniaIndeterminateBar chatProgressBar;
        private Border multiFileChangesetBar;
        private TextBlock changesetSummaryText;
        public AvaloniaAgentFeedControl AgentFeed { get; private set; }
        private WrapPanel contextPillsWrap;
        private readonly List<string> attachedContextPills = new List<string>();
        private TextBox chatPromptInput;
        private Border chatAtMentionPopupBorder;
        private ListBox chatAtMentionListBox;
        private readonly List<ChatAtMentionItem> chatAtMentionSuggestions = new List<ChatAtMentionItem>();
        private bool suppressChatAtMentionUpdate;
        public TextBox ChatPromptInput => chatPromptInput;
        public IReadOnlyList<string> AttachedContextPills => attachedContextPills;
        public bool IsChatAtMentionPopupOpen => chatAtMentionPopupBorder != null && chatAtMentionPopupBorder.IsVisible;
        public IReadOnlyList<ChatAtMentionItem> ChatAtMentionSuggestions => chatAtMentionSuggestions;
        public int ChatAtMentionSelectedIndex
        {
            get => chatAtMentionListBox != null ? chatAtMentionListBox.SelectedIndex : -1;
            set { if (chatAtMentionListBox != null) chatAtMentionListBox.SelectedIndex = value; }
        }
        private readonly Dictionary<string, Button> agentModeButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Tests: the composer's Build / Plan pills by mode id ("agent", "plan").</summary>
        public IReadOnlyDictionary<string, Button> AgentModeButtons => agentModeButtons;
        private ComboBox chatProviderCombo;
        private ComboBox chatModelCombo;
        private Button chatSendBtn;

        // Status Bar
        private Border statusBarBorder;
        private Button statusRemoteBtn;
        private Button statusBranchBtn;
        private Button statusProblemsBtn;
        private TextBlock statusMessageLabel;
        private TextBlock statusChordLabel;
        private Button statusLnColBtn;
        private Button statusSpacesBtn;
        private Button statusEncodingBtn;
        private Button statusEolBtn;
        private Button statusLanguageBtn;
        private Button statusAiModelBtn;
        private Button statusNotificationsBellBtn;
        private readonly Dictionary<EditorTabBuffer, TextBlock> tabDirtyDots = new Dictionary<EditorTabBuffer, TextBlock>();
        private readonly Dictionary<EditorTabBuffer, Button> tabCloseButtons = new Dictionary<EditorTabBuffer, Button>();
        public string ProblemsFilterText { get; private set; } = "";
        public List<WorkbenchNotificationEntry> NotificationsHistory { get; } = new List<WorkbenchNotificationEntry>();
        public HashSet<string> SuppressedNotificationIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Border ActiveNotificationToast { get; private set; }
        public bool IsNotificationCenterOpen { get; private set; }
        private string explorerClipboardPath = "";
        private bool explorerClipboardIsCut = false;
        public string ExplorerClipboardPath => explorerClipboardPath;
        public bool ExplorerClipboardIsCut => explorerClipboardIsCut;

        public void SetTabHoverState(EditorTabBuffer tab, bool hovered)
        {
            if (tab == null) return;
            bool isActive = ReferenceEquals(tab, activeTab);
            if (tabDirtyDots.TryGetValue(tab, out var dot) && dot != null)
            {
                dot.IsVisible = !hovered;
            }
            if (tabCloseButtons.TryGetValue(tab, out var closeBtn) && closeBtn != null)
            {
                if (tab.IsDirty)
                {
                    closeBtn.IsVisible = hovered;
                    closeBtn.Opacity = hovered ? 1 : 0;
                }
                else
                {
                    closeBtn.IsVisible = true;
                    closeBtn.Opacity = (hovered || isActive) ? 1 : 0;
                }
            }
        }

        public bool IsTabDirtyDotVisible(EditorTabBuffer tab) =>
            tab != null && tabDirtyDots.TryGetValue(tab, out var dot) && dot != null && dot.IsVisible;

        public bool IsTabCloseButtonVisible(EditorTabBuffer tab) =>
            tab != null && tabCloseButtons.TryGetValue(tab, out var btn) && btn != null && btn.IsVisible && btn.Opacity > 0.5;

        public void SetProblemsFilter(string filter)
        {
            ProblemsFilterText = filter ?? "";
            RefreshOutlineAndProblems(activeTab);
        }

        public bool ShowWorkbenchNotification(
            string id,
            string severity,
            string message,
            string actionLabel = null,
            Action onAction = null,
            bool canDoNotShowAgain = false)
        {
            if (!string.IsNullOrEmpty(id) && SuppressedNotificationIds.Contains(id))
                return false;

            var entry = new WorkbenchNotificationEntry
            {
                Id = id ?? "",
                Severity = severity ?? "info",
                Message = message ?? "",
                ActionLabel = actionLabel,
                OnAction = onAction,
                CanDoNotShowAgain = canDoNotShowAgain,
                TimestampUtc = DateTime.UtcNow
            };
            NotificationsHistory.Add(entry);
            DismissActiveNotificationToast();

            var buttons = new List<Button>();
            if (!string.IsNullOrEmpty(actionLabel))
            {
                var actBtn = new Button { Content = actionLabel, Name = "NotificationActionBtn" };
                actBtn.Click += (s, e) =>
                {
                    DismissActiveNotificationToast();
                    onAction?.Invoke();
                };
                buttons.Add(actBtn);
            }
            if (canDoNotShowAgain && !string.IsNullOrEmpty(id))
            {
                var dnsBtn = new Button { Content = "Do Not Show Again", Name = "NotificationDoNotShowAgainBtn" };
                dnsBtn.Click += (s, e) =>
                {
                    SuppressedNotificationIds.Add(id);
                    DismissActiveNotificationToast();
                };
                buttons.Add(dnsBtn);
            }

            var toast = WorkbenchStyles.BuildNotification(
                currentTheme ?? StudioTheme.GetById(StudioTheme.DefaultThemeId),
                severity ?? "info",
                new TextBlock { Text = message ?? "" },
                null,
                buttons.ToArray(),
                !string.IsNullOrEmpty(actionLabel),
                DismissActiveNotificationToast);
            toast.Margin = new Thickness(0, 0, 12, 12);
            toast.ZIndex = 75;
            Grid.SetColumnSpan(toast, 2);
            editorSplitGrid.Children.Add(toast);
            ActiveNotificationToast = toast;
            return true;
        }

        public void DismissActiveNotificationToast()
        {
            if (ActiveNotificationToast != null)
            {
                editorSplitGrid?.Children.Remove(ActiveNotificationToast);
                ActiveNotificationToast = null;
            }
        }

        public void ToggleNotificationsCenter()
        {
            IsNotificationCenterOpen = !IsNotificationCenterOpen;
            if (!IsNotificationCenterOpen)
            {
                if (ModalHost.IsVisible && ModalHost.ActiveDialogId == "notifications-center")
                    ModalHost.CloseModal();
                return;
            }

            var stack = new StackPanel { Spacing = 6 };
            if (NotificationsHistory.Count == 0)
            {
                stack.Children.Add(new TextBlock { Text = "No new notifications.", FontSize = UiTokens.FontUi });
            }
            else
            {
                foreach (var n in NotificationsHistory.AsEnumerable().Reverse().Take(20))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = $"[{n.Severity.ToUpperInvariant()}] {n.Message}",
                        FontSize = UiTokens.FontUi,
                        TextWrapping = TextWrapping.Wrap
                    });
                }
            }
            ModalHost.ShowModal("notifications-center", $"Notifications ({NotificationsHistory.Count})", stack, 460);
        }

        // Overlays & Modals
        public AvaloniaCommandPaletteOverlay CommandPalette { get; private set; }
        public AvaloniaModalDialogHost ModalHost { get; private set; }

        // Public Accessors for Parity & Headless Verification
        public Menu TopMenuControl => mainTopMenu;
        public IReadOnlyList<string> WorkspaceFiles => workspaceFiles;
        public IReadOnlyList<(string FilePath, int LineNumber, string Preview)> WorkspaceSearchHits => workspaceSearchHits;
        public IReadOnlyList<EditorTabBuffer> OpenTabs => openTabs;
        public EditorTabBuffer ActiveTab => activeTab;
        public string WorkspaceRoot => workspaceRoot;
        public StudioSettings CurrentSettings => settings;
        public StudioTheme CurrentTheme => currentTheme;
        public string ActiveSidebarView => activeSidebarView;
        public string ActiveBottomTab => activeBottomTab;
        public string CurrentAgentMode => currentAgentMode;
        public bool IsSidebarVisible => sidebarBorder.IsVisible;
        public bool IsBottomPanelVisible => bottomPanelBorder.IsVisible;
        public bool IsRightChatVisible => rightChatDockBorder.IsVisible;
        public bool IsEditorSplit => isEditorSplit;
        public bool IsTerminalSplit => isTerminalSplit;
        public bool IsZenMode => isZenMode;
        public bool IsCommandPaletteOpen => CommandPalette.IsVisible;
        public bool IsModalOpen => ModalHost.IsVisible;
        public string ActiveModalId => ModalHost.ActiveDialogId;
        public IReadOnlyList<TerminalSessionEntry> TerminalSessions => terminalSessions;
        public TerminalSessionEntry ActiveTerminalSession => activeTerminalSession;
        public IReadOnlyList<GitStatusEntry> GitEntries => currentGitEntries;
        public string StatusBarLineColText => statusLnColBtn?.Content?.ToString() ?? "";
        public string StatusBarLanguageText => statusLanguageBtn?.Content?.ToString() ?? "";
        public string StatusBarEolText => statusEolBtn?.Content?.ToString() ?? "";
        public string StatusBarEncodingText => statusEncodingBtn?.Content?.ToString() ?? "";
        public string StatusBarBranchText => statusBranchBtn?.Content?.ToString() ?? "";
        public bool IsStatusBarLineColVisible => statusLnColBtn?.IsVisible ?? false;
        public bool IsStatusBarSpacesVisible => statusSpacesBtn?.IsVisible ?? false;
        public bool IsStatusBarEncodingVisible => statusEncodingBtn?.IsVisible ?? false;
        public bool IsStatusBarEolVisible => statusEolBtn?.IsVisible ?? false;
        public bool IsStatusBarLanguageVisible => statusLanguageBtn?.IsVisible ?? false;
        public ListBox OutlineListBoxControl => outlineListBox;
        public StackPanel OpenEditorsList => openEditorsStack;
        public ListBox ProblemsListBoxControl => problemsListBox;
        public System.Collections.IEnumerable ProblemsListItemsForTest() =>
            problemsListBox?.ItemsSource?.Cast<Control>().Select(c => c is Panel p ? (p.Children.OfType<LiteralTextBlock>().FirstOrDefault() ?? (Control)p) : c).ToList();
        public Button WorkspaceFolderHeaderButton => workspaceFolderHeaderBtn;
        public string StatusBarChordText => statusChordLabel?.Text ?? "";

        public MainWindow() : this(null) { }

        /// <summary>
        /// UI posts from background work (git, file watcher, indexing, processes) run in the window's own UI execution
        /// context (captured at construction on the UI thread), never in the posting thread's context.
        /// </summary>
        private readonly UiPost mainUiPost = UiPost.CaptureCurrent();
        private UiPost MainUi => mainUiPost;

        public MainWindow(string initialPath)
        {
            Title = "codeLess";
            Width = 1440;
            Height = 900;
            MinWidth = 900;
            MinHeight = 580;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            UseLayoutRounding = true;
            RenderOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);

            TryLoadWindowIcon();

            settings = StudioSettings.Load();
            InitExtensionHost(); // VSIX themes must be registered before the persisted theme is resolved
            if (string.IsNullOrWhiteSpace(settings.ThemeId))
                settings.ThemeId = StudioTheme.DefaultThemeId;
            currentTheme = StudioTheme.GetById(settings.ThemeId);
            if (PrimaryEditor?.Canvas != null) PrimaryEditor.Canvas.DisplayTabSize = Math.Max(1, Math.Min(16, settings.TabSize <= 0 ? 4 : settings.TabSize));
            AvaloniaVirtualEditorCanvas.InsertSpacesSetting = settings.InsertSpaces;
            EditorNicetyOptions.ApplyFrom(settings);
            InitNetworkPrivacy();
            
            codeLess.Studio.IdeSettingsWatcher.Start();
            codeLess.Studio.IdeSettingsWatcher.OnSettingsFileChanged += OnSettingsFileChanged;
            codeLess.Studio.IdePersistentSettings.OnSettingsSavedInProcess += OnSettingsFileChanged;
            Activated += (s, e) => App.WindowManager?.NotifyWindowActivated(this);
            MacWindowZOrder.Attach(this); // macOS: the focused window must also be the front one (Avalonia raises it late)

            // When the user switches away, give back memory freed by editing / terminal bursts (throttled: 1/min).
            Deactivated += (s, e) => ProcessMemoryTrimmer.Trim(compactManagedHeap: true); // user is elsewhere: no visible cost

            BuildWorkbenchLayout();
            InitializeKeybindings();
            // Preferences: "Show Welcome page on startup" (both UIs); off -> the empty-editor watermark like VS Code.
            showWelcomeTab = settings == null || settings.ShowWelcomeOnStartup;
            PrimaryEditor.WelcomeEnabled = showWelcomeTab;
            PrimaryEditor.Canvas.SnippetKeyHandler = e => OnSnippetKey(PrimaryEditor, e);
            SplitEditor.Canvas.SnippetKeyHandler = e => OnSnippetKey(SplitEditor, e);
            InitializeDevTools();
            InitializeWorkbenchParity();
            InitAgentTrust();
            BuildNativeMacMenu();
            InitLanguageServers();
            InitializeWorkspaceTrust();
            ApplyTheme(currentTheme, persistSetting: false);
            InitDebugWorkbench();

            // Register tunnel & bubble key handlers so workbench shortcuts work anywhere
            AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
            InstallMenuKeyHooks(); // MainWindow.Menus.cs: Alt+Z / ⌥Z word wrap from anywhere, Option text-input suppression
            InitEditorSwitcher(); // Ctrl+Tab recently-used-editors picker (key-up of Ctrl commits)
            InitUpdates();
            InitRymiq(); // MainWindow.Updates.cs: Check for Updates → Downloading → Restart to Update

            string startPath = initialPath;

            if (!string.IsNullOrWhiteSpace(startPath))
            {
                if (File.Exists(startPath))
                {
                    string dir = Path.GetDirectoryName(Path.GetFullPath(startPath));
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && !IsUnsafeDefaultStartupDirectory(dir))
                        LoadWorkspace(dir);
                    OpenFileInTab(Path.GetFullPath(startPath), preview: false);
                }
                else if (Directory.Exists(startPath))
                {
                    LoadWorkspace(Path.GetFullPath(startPath));
                }
            }
            else
            {
                CloseWorkspaceFolder();
            }

            EnsureInitialTerminalSession();
            KeybindingManager = keybindings;
            KeybindingManager.RegisterCommands(MenuCommands);
            App.WindowManager?.RegisterWindow(this);
            UpdateWindowTitle();
            UpdateStatusBar();
        }

        private static bool IsHomeOrSystemTempDirectory(string dir)
        {
            try
            {
                string norm = Path.GetFullPath(dir).TrimEnd('\\', '/');
                string home = (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "").TrimEnd('\\', '/');
                if (!string.IsNullOrEmpty(home) && string.Equals(norm, home, StringComparison.Ordinal)) return true;
                foreach (string d in new[] { "/home", "/root", "/tmp", "/var/tmp", "/private/tmp" })
                    if (string.Equals(norm, d, StringComparison.Ordinal)) return true;
                string tmp = Path.GetTempPath().TrimEnd('\\', '/');
                return string.Equals(norm, tmp, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static bool IsUnsafeDefaultStartupDirectory(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return true;
            try
            {
                string norm = Path.GetFullPath(dir).TrimEnd('\\', '/');
                if (string.IsNullOrEmpty(norm) || norm == "/" || norm == "\\")
                    return true;
                if (norm.IndexOf(".app/Contents", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                if (string.Equals(norm, "/Applications", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(norm, "/System", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(norm, "/Library", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(norm, "/Users", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(norm, "/usr", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(norm, "/bin", StringComparison.OrdinalIgnoreCase))
                    return true;
                string appBase = (AppContext.BaseDirectory ?? "").TrimEnd('\\', '/');
                if (!string.IsNullOrEmpty(appBase) && string.Equals(norm, appBase, StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.Combine(norm, "codeLess.sln")))
                    return true;
                if (IdePersistentSettings.IsInstallerProgramDirectory(norm))
                    return true;
            }
            catch
            {
                return true;
            }
            return false;
        }

        private bool closeConfirmed;
        private bool isApplicationQuitting;
        private DispatcherTimer hotExitBackupTimer;
        private readonly HashSet<EditorTabBuffer> pendingHotExitBackups = new HashSet<EditorTabBuffer>();
        private readonly Dictionary<string, DateTime> internalSaveTimestamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> internalSaveInFlightPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<EditorTabBuffer, TextBlock> tabTitleBlocks = new Dictionary<EditorTabBuffer, TextBlock>();
        private readonly List<string> lastConflictNotificationChoices = new List<string>();

        public bool IsHotExitTimerRunning => hotExitBackupTimer != null && hotExitBackupTimer.IsEnabled;
        public bool AreAllBackgroundTimersStopped =>
            !(debouncedUiSyncTimer?.IsEnabled ?? false) &&
            !(devToolsPoll?.IsEnabled ?? false) &&
            !(blameDebounce?.IsEnabled ?? false) &&
            !(markdownDebounce?.IsEnabled ?? false) &&
            !(blameHoverTimer?.IsEnabled ?? false) &&
            !(debugHoverTimer?.IsEnabled ?? false) &&
            !(fsChangeDebounceTimer?.IsEnabled ?? false) &&
            !(autoFetchTimer?.IsEnabled ?? false) &&
            !(statusMessageTimer?.IsEnabled ?? false) &&
            !(searchOnTypeTimer?.IsEnabled ?? false) &&
            !(taskProblemsDebounce?.IsEnabled ?? false) &&
            !(autoSaveTimer?.IsEnabled ?? false) &&
            !(hotExitBackupTimer?.IsEnabled ?? false);
        public IdePersistentSettings Settings => settings;
        public Func<EditorTabBuffer, ExternalConflictAction> ExternalConflictDecisionOverride { get; set; }
        public Func<EditorTabBuffer, ExternalConflictAction> SaveConflictDecisionOverride { get; set; }
        public Func<EditorTabBuffer, SaveFailureAction> SaveFailureDecisionOverride { get; set; }
        public Func<GitStatusEntry, bool> DiscardConfirmOverride { get; set; }
        public string SaveConflictSaveAsPath { get; set; }
        public string SaveFailureSaveAsPath { get; set; }
        public string LastConflictNotificationMessage { get; private set; } = "";
        public IReadOnlyList<string> LastConflictNotificationChoices => lastConflictNotificationChoices;

        internal void RecordConflictNotification(string message, IEnumerable<string> choices)
        {
            LastConflictNotificationMessage = message ?? "";
            lastConflictNotificationChoices.Clear();
            if (choices != null) lastConflictNotificationChoices.AddRange(choices);
        }

        public void CloseForApplicationExit()
        {
            isApplicationQuitting = true;
            Close();
        }

        public new void Close()
        {
            if (windowClosed) return;
            bool shouldHotExit = HotExitService.ShouldBackupWithoutPrompt(settings, isApplicationQuitting);
            if (shouldHotExit)
            {
                FlushPendingHotExitBackups();
                HotExitService.WriteWorkspaceBackups(workspaceRoot, openTabs);
                closeConfirmed = true;
            }
            if (!IsVisible && !windowClosed)
            {
                if (!closeConfirmed && !SuppressUnsavedPrompts && openTabs.Any(t => t.IsDirty))
                {
                    if (!ConfirmSaveOrDiscardDirtyTabs(openTabs, () => { closeConfirmed = true; Close(); }))
                        return;
                    closeConfirmed = true;
                }
                base.Close();
                if (!windowClosed) OnClosed(EventArgs.Empty);
                return;
            }
            base.Close();
            if (!windowClosed && (closeConfirmed || SuppressUnsavedPrompts || !openTabs.Any(UntitledFileDefaults.NeedsSavePrompt)))
            {
                OnClosed(EventArgs.Empty);
            }
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            if (HotExitService.ShouldBackupWithoutPrompt(settings, isApplicationQuitting))
            {
                FlushPendingHotExitBackups();
                HotExitService.WriteWorkspaceBackups(workspaceRoot, openTabs);
                closeConfirmed = true;
            }
            // VS Code parity: quitting (Cmd+Q / red close button / Alt+F4) with modified files asks to save first when hotExit is off (or window close when hotExit is onExit).
            if (!closeConfirmed && !SuppressUnsavedPrompts && openTabs.Any(t => t.IsDirty))
            {
                if (!ConfirmSaveOrDiscardDirtyTabs(openTabs, () => { closeConfirmed = true; Close(); }))
                {
                    e.Cancel = true; // modal shown (or cancelled); the continuation closes after Save / Don't Save
                    return;
                }
                closeConfirmed = true;
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            if (windowClosed)
            {
                base.OnClosed(e);
                return;
            }
            windowClosed = true; // late background results (analysis) must not touch this window any more
            codeLess.Studio.IdeSettingsWatcher.OnSettingsFileChanged -= OnSettingsFileChanged;
            codeLess.Studio.IdePersistentSettings.OnSettingsSavedInProcess -= OnSettingsFileChanged;
            PythonInterpreterService.Changed -= OnPythonInterpretersChanged;
            TaskProblemStore.Changed -= OnTaskProblemsChanged;
            if (sharedUpdates != null) sharedUpdates.Changed -= OnUpdatesChangedAnyThread;
            NetworkLedger.OfflineModeChanged -= OnNetworkOfflineModeChanged;
            NetworkLedger.EntryAdded -= OnNetworkEntryAdded;
            NetworkLedger.Cleared -= OnNetworkLedgerCleared;
            try { networkActivityWindow?.Close(); } catch { }
            networkActivityWindow = null;

            SaveWorkspaceSession();
            foreach (var tab in openTabs.ToList())
            {
                if (tab?.OnClosed != null)
                {
                    var cb = tab.OnClosed;
                    tab.OnClosed = null;
                    try { cb(); } catch { }
                }
                ReleaseClosedTabReferences(tab);
            }
            openTabs.Clear();
            openTabsSnapshot = Array.Empty<EditorTabBuffer>();
            editorMru.Clear();
            closedTabStates.Clear();
            activeTab = null;

            App.WindowManager?.UnregisterWindow(this);
            StopWorkspaceWatcher();
            if (workspaceSettingsTimer != null) { workspaceSettingsTimer.Dispose(); workspaceSettingsTimer = null; }
            if (userSettingsTimer != null) { userSettingsTimer.Dispose(); userSettingsTimer = null; }
            if (workspaceSettingsWatcher != null) { workspaceSettingsWatcher.Dispose(); workspaceSettingsWatcher = null; }
            if (userSettingsWatcher != null) { userSettingsWatcher.Dispose(); userSettingsWatcher = null; }
            if (keybindingsWatcher != null) { keybindingsWatcher.Dispose(); keybindingsWatcher = null; }
            ShutdownLanguageServers();
            try { workspaceLoadCts?.Cancel(); } catch { }
            try { workspaceSearchCts?.Cancel(); } catch { }
            try { gitOpCts?.Cancel(); } catch { }

            debouncedUiSyncTimer?.Stop();
            devToolsPoll?.Stop();
            blameDebounce?.Stop();
            markdownDebounce?.Stop();
            blameHoverTimer?.Stop();
            debugHoverTimer?.Stop();
            fsChangeDebounceTimer?.Stop();
            autoFetchTimer?.Stop();
            statusMessageTimer?.Stop();
            searchOnTypeTimer?.Stop();
            taskProblemsDebounce?.Stop();
            autoSaveTimer?.Stop();
            hotExitBackupTimer?.Stop();
            pendingHotExitBackups.Clear();
            internalSaveTimestamps.Clear();
            internalSaveInFlightPaths.Clear();
            tabTitleBlocks.Clear();
            lastConflictNotificationChoices.Clear();
            chatAtMentionSuggestions.Clear();
            if (chatAtMentionListBox != null) chatAtMentionListBox.ItemsSource = null;
            ExternalConflictDecisionOverride = null;
            SaveConflictDecisionOverride = null;
            SaveFailureDecisionOverride = null;
            DiscardConfirmOverride = null;
            UnsavedPromptOverride = null;
            updatePeriodicTimer?.Stop();
            sidebarProgressBar?.StopProgress();
            chatProgressBar?.StopProgress();
            PrimaryEditor?.HideBinaryPlaceholder();
            SplitEditor?.HideBinaryPlaceholder();
            PrimaryEditor?.Canvas?.StopAllTimersAndCaches();
            SplitEditor?.Canvas?.StopAllTimersAndCaches();
            auxPane?.CloseAll();

            agentTrustClosed = true;
            if (agentTrust != null)
            {
                try { agentTrust.CancelRun(); } catch { }
                SubscribeStore(null);
            }
            if (debugController != null)
            {
                try { debugController.Session?.Dispose(); } catch { }
            }
            DebugKeysSkipShell = false;
            foreach (var rt in runningTasks.ToList()) { try { rt.Exec.Terminate?.Invoke(); } catch { } }
            runningTasks.Clear();

            foreach (var ts in terminalSessions.ToList())
            {
                try { ts.Control?.StopShell(notifyExit: false); } catch { }
            }
            terminalSessions.Clear();
            activeTerminalSession = null;
            secondarySplitTerminalSession = null;
            workspaceFiles.Clear();
            indexCandidateFiles = null;
            aiEngine?.DisposeMcpServers();
            aiEngine?.ClearWorkspaceIndex();
            tabDirtyDots.Clear();
            tabCloseButtons.Clear();
            DismissActiveNotificationToast();
            foreach (var n in NotificationsHistory) { if (n != null) n.OnAction = null; }
            NotificationsHistory.Clear();
            SuppressedNotificationIds.Clear();
            explorerClipboardPath = "";
            ExplorerTree?.ProblemCountByFullPath?.Clear();
            ExplorerTree?.GitStatusByFullPath?.Clear();
            ExplorerTree?.ModifiedFolderPaths?.Clear();
            ExplorerTree?.Nodes?.Clear();
            CommandPalette?.Close();
            CommandPalette?.RecentCommandTitles?.Clear();
            if (CommandPalette != null)
            {
                CommandPalette.AllEntries?.Clear();
                CommandPalette.FilteredEntries?.Clear();
                CommandPalette.FileEntriesProvider = null;
                CommandPalette.CommandEntriesProvider = null;
                CommandPalette.EditorSymbolEntriesProvider = null;
                CommandPalette.WorkspaceSymbolEntriesProvider = null;
                CommandPalette.QuickOpenFileSearch = null;
                CommandPalette.CustomModeHint = null;
                if (CommandPalette.ResultsListBox != null) CommandPalette.ResultsListBox.ItemsSource = null;
            }
            savedSymbolPreviewState = (null, 0, 0, 0);
            navHistory.Clear();
            closedTabHistory.Clear();
            workspaceIgnoreRules = null;
            quickOpenIndex = null;
            focusedEditorBufferForAutoSave = null;
            pendingDebouncedBuffer = null;
            lastRenderedTabRef = null;
            lastPolledBuffer = null;
            httpDocBuffer = null;
            pendingMarkdownBuffer = null;
            lastDebugDecoratedTab = null;
            hunkPopupBuffer = null;
            PrimaryEditor?.ReleaseBufferReferences(null);
            SplitEditor?.ReleaseBufferReferences(null);
            tabStripStack?.Children.Clear();
            openEditorsStack?.Children.Clear();
            contextPillsWrap?.Children.Clear();
            if (outlineListBox != null) outlineListBox.ItemsSource = null;
            if (problemsListBox != null) problemsListBox.ItemsSource = null;
            try { NativeMenu.SetMenu(this, null); } catch { }
            try { FocusManager?.ClearFocus(); } catch { }
            base.OnClosed(e);
            Content = null;
            ProcessMemoryTrimmer.NotifyLargeFree();
        }

        private static WindowIcon s_sharedWindowIcon;
        private static bool s_sharedWindowIconProbed;

        private void TryLoadWindowIcon()
        {
            try
            {
                if (!s_sharedWindowIconProbed)
                {
                    s_sharedWindowIconProbed = true;
                    string[] candidates = new[]
                    {
                        Path.Combine(AppContext.BaseDirectory, "assets", "savatarr_bolt.png"),
                        Path.Combine(AppContext.BaseDirectory, "..", "Resources", "assets", "savatarr_bolt.png"),
                        Path.Combine(Environment.CurrentDirectory, "assets", "savatarr_bolt.png"),
                        Path.Combine(Environment.CurrentDirectory, "codeLess", "assets", "savatarr_bolt.png"),
                        Path.Combine(AppContext.BaseDirectory, "assets", "savatarr_logo_source.png"),
                        Path.Combine(AppContext.BaseDirectory, "..", "Resources", "assets", "savatarr_logo_source.png"),
                        Path.Combine(Environment.CurrentDirectory, "assets", "savatarr_logo_source.png"),
                        Path.Combine(Environment.CurrentDirectory, "codeLess", "assets", "savatarr_logo_source.png")
                    };
                    string iconPath = candidates.FirstOrDefault(File.Exists);
                    if (!string.IsNullOrEmpty(iconPath))
                    {
                        s_sharedWindowIcon = new WindowIcon(iconPath);
                    }
                }
                if (s_sharedWindowIcon != null)
                {
                    Icon = s_sharedWindowIcon;
                }
            }
            catch { }
        }

        private void BuildWorkbenchLayout()
        {
            var rootOverlayGrid = new Grid();

            var mainShellGrid = new Grid
            {
                RowDefinitions = new RowDefinitions("34,*," + UiTokens.StatusBarHeight)
            };

            // Row 0: Custom VS Code Title & Menu Bar
            topMenuBarBorder = BuildTopTitleAndMenuBar();
            Grid.SetRow(topMenuBarBorder, 0);
            mainShellGrid.Children.Add(topMenuBarBorder);

            // Row 1: Workbench Center (Activity Bar | Sidebar | Splitter | Center Editor+Bottom Dock | Splitter | Right Chat Dock)
            workbenchCenterGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("48,260,4,*,4,385")
            };

            activityBarBorder = BuildActivityBar();
            Grid.SetColumn(activityBarBorder, 0);
            workbenchCenterGrid.Children.Add(activityBarBorder);

            sidebarBorder = BuildPrimarySidebar();
            Grid.SetColumn(sidebarBorder, 1);
            workbenchCenterGrid.Children.Add(sidebarBorder);

            var leftSplitter = new GridSplitter
            {
                Width = 4,
                Background = Brushes.Transparent,
                ResizeDirection = GridResizeDirection.Columns
            };
            Grid.SetColumn(leftSplitter, 2);
            workbenchCenterGrid.Children.Add(leftSplitter);

            var centerVerticalGrid = BuildCenterEditorAndBottomPanel();
            Grid.SetColumn(centerVerticalGrid, 3);
            workbenchCenterGrid.Children.Add(centerVerticalGrid);

            var rightSplitter = new GridSplitter
            {
                Width = 4,
                Background = Brushes.Transparent,
                ResizeDirection = GridResizeDirection.Columns
            };
            Grid.SetColumn(rightSplitter, 4);
            workbenchCenterGrid.Children.Add(rightSplitter);

            rightChatDockBorder = BuildRightChatDock();
            Grid.SetColumn(rightChatDockBorder, 5);
            workbenchCenterGrid.Children.Add(rightChatDockBorder);

            Grid.SetRow(workbenchCenterGrid, 1);
            mainShellGrid.Children.Add(workbenchCenterGrid);

            // Row 2: Status Bar
            statusBarBorder = BuildStatusBar();
            Grid.SetRow(statusBarBorder, 2);
            mainShellGrid.Children.Add(statusBarBorder);

            rootOverlayGrid.Children.Add(mainShellGrid);

            // Floating Command Palette Overlay
            CommandPalette = new AvaloniaCommandPaletteOverlay();
            CommandPalette.FileEntriesProvider = BuildQuickOpenFileEntries;
            CommandPalette.CommandEntriesProvider = BuildAllPaletteCommands;
            CommandPalette.EditorSymbolEntriesProvider = BuildEditorSymbolPaletteEntries;
            CommandPalette.WorkspaceSymbolEntriesProvider = BuildWorkspaceSymbolPaletteEntries;
            CommandPalette.ThemePreviewRequested += previewId =>
            {
                var t = StudioTheme.GetById(previewId);
                if (t != null) ApplyTheme(t, persistSetting: false);
            };
            CommandPalette.SymbolPreviewCaptureRequested += () =>
            {
                if (activeTab != null)
                    savedSymbolPreviewState = (activeTab, activeTab.CursorLine, activeTab.CursorCol, activeTab.ScrollTopLine);
                else
                    savedSymbolPreviewState = (null, 0, 0, 0);
            };
            CommandPalette.SymbolLinePreviewRequested += lineNum =>
            {
                if (activeTab != null && lineNum >= 1)
                {
                    bool prev = suppressNavRecord;
                    suppressNavRecord = true;
                    try { PrimaryEditor.GoToLine(lineNum); }
                    finally { suppressNavRecord = prev; }
                }
            };
            CommandPalette.SymbolPreviewRestoreRequested += () =>
            {
                if (savedSymbolPreviewState.Tab != null && ReferenceEquals(activeTab, savedSymbolPreviewState.Tab) && activeTab.Lines != null && activeTab.Lines.Count > 0)
                {
                    activeTab.CursorLine = Math.Max(0, Math.Min(activeTab.Lines.Count - 1, savedSymbolPreviewState.Line));
                    activeTab.CursorCol = Math.Max(0, savedSymbolPreviewState.Col);
                    activeTab.ScrollTopLine = Math.Max(0, savedSymbolPreviewState.ScrollTop);
                    PrimaryEditor.NotifyCaretMoved();
                    PrimaryEditor.Canvas.InvalidateVisual();
                }
            };
            CommandPalette.GoToLineRequested += lineNum => JumpToLineAndColumnWithHistory(lineNum, 1);
            CommandPalette.GoToLineAndColumnRequested += (lineNum, colNum) => JumpToLineAndColumnWithHistory(lineNum, colNum);
            CommandPalette.FileOpenRequested += (path, line, col) => OpenFileAtLocation(path, line, Math.Max(1, col), 0, preview: false, focusEditor: true);
            CommandPalette.FileOpenToSideRequested += (path, line, col) =>
            {
                var tab = OpenFileAtLocation(path, line, Math.Max(1, col), 0, preview: false, focusEditor: true);
                if (!isEditorSplit) ToggleSplitEditor();
                if (tab != null && SplitEditor != null) SplitEditor.LoadBuffer(tab);
            };
            CommandPalette.Closed += () => PrimaryEditor.Canvas.Focus();
            rootOverlayGrid.Children.Add(CommandPalette);

            // Modal Dialog Host
            ModalHost = new AvaloniaModalDialogHost();
            ModalHost.Closed += () => PrimaryEditor.Canvas.Focus();
            rootOverlayGrid.Children.Add(ModalHost);

            Content = rootOverlayGrid;
        }

        private Border BuildTopTitleAndMenuBar()
        {
            var barGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto")
            };

            // Left lightning logo
            var logoHost = new Border
            {
                Padding = new Thickness(10, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new VectorIconControl
                {
                    IconName = "logo",
                    IconColor = Color.FromRgb(59, 130, 246),
                    Width = 18,
                    Height = 18
                }
            };
            Grid.SetColumn(logoHost, 0);
            barGrid.Children.Add(logoHost);

            // VS Code Top Menu Bar (File / Edit / Selection / View / Go / Run / Terminal / Help)
            mainTopMenu = BuildTopMenuControl();
            Grid.SetColumn(mainTopMenu, 1);
            barGrid.Children.Add(mainTopMenu);

            // Centered Command Center Search Bar
            var cmdInner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            cmdInner.Children.Add(new VectorIconControl
            {
                IconName = "search",
                Width = 14,
                Height = 14,
                FollowForeground = true,
                VerticalAlignment = VerticalAlignment.Center
            });
            commandCenterText = new TextBlock
            {
                Text = "codeLess",
                FontSize = UiTokens.FontSmall,
                VerticalAlignment = VerticalAlignment.Center
            };
            cmdInner.Children.Add(commandCenterText);

            commandCenterBtn = new Button
            {
                Content = cmdInner,
                MinWidth = 340,
                MaxWidth = 520,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(14, 0),
                CornerRadius = new CornerRadius(UiTokens.PopupRadius)
            };
            commandCenterBtn.Click += (s, e) => OpenQuickOpen();
            Grid.SetColumn(commandCenterBtn, 2);
            barGrid.Children.Add(commandCenterBtn);

            // Right Layout Toggles
            var rightIcons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            Button MakeLayoutBtn(string iconName, string tip, Action onClick)
            {
                var b = WorkbenchStyles.IconButton(iconName, tip, onClick, currentTheme, 26, 16);
                sidebarHeaderIconButtons.Add(b);
                return b;
            }

            rightIcons.Children.Add(MakeLayoutBtn("layout-left", "Toggle Primary Side Bar (Ctrl+B)", TogglePrimarySidebar));
            rightIcons.Children.Add(MakeLayoutBtn("layout-bottom", "Toggle Panel (Ctrl+J)", ToggleBottomPanel));
            rightIcons.Children.Add(MakeLayoutBtn("layout-right", "Toggle Secondary Side Bar / AI Chat (Ctrl+Alt+I)", ToggleRightChatDock));

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                Button MakeWinCaptionBtn(string icon, string tip, Action onClick)
                {
                    var b = WorkbenchStyles.IconButton(icon, tip, onClick, currentTheme, 34, 14);
                    b.Height = 30;
                    b.CornerRadius = new CornerRadius(0);
                    sidebarHeaderIconButtons.Add(b);
                    return b;
                }

                rightIcons.Children.Add(new Border { Width = 8 });
                rightIcons.Children.Add(MakeWinCaptionBtn("min", "Minimize", () => WindowState = WindowState.Minimized));
                rightIcons.Children.Add(MakeWinCaptionBtn("max", "Maximize / Restore", () =>
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized));
                rightIcons.Children.Add(MakeWinCaptionBtn("close", "Close (Alt+F4)", Close));
            }

            Grid.SetColumn(rightIcons, 3);
            barGrid.Children.Add(rightIcons);

            return new Border
            {
                Height = 34,
                Child = barGrid,
                BorderThickness = new Thickness(0, 0, 0, 1)
            };
        }

        /// <summary>In-window menu bar (Windows / Linux; hidden on the live macOS desktop): the shared VS Code menu model.</summary>
        private Menu BuildTopMenuControl()
        {
            return BuildModelTopMenu(false);
        }

        private void BuildNativeMacMenu()
        {
            try
            {
                var rootMenu = new NativeMenu();
                bool isLiveMacDesktop = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
                                        Application.Current?.ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                // app menu (About, Check for Updates, Settings ▸, Hide / Hide Others / Show All, Quit), File ... Window, Help
                BuildModelNativeMenu(rootMenu, includeAppMenu: !isLiveMacDesktop);
                if (isLiveMacDesktop && mainTopMenu != null)
                {
                    // On macOS desktop, menus live in the native top system menu bar; hide redundant in-window menu strip
                    mainTopMenu.IsVisible = false;
                }
                NativeMenu.SetMenu(this, rootMenu);
            }
            catch { }
        }
        private Border BuildActivityBar()
        {
            var outerGrid = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto")
            };

            var topStack = new StackPanel
            {
                Spacing = 0,
                Margin = new Thickness(0, 0, 0, 0)
            };

            var bottomStack = new StackPanel
            {
                Spacing = 0,
                Margin = new Thickness(0, 0, 0, 4)
            };

            Button AddActivityIcon(StackPanel host, string id, string iconName, string tooltip, Action customAction = null)
            {
                // VS Code activity bar item: 48x48 cell, 24 px glyph, 2 px full-height accent bar when active,
                // no hover fill (the glyph brightens instead).
                var activeBar = new Border
                {
                    Width = 2,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    IsVisible = false
                };
                var iconCtrl = new VectorIconControl
                {
                    IconName = iconName,
                    Width = UiTokens.ActivityIconSize,
                    Height = UiTokens.ActivityIconSize,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var cellGrid = new Grid { Width = UiTokens.ActivityBarWidth - 1, Height = UiTokens.ActivityBarWidth };
                cellGrid.Children.Add(activeBar);
                cellGrid.Children.Add(iconCtrl);

                var btn = new Button
                {
                    Content = cellGrid,
                    Width = UiTokens.ActivityBarWidth,
                    Height = UiTokens.ActivityBarWidth,
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0)
                };
                btn.Classes.Add("paneltab");
                btn.PointerEntered += (s, e) => { iconCtrl.IconColor = AvaloniaColorHelper.ToAvColor(currentTheme.TextPrimary); iconCtrl.InvalidateVisual(); };
                btn.PointerExited += (s, e) => UpdateActivityBarSelectionVisuals();
                ToolTip.SetTip(btn, AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform(tooltip));
                btn.Click += (s, e) =>
                {
                    if (customAction != null)
                        customAction();
                    else
                        SwitchSidebarView(id);
                };

                activityBarButtons[id] = (btn, iconCtrl, activeBar);
                host.Children.Add(btn);
                return btn;
            }

            AddActivityIcon(topStack, "explorer", "explorer", "Explorer (Ctrl+Shift+E)");
            AddActivityIcon(topStack, "search", "search", "Search Across Files (Ctrl+Shift+F)");
            AddActivityIcon(topStack, "git", "git", "Source Control (Ctrl+Shift+G)");
            AddActivityIcon(topStack, "run", "run", "Run and Debug (Ctrl+Shift+D)");
            AddActivityIcon(topStack, "extensions", "extensions", "Extensions (Ctrl+Shift+X)");
            AddActivityIcon(topStack, "harness", "harness", "AI Harness & BYOK Configuration");

            AddActivityIcon(bottomStack, "account", "account", "Accounts & BYOK Providers", ShowRymiqAccountPanel);
            Button gearBtn = null;
            gearBtn = AddActivityIcon(bottomStack, "settings", "gear", "Manage / Settings (Ctrl+,)", () => OpenGearSettingsMenu(gearBtn));

            Grid.SetRow(topStack, 0);
            outerGrid.Children.Add(topStack);
            Grid.SetRow(bottomStack, 1);
            outerGrid.Children.Add(bottomStack);

            return new Border
            {
                Width = 48,
                Child = outerGrid,
                BorderThickness = new Thickness(0, 0, 1, 0)
            };
        }

        private void OpenGearSettingsMenu(Control anchor)
        {
            string Sc(string k) => AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform(k);
            var menu = new ContextMenu
            {
                ItemsSource = new object[]
                {
                    MakeCtxItem($"Command Palette...   ({Sc("Ctrl+Shift+P")})", () => OpenCommandPalette(">")),
                    new Separator(),
                    MakeCtxItem($"Settings   ({Sc("Ctrl+,")})", ShowSettingsModal),
                    MakeCtxItem($"Keyboard Shortcuts   ({Sc("Ctrl+K Ctrl+S")})", ShowKeyboardShortcutsModal),
                    MakeCtxItem($"Color Theme   ({Sc("Ctrl+K Ctrl+T")})", OpenThemePickerPalette),
                    new Separator(),
                    MakeCtxItem("BYOK AI Providers & Keys...", ShowByokAndHarnessModal),
                    new Separator(),
                    MakeUpdateGearItem(), // VS Code: Check for Updates... / Restart to Update in the Manage menu
                    MakeCtxItem("About codeLess", ShowAboutModal)
                }
            };
            menu.Open(anchor);
        }

        private static MenuItem MakeCtxItem(string header, Action onClick)
        {
            var mi = new MenuItem { Header = new LiteralTextBlock(header) };
            if (onClick != null)
                mi.Click += (s, e) => onClick();
            return mi;
        }
    }
}

namespace codeLess.AvaloniaApp
{
    public partial class MainWindow
    {
        private Border BuildPrimarySidebar()
        {
            var sidebarGrid = new Grid
            {
                RowDefinitions = new RowDefinitions(UiTokens.ViewHeaderHeight + ",2,*")
            };

            // Row 0: Sidebar Header + Action Icons
            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(20, 0, 8, 0)
            };
            sidebarHeaderTitle = new TextBlock
            {
                Text = "EXPLORER",
                FontSize = UiTokens.FontHeader,
                FontWeight = FontWeight.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            sidebarHeaderActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };

            Button MakeHeaderAction(string iconName, string tooltip, Action onClick)
            {
                var b = WorkbenchStyles.IconButton(iconName, tooltip, onClick, currentTheme);
                sidebarHeaderIconButtons.Add(b);
                return b;
            }

            sidebarHeaderActions.Children.Add(MakeHeaderAction("new-file", "New File...", PromptCreateNewFileInWorkspace));
            sidebarHeaderActions.Children.Add(MakeHeaderAction("new-folder", "New Folder...", PromptCreateNewFolderInWorkspace));
            sidebarHeaderActions.Children.Add(MakeHeaderAction("refresh", "Refresh Explorer", () => { if (!string.IsNullOrEmpty(workspaceRoot)) RefreshWorkspaceAfterFileOperation(); }));
            sidebarHeaderActions.Children.Add(MakeHeaderAction("collapse-all", "Collapse Folders in Explorer", () => ExplorerTree?.CollapseAllFolders()));

            headerGrid.Children.Add(sidebarHeaderTitle);
            Grid.SetColumn(sidebarHeaderActions, 1);
            headerGrid.Children.Add(sidebarHeaderActions);
            Grid.SetRow(headerGrid, 0);
            sidebarGrid.Children.Add(headerGrid);

            // Row 1: Indeterminate Progress Bar
            sidebarProgressBar = new AvaloniaIndeterminateBar();
            Grid.SetRow(sidebarProgressBar, 1);
            sidebarGrid.Children.Add(sidebarProgressBar);

            // Row 2: View Deck (Explorer, Search, SCM, Run, Extensions, Harness)
            var deckGrid = new Grid();
            explorerPanelView = BuildExplorerSidebarView();
            searchPanelView = BuildSearchSidebarView();
            scmPanelView = BuildScmSidebarView();
            runDebugPanelView = BuildDebugSidebarView();
            extensionsPanelView = BuildExtensionsSidebarView();
            harnessPanelView = BuildHarnessSidebarView();

            deckGrid.Children.Add(explorerPanelView);
            deckGrid.Children.Add(searchPanelView);
            deckGrid.Children.Add(scmPanelView);
            deckGrid.Children.Add(runDebugPanelView);
            deckGrid.Children.Add(extensionsPanelView);
            deckGrid.Children.Add(harnessPanelView);

            Grid.SetRow(deckGrid, 2);
            sidebarGrid.Children.Add(deckGrid);

            return new Border
            {
                Child = sidebarGrid,
                BorderThickness = new Thickness(0, 0, 1, 0)
            };
        }

        private Grid BuildExplorerSidebarView()
        {
            var grid = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto")
            };

            // Section 1: OPEN EDITORS
            openEditorsHeaderBtn = new Button
            {
                Content = new SectionHeaderLabel("▾ OPEN EDITORS"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 0),
                Height = UiTokens.SectionHeaderHeight,
                MinHeight = 0,
                CornerRadius = new CornerRadius(0),
                Background = Brushes.Transparent
            };
            openEditorsStack = new StackPanel { Spacing = 1, Margin = new Thickness(0, 0, 0, 4) };
            openEditorsHeaderBtn.Click += (s, e) =>
            {
                openEditorsStack.IsVisible = !openEditorsStack.IsVisible;
                openEditorsHeaderBtn.Content = new SectionHeaderLabel((openEditorsStack.IsVisible ? "▾ " : "▸ ") + $"OPEN EDITORS ({openTabs.Count})");
            };
            Grid.SetRow(openEditorsHeaderBtn, 0);
            grid.Children.Add(openEditorsHeaderBtn);
            Grid.SetRow(openEditorsStack, 1);
            grid.Children.Add(openEditorsStack);

            // Section 2: WORKSPACE FOLDER HEADER
            workspaceFolderHeaderBtn = new Button
            {
                Content = new SectionHeaderLabel("▾ WORKSPACE"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 0),
                Height = UiTokens.SectionHeaderHeight,
                MinHeight = 0,
                CornerRadius = new CornerRadius(0),
                Background = Brushes.Transparent
            };
            Grid.SetRow(workspaceFolderHeaderBtn, 2);
            grid.Children.Add(workspaceFolderHeaderBtn);

            // Section 3: AvaloniaExplorerTree (22px rows, chevrons, file-type icons, indent guides, context menu)
            ExplorerTree = new AvaloniaExplorerTree();
            ExplorerTree.BeforeExpand += EnsureDirectoryNodePopulated;
            ExplorerTree.NodeActivated += (node, isDouble) =>
            {
                if (node != null && !node.IsDirectory && File.Exists(node.Tag))
                {
                    OpenFileInTab(node.Tag, preview: !isDouble);
                }
            };
            ExplorerTree.NodeContextMenuRequested += OpenExplorerNodeContextMenu;
            ExplorerTree.RenameRequested += PromptRenameExplorerNode;
            ExplorerTree.DeleteRequested += DeleteExplorerNodeToTrash;
            ExplorerTree.CopyRequested += CopyExplorerNode;
            ExplorerTree.CutRequested += CutExplorerNode;
            ExplorerTree.PasteRequested += node => PasteExplorerNode(node);
            ExplorerTree.RevealRequested += node => { if (node != null && !string.IsNullOrEmpty(node.Tag)) RevealInOsFileManager(node.Tag); };
            ExplorerTree.NodeMoveRequested += MoveExplorerNodeToDirectory;
            Grid.SetRow(ExplorerTree, 3);
            grid.Children.Add(ExplorerTree);

            // Section 4: OUTLINE (Bottom collapsible symbol list)
            outlineHeaderBtn = new Button
            {
                Content = new SectionHeaderLabel("▸ OUTLINE"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 0),
                Height = UiTokens.SectionHeaderHeight,
                MinHeight = 0,
                CornerRadius = new CornerRadius(0),
                Background = Brushes.Transparent
            };
            outlineListBox = new ListBox
            {
                Height = 125,
                IsVisible = false,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            outlineHeaderBtn.Click += (s, e) =>
            {
                outlineListBox.IsVisible = !outlineListBox.IsVisible;
                outlineHeaderBtn.Content = new SectionHeaderLabel((outlineListBox.IsVisible ? "▾ " : "▸ ") + "OUTLINE");
            };
            outlineListBox.SelectionChanged += (s, e) =>
            {
                int idx = outlineListBox.SelectedIndex;
                if (activeTab?.Symbols != null && idx >= 0 && idx < activeTab.Symbols.Count)
                {
                    JumpToLineAndColumnWithHistory(activeTab.Symbols[idx].LineNumber, 1);
                }
            };
            Grid.SetRow(outlineHeaderBtn, 4);
            grid.Children.Add(outlineHeaderBtn);
            Grid.SetRow(outlineListBox, 5);
            grid.Children.Add(outlineListBox);

            return grid;
        }

        private Grid BuildScmSidebarView()
        {
            var grid = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Margin = new Thickness(8, 6),
                IsVisible = false
            };

            var topStack = new StackPanel { Spacing = 6 };
            scmBranchBanner = new TextBlock { Text = "Branch: main", FontSize = UiTokens.FontSmall, FontWeight = FontWeight.Normal, Margin = new Thickness(2, 0, 0, 0) };
            scmCommitInput = new TextBox
            {
                Watermark = "Message (Ctrl+Enter to commit on 'main')",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 54,
                FontSize = UiTokens.FontUi,
                Padding = new Thickness(8, 5)
            };

            var btnRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
            var commitBtn = new Button
            {
                Content = new IconLabel("check", "Commit", 14, UiTokens.FontUi) { HorizontalAlignment = HorizontalAlignment.Center },
                FontSize = UiTokens.FontUi,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(8, 3),
                MinHeight = UiTokens.ControlHeight
            };
            commitBtn.Classes.Add("primary");
            scmCommitButton = commitBtn;
            var stageAllBtn = WorkbenchStyles.IconButton("plus", "Stage All Changes", null, currentTheme, 26, 15);
            stageAllBtn.Margin = new Thickness(4, 0, 0, 0);
            var unstageAllBtn = WorkbenchStyles.IconButton("minus", "Unstage All Changes", null, currentTheme, 26, 15);
            unstageAllBtn.Margin = new Thickness(2, 0, 0, 0);
            sidebarHeaderIconButtons.Add(stageAllBtn);
            sidebarHeaderIconButtons.Add(unstageAllBtn);
            var refreshGitBtn = WorkbenchStyles.IconButton("refresh", "Refresh", null, currentTheme, 26, 15);
            refreshGitBtn.Margin = new Thickness(4, 0, 0, 0);

            commitBtn.Click += (s, e) => ExecuteGitCommit();
            stageAllBtn.Click += (s, e) => ExecuteGitStageAll();
            unstageAllBtn.Click += (s, e) => ExecuteGitUnstageAll();
            refreshGitBtn.Click += (s, e) => RefreshGitStatus();

            btnRow.Children.Add(commitBtn);
            Grid.SetColumn(stageAllBtn, 1); btnRow.Children.Add(stageAllBtn);
            Grid.SetColumn(unstageAllBtn, 2); btnRow.Children.Add(unstageAllBtn);
            Grid.SetColumn(refreshGitBtn, 3); btnRow.Children.Add(refreshGitBtn);

            topStack.Children.Add(scmBranchBanner);
            topStack.Children.Add(scmCommitInput);
            topStack.Children.Add(btnRow);
            Grid.SetRow(topStack, 0);
            grid.Children.Add(topStack);

            var listsStack = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
            scmStagedHeader = new TextBlock { Text = "▾ STAGED CHANGES (0)", FontSize = UiTokens.FontHeader, FontWeight = FontWeight.SemiBold, Margin = new Thickness(2, 0, 0, 0) };
            scmStagedListStack = new StackPanel { Spacing = 2 };
            scmChangesHeader = new TextBlock { Text = "▾ CHANGES (0)", FontSize = UiTokens.FontHeader, FontWeight = FontWeight.SemiBold, Margin = new Thickness(2, 6, 0, 0) };
            scmChangesListStack = new StackPanel { Spacing = 2 };

            listsStack.Children.Add(scmStagedHeader);
            listsStack.Children.Add(scmStagedListStack);
            listsStack.Children.Add(scmChangesHeader);
            listsStack.Children.Add(scmChangesListStack);

            var scmScroll = new ScrollViewer { Content = listsStack };
            Grid.SetRow(scmScroll, 1);
            grid.Children.Add(scmScroll);
            return grid;
        }

        private Grid BuildExtensionsSidebarView() => BuildExtensionsSidebarViewReal(); // MainWindow.Extensions.cs

        private Grid BuildHarnessSidebarView()
        {
            var grid = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Margin = new Thickness(10, 8),
                IsVisible = false
            };

            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(new TextBlock { Text = "SYSTEM PROMPT & HARNESS RULES", FontSize = 10.5, FontWeight = FontWeight.Bold });
            harnessSystemPromptInput = new TextBox
            {
                Text = "You are the codeLess Principal Engineering Agent. Produce clean, verified code diffs.",
                AcceptsReturn = true,
                Height = 90,
                FontSize = 11.5
            };
            stack.Children.Add(harnessSystemPromptInput);

            stack.Children.Add(new TextBlock { Text = "AUTO-VERIFICATION SHELL COMMAND", FontSize = 10.5, FontWeight = FontWeight.Bold });
            harnessVerifyCmdInput = new TextBox
            {
                Text = "dotnet build --nologo",
                FontSize = 11.5
            };
            stack.Children.Add(harnessVerifyCmdInput);

            var openByokBtn = new Button
            {
                Content = "⋯ Configure BYOK Providers & API Keys...",
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6)
            };
            openByokBtn.Click += (s, e) => ShowByokAndHarnessModal();
            stack.Children.Add(openByokBtn);

            Grid.SetRow(stack, 0);
            grid.Children.Add(stack);
            return grid;
        }

        private Grid BuildCenterEditorAndBottomPanel()
        {
            var centerGrid = new Grid
            {
                RowDefinitions = new RowDefinitions("35,*,4,225")
            };

            // Row 0: Tab Strip + Right Actions (Split Editor Right)
            var tabBarGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto")
            };
            tabStripStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 0
            };
            var tabScroll = new ScrollViewer
            {
                Content = tabStripStack,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            };
            Grid.SetColumn(tabScroll, 0);
            tabBarGrid.Children.Add(tabScroll);

            var tabRightActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Margin = new Thickness(4, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var splitBtn = WorkbenchStyles.IconButton("split-right", AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform("Split Editor Right (Ctrl+\\)"), ToggleSplitEditor, currentTheme);
            sidebarHeaderIconButtons.Add(splitBtn);
            tabRightActions.Children.Add(splitBtn);
            Grid.SetColumn(tabRightActions, 1);
            tabBarGrid.Children.Add(tabRightActions);
            // 1 px divider under the tab row; inactive tabs repeat it, the active tab covers it so it merges into
            // the editor (VS Code).
            tabStripBottomLine = new Border { Height = UiTokens.DividerWidth, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
            Grid.SetColumnSpan(tabStripBottomLine, 2);
            tabBarGrid.Children.Insert(0, tabStripBottomLine);

            tabStripBorder = new Border
            {
                Height = UiTokens.TabHeight,
                Child = tabBarGrid,
                BorderThickness = new Thickness(0)
            };
            Grid.SetRow(tabStripBorder, 0);
            centerGrid.Children.Add(tabStripBorder);

            // Row 1: Editor Split Grid (Primary Editor | Secondary Split Editor)
            editorSplitGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,0")
            };

            PrimaryEditor = new AvaloniaEditorControl();
            PrimaryEditor.BufferModified += OnEditorBufferModified;
            PrimaryEditor.CaretMoved += buf => UpdateStatusBar();
            PrimaryEditor.InlineAiEditRequested += ExecuteInlineAiEdit;
            PrimaryEditor.WelcomeActionRequested += HandleWelcomeAction;
            PrimaryEditor.OpenRecentWorkspaceRequested += dir => { if (Directory.Exists(dir)) LoadWorkspace(dir); };
            PrimaryEditor.EditorContextMenuRequested += OpenEditorContextMenu;
            PrimaryEditor.DiffAllDecisionRequested += (buf, accepted) => RefreshChangesetBanner();
            PrimaryEditor.LinkActivated += (buf, target, line) => FollowEditorLinkWithLsp(PrimaryEditor, buf, target, line);
            PrimaryEditor.NavigateHistoryRequested += dir => { if (dir < 0) NavigateBack(); else NavigateForward(); };
            Grid.SetColumn(PrimaryEditor, 0);
            editorSplitGrid.Children.Add(PrimaryEditor);

            SplitEditor = new AvaloniaEditorControl();
            SplitEditor.BufferModified += OnEditorBufferModified;
            SplitEditor.CaretMoved += buf => UpdateStatusBar();
            SplitEditor.LinkActivated += (buf, target, line) => FollowEditorLinkWithLsp(SplitEditor, buf, target, line);
            SplitEditor.NavigateHistoryRequested += dir => { if (dir < 0) NavigateBack(); else NavigateForward(); };
            splitEditorBorder = new Border
            {
                Child = SplitEditor,
                BorderThickness = new Thickness(1, 0, 0, 0),
                IsVisible = false
            };
            Grid.SetColumn(splitEditorBorder, 1);
            editorSplitGrid.Children.Add(splitEditorBorder);

            var editorWithTrustBanner = WrapWithRestrictedModeBanner(editorSplitGrid);
            Grid.SetRow(editorWithTrustBanner, 1);
            centerGrid.Children.Add(editorWithTrustBanner);

            // Row 2: Horizontal Splitter
            var btmSplitter = new GridSplitter
            {
                Height = 4,
                Background = Brushes.Transparent,
                ResizeDirection = GridResizeDirection.Rows
            };
            Grid.SetRow(btmSplitter, 2);
            centerGrid.Children.Add(btmSplitter);

            // Row 3: Bottom Panel (PROBLEMS / OUTPUT / TERMINAL)
            bottomPanelBorder = BuildBottomPanel();
            Grid.SetRow(bottomPanelBorder, 3);
            centerGrid.Children.Add(bottomPanelBorder);

            return centerGrid;
        }

        private Border BuildBottomPanel()
        {
            var grid = new Grid
            {
                RowDefinitions = new RowDefinitions(UiTokens.PanelHeaderHeight + ",*")
            };

            // Row 0: Panel Tab Header + Right Terminal Actions
            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(8, 0, 8, 0)
            };

            var tabsRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            Button MakePanelTab(string label, string id, bool visibleByDefault = true)
            {
                var b = new Button
                {
                    Content = label,
                    FontSize = UiTokens.FontHeader,
                    FontWeight = FontWeight.Normal,
                    Padding = new Thickness(0),
                    Margin = new Thickness(8, 0), // VS Code: the 1 px active underline spans the label only
                    MinHeight = 0,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Background = Brushes.Transparent,
                    CornerRadius = new CornerRadius(0),
                    BorderThickness = new Thickness(0, 0, 0, UiTokens.PanelTabIndicatorWidth),
                    IsVisible = visibleByDefault,
                    Focusable = false
                };
                b.Classes.Add("paneltab");
                b.Name = "PanelTab_" + id;
                b.Click += (s, e) => { SwitchBottomTab(id); FocusBottomTabContent(id); };
                return b;
            }

            // VS Code order: PROBLEMS, OUTPUT, DEBUG CONSOLE, TERMINAL (PORTS only when shown explicitly).
            btmProblemsTabBtn = MakePanelTab("PROBLEMS (0)", "problems");
            btmOutputTabBtn = MakePanelTab("OUTPUT", "output");
            btmDebugConsoleTabBtn = MakePanelTab("DEBUG CONSOLE", "debug");
            btmTerminalTabBtn = MakePanelTab("TERMINAL", "terminal");
            btmPortsTabBtn = MakePanelTab("PORTS", "ports", visibleByDefault: false);

            tabsRow.Children.Add(btmProblemsTabBtn);
            tabsRow.Children.Add(btmOutputTabBtn);
            tabsRow.Children.Add(btmDebugConsoleTabBtn);
            tabsRow.Children.Add(btmTerminalTabBtn);
            tabsRow.Children.Add(btmPortsTabBtn);
            headerGrid.Children.Add(tabsRow);

            // Right-side Terminal & Panel Actions
            terminalToolbarActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };

            string[] profiles = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? new[] { "zsh", "bash", "pwsh" }
                : (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? new[] { "pwsh", "powershell", "cmd", "bash" }
                    : new[] { "bash", "zsh", "sh", "pwsh" });
            shellProfileSelector = new ComboBox
            {
                ItemsSource = profiles,
                SelectedIndex = 0,
                Height = UiTokens.IconButtonSize,
                MinHeight = UiTokens.IconButtonSize,
                FontSize = UiTokens.FontSmall,
                Padding = new Thickness(6, 0, 0, 0),
                Margin = new Thickness(0, 0, 4, 0),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(shellProfileSelector, "Shell profile for new terminals");

            var newTermBtn = WorkbenchStyles.IconButton("plus", "New Terminal (Ctrl+Shift+`)", () =>
            {
                string prof = shellProfileSelector.SelectedItem?.ToString();
                RequestNewTerminal(prof);
            }, currentTheme);
            newTermBtn.Name = "NewTerminalBtn";
            var splitTermBtn = WorkbenchStyles.IconButton("split-right", "Split Terminal (Ctrl+Shift+5)", ToggleSplitTerminal, currentTheme);
            splitTermBtn.Name = "SplitTerminalBtn";
            var renameTermBtn = WorkbenchStyles.IconButton("pencil", "Rename Active Terminal Session...", PromptRenameActiveTerminalSession, currentTheme);
            renameTermBtn.Name = "RenameTerminalBtn";
            var killTermBtn = WorkbenchStyles.IconButton("trash", "Kill Active Terminal Session", () => { if (activeTerminalSession != null) KillTerminalSession(activeTerminalSession); }, currentTheme);
            killTermBtn.Name = "KillTerminalBtn";
            var clearPanelBtn = WorkbenchStyles.IconButton("clear-all", "Clear", ClearActiveBottomTabContent, currentTheme);
            clearPanelBtn.Name = "ClearPanelBtn";
            clearPanelBtn.IsVisible = false;
            var maxPanelBtn = WorkbenchStyles.IconButton("chevron-up", "Maximize Panel Size", ToggleMaximizeBottomPanel, currentTheme);
            var closePanelBtn = WorkbenchStyles.IconButton("close", "Close Panel (Ctrl+J)", ToggleBottomPanel, currentTheme);
            panelToolbarIconButtons = new[] { newTermBtn, splitTermBtn, renameTermBtn, killTermBtn, maxPanelBtn, closePanelBtn, clearPanelBtn };
            terminalOnlyPanelButtons = new[] { newTermBtn, splitTermBtn, renameTermBtn, killTermBtn };
            panelClearButton = clearPanelBtn;

            outputChannelCombo = new ComboBox
            {
                ItemsSource = new[] { "codeLess Workbench", "AI Harness Engine", "Git Source Control", "Extension Host" },
                SelectedIndex = 0,
                Height = UiTokens.IconButtonSize,
                MinHeight = UiTokens.IconButtonSize,
                FontSize = UiTokens.FontSmall,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };

            terminalToolbarActions.Children.Add(outputChannelCombo);
            terminalToolbarActions.Children.Add(shellProfileSelector);
            terminalToolbarActions.Children.Add(newTermBtn);
            terminalToolbarActions.Children.Add(splitTermBtn);
            terminalToolbarActions.Children.Add(renameTermBtn);
            terminalToolbarActions.Children.Add(killTermBtn);
            terminalToolbarActions.Children.Add(clearPanelBtn);
            terminalToolbarActions.Children.Add(maxPanelBtn);
            terminalToolbarActions.Children.Add(closePanelBtn);

            Grid.SetColumn(terminalToolbarActions, 1);
            headerGrid.Children.Add(terminalToolbarActions);
            Grid.SetRow(headerGrid, 0);
            grid.Children.Add(headerGrid);

            // Row 1: Bottom Panel Body Deck
            var bodyDeck = new Grid();

            // Problems List
            problemsListBox = new ListBox
            {
                IsVisible = false,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            problemsListBox.SelectionChanged += (s, e) =>
            {
                int idx = problemsListBox.SelectedIndex;
                if (activeTab?.Diagnostics != null && idx >= 0 && idx < activeTab.Diagnostics.Count)
                {
                    PrimaryEditor.GoToLine(activeTab.Diagnostics[idx].LineNumber);
                }
                else if (idx >= 0) TryNavigateTaskProblem(idx - (activeTab?.Diagnostics?.Count ?? 0));
            };
            bodyDeck.Children.Add(problemsListBox);

            // Output Stream Box
            outputStreamBox = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                FontFamily = new FontFamily("Cascadia Code, Consolas, Menlo, monospace"),
                FontSize = 12,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 6),
                Text = $"[codeLess] Workbench initialized ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}).\n",
                IsVisible = false
            };
            bodyDeck.Children.Add(outputStreamBox);
            bodyDeck.Children.Add(BuildDebugConsolePanel());

            // Terminal Host Grid: Left VT100 Emulator(s) | Right Session List (160px)
            terminalHostGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,160")
            };
            terminalEmulatorSplitGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,0")
            };
            Grid.SetColumn(terminalEmulatorSplitGrid, 0);
            terminalHostGrid.Children.Add(terminalEmulatorSplitGrid);

            terminalSessionListStack = new StackPanel
            {
                Spacing = 0,
                Margin = new Thickness(0, 2)
            };
            terminalSessionListBorder = new Border
            {
                Child = new ScrollViewer { Content = terminalSessionListStack },
                BorderThickness = new Thickness(1, 0, 0, 0)
            };
            Grid.SetColumn(terminalSessionListBorder, 1);
            terminalHostGrid.Children.Add(terminalSessionListBorder);

            bodyDeck.Children.Add(terminalHostGrid);

            Grid.SetRow(bodyDeck, 1);
            grid.Children.Add(bodyDeck);

            return new Border
            {
                Child = grid,
                BorderThickness = new Thickness(0, 1, 0, 0)
            };
        }

        private Button[] panelToolbarIconButtons = new Button[0];
        private readonly List<Button> sidebarHeaderIconButtons = new List<Button>();
        private Button[] chatHeaderIconButtons = new Button[0];
        private Button[] changesetButtons = new Button[0];
        private IconLabel chatHeaderTitle;
        private Button scmCommitButton;
        private Border tabStripBottomLine;
        private Border composerBorder;

        private void ApplyComposerTheme()
        {
            if (currentTheme == null || composerBorder == null) return;
            var t = currentTheme;
            composerBorder.Background = WorkbenchStyles.B(UiTokens.InputBackground(t));
            composerBorder.BorderBrush = WorkbenchStyles.B(chatPromptInput != null && chatPromptInput.IsFocused ? UiTokens.FocusBorder(t) : UiTokens.InputBorder(t));
            ApplyChatRymiqSignInBarTheme();
        }

        private void ApplyChatDockChromeTheme(StudioTheme t)
        {
            if (t == null) return;
            if (chatHeaderTitle != null) { chatHeaderTitle.Label.Foreground = WorkbenchStyles.B(t.FgSecondary); chatHeaderTitle.Icon.FollowForeground = false; chatHeaderTitle.Icon.IconColor = WorkbenchStyles.C(t.AccentPrimary); chatHeaderTitle.Icon.InvalidateVisual(); }
            foreach (var b in chatHeaderIconButtons) WorkbenchStyles.ThemeIconButton(b, t);
            if (changesetButtons.Length == 2) { WorkbenchStyles.StylePrimaryButton(changesetButtons[0], t); WorkbenchStyles.StyleSecondaryButton(changesetButtons[1], t); }
            if (chatSendBtn != null) { chatSendBtn.Foreground = WorkbenchStyles.B(t.AccentPrimary); if (chatSendBtn.Content is VectorIconControl sg) { sg.IconColor = WorkbenchStyles.C(t.AccentPrimary); sg.InvalidateVisual(); } }
            foreach (var c in new[] { chatProviderCombo, chatModelCombo })
                if (c != null) { c.Foreground = WorkbenchStyles.B(t.FgSecondary); }
            ApplyComposerTheme();
        }

        private Border BuildRightChatDock()
        {
            var grid = new Grid
            {
                RowDefinitions = new RowDefinitions(UiTokens.ViewHeaderHeight + ",2,Auto,*,Auto")
            };

            // Row 0: Chat Header (New, History, and Close — matching WinForms)
            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
                Margin = new Thickness(12, 0, 8, 0)
            };
            chatHeaderTitle = new IconLabel("sparkle", "AI AGENT & COMPOSER", 13, UiTokens.FontHeader, "✦ ") { Spacing = 6 };
            chatHeaderTitle.Label.FontWeight = FontWeight.Normal;
            headerGrid.Children.Add(chatHeaderTitle);

            var newChatBtn = WorkbenchStyles.IconButton("plus", "New Chat", () => AgentFeed.ClearFeed(), currentTheme);
            Grid.SetColumn(newChatBtn, 1);
            headerGrid.Children.Add(newChatBtn);

            var historyChatBtn = WorkbenchStyles.IconButton("history", "Agent Timeline (Undo / Redo turns)", () => ShowAgentTimelineModal(), currentTheme);
            Grid.SetColumn(historyChatBtn, 2);
            headerGrid.Children.Add(historyChatBtn);

            var closeChatBtn = WorkbenchStyles.IconButton("close", "Close AI Chat (Ctrl+Alt+I)", ToggleRightChatDock, currentTheme);
            Grid.SetColumn(closeChatBtn, 3);
            headerGrid.Children.Add(closeChatBtn);
            chatHeaderIconButtons = new[] { newChatBtn, historyChatBtn, closeChatBtn };

            Grid.SetRow(headerGrid, 0);
            grid.Children.Add(headerGrid);

            // Row 1: Chat Indeterminate Progress Bar
            chatProgressBar = new AvaloniaIndeterminateBar();
            Grid.SetRow(chatProgressBar, 1);
            grid.Children.Add(chatProgressBar);

            // Row 2: Multi-file Changeset Review Banner
            var csGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                Margin = new Thickness(12, 5, 10, 5)
            };
            changesetSummaryText = new TextBlock
            {
                Text = "1 file pending",
                FontSize = UiTokens.FontSmall,
                FontWeight = FontWeight.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var csAcceptBtn = new Button
            {
                Content = "Accept All",
                FontSize = UiTokens.FontSmall,
                Padding = new Thickness(8, 2),
                MinHeight = 22,
                Margin = new Thickness(4, 0)
            };
            csAcceptBtn.Classes.Add("primary");
            var csRejectBtn = new Button
            {
                Content = "Reject All",
                FontSize = UiTokens.FontSmall,
                Padding = new Thickness(8, 2),
                MinHeight = 22
            };
            changesetButtons = new[] { csAcceptBtn, csRejectBtn };
            csAcceptBtn.Click += (s, e) => OnChangesetAcceptAll();
            csRejectBtn.Click += (s, e) => OnChangesetRejectAll();
            csGrid.Children.Add(changesetSummaryText);
            Grid.SetColumn(csAcceptBtn, 1); csGrid.Children.Add(csAcceptBtn);
            Grid.SetColumn(csRejectBtn, 2); csGrid.Children.Add(csRejectBtn);

            multiFileChangesetBar = new Border
            {
                Child = csGrid,
                Margin = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                BorderThickness = new Thickness(0, 0, 0, 1),
                IsVisible = false
            };
            Grid.SetRow(multiFileChangesetBar, 2);
            grid.Children.Add(multiFileChangesetBar);

            // Row 3: Agent Feed Control
            AgentFeed = new AvaloniaAgentFeedControl();
            AgentFeed.CodeActionRequested += HandleAgentCodeBlockAction;
            AgentFeed.CommandApprovalClicked += HandleAgentCommandApproval;
            AgentFeed.DiffDecisionClicked += HandleAgentDiffDecision;
            AgentFeed.QuickPromptClicked += prompt => { chatPromptInput.Text = prompt; SubmitChatMessage(); };
            AgentFeed.OpenSettingsRequested += ShowByokAndHarnessModal;
            Grid.SetRow(AgentFeed, 3);
            grid.Children.Add(AgentFeed);

            // Row 4: Footer Composer Card (Context Pills + Prompt Input + Mode Picker + Provider/Model Picker + Send)
            var composerStack = new StackPanel { Spacing = 4 };

            // Context pills row
            contextPillsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            RebuildContextPillsBar();
            composerStack.Children.Add(contextPillsWrap);

            // @file Fuzzy Completion Popup (M9c)
            chatAtMentionListBox = new ListBox
            {
                Name = "ChatAtMentionListBox",
                MaxHeight = 148,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2)
            };
            chatAtMentionListBox.DoubleTapped += (s, e) => AcceptSelectedChatAtMention();
            chatAtMentionPopupBorder = new Border
            {
                Name = "ChatAtMentionPopupBorder",
                Child = chatAtMentionListBox,
                CornerRadius = new CornerRadius(UiTokens.ControlRadius),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 4),
                IsVisible = false
            };
            composerStack.Children.Add(chatAtMentionPopupBorder);

            // Prompt TextBox
            chatPromptInput = new TextBox
            {
                Name = "ChatPromptInput",
                Watermark = "Plan, @context, ask questions, or request multi-file edits (Enter to send)...",
                // VS Code chat input: grows with the prompt (and the wrapped placeholder) from two lines up to a cap,
                // then scrolls. The fixed 52 px height clipped the two-line placeholder (QA #4).
                AcceptsReturn = true,
                MinHeight = Math.Ceiling(UiTokens.FontUi * 1.45 * 2 + 8),
                MaxHeight = Math.Ceiling(UiTokens.FontUi * 1.45 * 12 + 8),
                FontSize = UiTokens.FontUi,
                TextWrapping = TextWrapping.Wrap,
                VerticalContentAlignment = VerticalAlignment.Top,
                Padding = new Thickness(2, 4),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            ScrollViewer.SetVerticalScrollBarVisibility(chatPromptInput, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
            chatPromptInput.PropertyChanged += (s, e) =>
            {
                if (e.Property == TextBox.TextProperty && !suppressChatAtMentionUpdate)
                {
                    UpdateChatAtMentionPopup();
                }
            };
            // Enter sends, Shift+Enter inserts a newline. Tab cycles modes (unless @file completion popup is open).
            chatPromptInput.AddHandler(KeyDownEvent, (s, e) =>
            {
                if (IsChatAtMentionPopupOpen)
                {
                    if (e.Key == Key.Down)
                    {
                        if (chatAtMentionSuggestions.Count > 0)
                            chatAtMentionListBox.SelectedIndex = Math.Min(chatAtMentionSuggestions.Count - 1, Math.Max(0, chatAtMentionListBox.SelectedIndex + 1));
                        e.Handled = true;
                        return;
                    }
                    if (e.Key == Key.Up)
                    {
                        if (chatAtMentionSuggestions.Count > 0)
                            chatAtMentionListBox.SelectedIndex = Math.Max(0, chatAtMentionListBox.SelectedIndex - 1);
                        e.Handled = true;
                        return;
                    }
                    if (e.Key == Key.Enter || e.Key == Key.Tab)
                    {
                        if (AcceptSelectedChatAtMention())
                        {
                            e.Handled = true;
                            return;
                        }
                    }
                    if (e.Key == Key.Escape)
                    {
                        chatAtMentionPopupBorder.IsVisible = false;
                        e.Handled = true;
                        return;
                    }
                }

                if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    SubmitChatMessage();
                    e.Handled = true;
                }
                else if (e.Key == Key.Tab)
                {
                    SetAgentMode(AgentUiParity.CycleBuildPlanMode(currentAgentMode, workspaceRoot));
                    e.Handled = true;
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            composerStack.Children.Add(chatPromptInput);

            // Mode pills row: ✦ Build | Plan
            var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var m in new (string Id, string Label)[] { ("agent", "Build"), ("plan", "Plan") })
            {
                string modeId = m.Id;
                var mb = new Button
                {
                    Content = m.Label,
                    FontSize = UiTokens.FontSmall,
                    Padding = new Thickness(8, 2),
                    MinHeight = 22,
                    BorderThickness = new Thickness(0)
                };
                mb.Classes.Add("flat");
                mb.Click += (s, e) => SetAgentMode(modeId);
                agentModeButtons[modeId] = mb;
                modeRow.Children.Add(mb);
            }
            composerStack.Children.Add(modeRow);

            // Provider + Model Picker + Send Button Row
            var bottomRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
            };
            var providers = LlmHarnessAndAgentEngine.GetAllProviderTemplates();
            chatProviderCombo = new ComboBox
            {
                ItemsSource = providers.Select(p => p.Name).ToList(),
                SelectedIndex = Math.Max(0, ChatProviderIndex(providers.Select(p => p.Name).ToList())),
                FontSize = UiTokens.FontSmall,
                Height = 24,
                MinHeight = 24,
                Width = 140,
                Padding = new Thickness(6, 0, 0, 0),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(chatProviderCombo, "AI provider");
            chatModelCombo = new ComboBox
            {
                FontSize = UiTokens.FontSmall,
                Height = 24,
                MinHeight = 24,
                Margin = new Thickness(2, 0, 6, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 0, 0, 0),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(chatModelCombo, "Model");
            PopulateModelsForActiveProvider();

            chatProviderCombo.SelectionChanged += (s, e) =>
            {
                if (chatProviderCombo.SelectedItem != null)
                {
                    settings.ActiveProvider = chatProviderCombo.SelectedItem.ToString();
                    PopulateModelsForActiveProvider();
                    RefreshChatRymiqSignInBar();
                    UpdateRymiqStatusItem();
                    UpdateStatusBar();
                }
            };
            chatModelCombo.SelectionChanged += (s, e) =>
            {
                if (suppressChatModelChange) return;
                if (chatModelCombo.SelectedItem is RymiqTierChoice tier) { OnRymiqTierPicked(tier); return; }
                if (chatModelCombo.SelectedItem != null)
                {
                    settings.ActiveModel = chatModelCombo.SelectedItem.ToString();
                    UpdateStatusBar();
                }
            };

            chatSendBtn = WorkbenchStyles.IconButton("send", "Send (Enter)", null, currentTheme, 28, 16);
            chatSendBtn.Name = "ChatSendBtn";
            chatSendBtn.Click += (s, e) => { if (IsChatTurnRunning) StopChatTurn(); else SubmitChatMessage(); };

            Grid.SetColumn(chatProviderCombo, 0); bottomRow.Children.Add(chatProviderCombo);
            Grid.SetColumn(chatModelCombo, 1); bottomRow.Children.Add(chatModelCombo);
            Grid.SetColumn(chatSendBtn, 2); bottomRow.Children.Add(chatSendBtn);
            composerStack.Children.Add(BuildChatRymiqSignInBar()); // Rymiq AI selected while signed out
            composerStack.Children.Add(bottomRow);

            // VS Code chat input: one input-colored card (pills, prompt, toolbar) with a 1 px border that turns
            // accent while the prompt has focus.
            composerBorder = new Border
            {
                Child = composerStack,
                Margin = new Thickness(10, 4, 10, 10),
                Padding = new Thickness(8, 6, 6, 6),
                CornerRadius = new CornerRadius(UiTokens.ToolbarRadius),
                BorderThickness = new Thickness(1)
            };
            chatPromptInput.GotFocus += (s, e) => ApplyComposerTheme();
            chatPromptInput.LostFocus += (s, e) => ApplyComposerTheme();
            Grid.SetRow(composerBorder, 4);
            grid.Children.Add(composerBorder);

            return new Border
            {
                Child = grid,
                BorderThickness = new Thickness(1, 0, 0, 0)
            };
        }

        private void PopulateModelsForActiveProvider()
        {
            if (ActiveProviderIsRymiq) { PopulateRymiqTierPicker(); return; } // the three tiers, server labels
            var tpl = LlmHarnessAndAgentEngine.GetProviderTemplate(settings.ActiveProvider);
            var models = new List<string>(tpl.SuggestedModels ?? new[] { tpl.DefaultModel ?? "gpt-4o" });
            if (!string.IsNullOrEmpty(settings.ActiveModel) && !models.Contains(settings.ActiveModel) && !RymiqModels.IsTier(settings.ActiveModel))
                models.Insert(0, settings.ActiveModel);
            chatModelCombo.ItemsSource = models;
            int idx = models.IndexOf(settings.ActiveModel);
            chatModelCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }

        public void AttachChatContextPill(string pillName)
        {
            if (!string.IsNullOrWhiteSpace(pillName) && !attachedContextPills.Contains(pillName))
            {
                attachedContextPills.Add(pillName);
                RebuildContextPillsBar();
            }
        }

        public void UpdateChatAtMentionPopup()
        {
            if (chatPromptInput == null || chatAtMentionPopupBorder == null || chatAtMentionListBox == null)
                return;

            string text = chatPromptInput.Text ?? "";
            int caret = chatPromptInput.CaretIndex;
            if (caret <= 0 || caret > text.Length)
                caret = text.Length;

            int atIndex;
            string query;
            if (!ChatAtMentionCompleter.TryExtractActiveAtQuery(text, caret, out atIndex, out query))
            {
                chatAtMentionSuggestions.Clear();
                chatAtMentionListBox.ItemsSource = null;
                chatAtMentionPopupBorder.IsVisible = false;
                return;
            }

            List<ChatAtMentionItem> matches = ChatAtMentionCompleter.GetSuggestions(query, workspaceRoot, workspaceFiles, 16);
            chatAtMentionSuggestions.Clear();
            chatAtMentionSuggestions.AddRange(matches);

            if (chatAtMentionSuggestions.Count == 0)
            {
                chatAtMentionListBox.ItemsSource = null;
                chatAtMentionPopupBorder.IsVisible = false;
                return;
            }

            var t = currentTheme ?? StudioTheme.GetById(StudioTheme.DefaultThemeId);
            chatAtMentionPopupBorder.Background = WorkbenchStyles.B(UiTokens.WidgetBackground(t));
            chatAtMentionPopupBorder.BorderBrush = WorkbenchStyles.B(UiTokens.WidgetBorder(t));
            chatAtMentionListBox.ItemsSource = chatAtMentionSuggestions.Select(m => m.DisplayText).ToList();
            chatAtMentionListBox.SelectedIndex = 0;
            chatAtMentionPopupBorder.IsVisible = true;
        }

        public bool AcceptSelectedChatAtMention()
        {
            if (!IsChatAtMentionPopupOpen || chatAtMentionSuggestions.Count == 0)
                return false;

            int idx = chatAtMentionListBox.SelectedIndex;
            if (idx < 0 || idx >= chatAtMentionSuggestions.Count)
                idx = 0;

            ChatAtMentionItem chosen = chatAtMentionSuggestions[idx];
            string currentText = chatPromptInput.Text ?? "";
            int caret = chatPromptInput.CaretIndex;
            if (caret <= 0 || caret > currentText.Length)
                caret = currentText.Length;

            int newCaret;
            string updated = ChatAtMentionCompleter.ApplySelection(currentText, caret, chosen.InsertToken, out newCaret);
            suppressChatAtMentionUpdate = true;
            try
            {
                chatPromptInput.Text = updated;
                chatPromptInput.CaretIndex = newCaret;
            }
            finally
            {
                suppressChatAtMentionUpdate = false;
            }

            AttachChatContextPill(chosen.RelativePath);
            chatAtMentionPopupBorder.IsVisible = false;
            return true;
        }

        private void RebuildContextPillsBar()
        {
            if (windowClosed || contextPillsWrap == null) return;
            contextPillsWrap.Children.Clear();

            var pillTheme = currentTheme ?? StudioTheme.GetById(StudioTheme.DefaultThemeId);
            var addCtxBtn = new Button
            {
                Content = "+ Add Context",
                FontSize = UiTokens.FontSmall - 0.5,
                Padding = new Thickness(6, 1),
                MinHeight = 20,
                Margin = new Thickness(0, 0, 4, 3),
                Background = Brushes.Transparent,
                Foreground = WorkbenchStyles.B(pillTheme.FgSecondary),
                BorderThickness = new Thickness(1),
                BorderBrush = WorkbenchStyles.B(UiTokens.InputBorder(pillTheme))
            };
            var weakWin = new WeakReference<MainWindow>(this);
            ToolTip.SetTip(addCtxBtn, "Attach the active file as context");
            addCtxBtn.Click += (s, e) =>
            {
                if (weakWin.TryGetTarget(out var w) && w.activeTab != null && !w.attachedContextPills.Contains(w.activeTab.FileName))
                {
                    w.attachedContextPills.Add(w.activeTab.FileName);
                    w.RebuildContextPillsBar();
                }
            };
            contextPillsWrap.Children.Add(addCtxBtn);

            string activePillText = activeTab != null ? $"@{activeTab.FileName}" : "@Workspace";
            Control activePillChild;
            if (activeTab != null && !string.IsNullOrEmpty(activeTab.FileName))
            {
                var pillRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                pillRow.Children.Add(AvaloniaExplorerTree.CreateSetiFileIconControl(activeTab.FileName, pillTheme));
                pillRow.Children.Add(new TextBlock { Text = activePillText, FontSize = UiTokens.FontSmall - 0.5, Foreground = WorkbenchStyles.B(pillTheme.FgPrimary), VerticalAlignment = VerticalAlignment.Center });
                activePillChild = pillRow;
            }
            else
            {
                activePillChild = new TextBlock { Text = activePillText, FontSize = UiTokens.FontSmall - 0.5, Foreground = WorkbenchStyles.B(pillTheme.FgPrimary) };
            }
            contextPillsWrap.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(UiTokens.ControlRadius),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(0, 0, 4, 3),
                Background = WorkbenchStyles.B(UiTokens.ButtonSecondaryBackground(pillTheme)),
                Child = activePillChild
            });

            foreach (string pill in attachedContextPills.ToList())
            {
                string captured = pill;
                var pillRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                pillRow.Children.Add(AvaloniaExplorerTree.CreateSetiFileIconControl(Path.GetFileName(captured), pillTheme));
                pillRow.Children.Add(new LiteralTextBlock($"@{captured}  ✕") { FontSize = UiTokens.FontSmall - 0.5, VerticalAlignment = VerticalAlignment.Center });
                var pBtn = new Button
                {
                    Content = pillRow,
                    FontSize = UiTokens.FontSmall - 0.5,
                    Padding = new Thickness(6, 1),
                    MinHeight = 20,
                    Margin = new Thickness(0, 0, 4, 3)
                };
                ToolTip.SetTip(pBtn, "Remove context");
                pBtn.Click += (s, e) =>
                {
                    if (weakWin.TryGetTarget(out var w))
                    {
                        w.attachedContextPills.Remove(captured);
                        w.RebuildContextPillsBar();
                    }
                };
                contextPillsWrap.Children.Add(pBtn);
            }
        }

        private Border BuildStatusBar()
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
            };

            var leftRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 0,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            Button MakeStatusBtn(string text, Action onClick, bool isRemoteBadge = false) => MakeStatusBarItem(text, onClick, isRemoteBadge);

            statusRemoteBtn = MakeStatusBarItem(new IconLabel("remote", "codeLess", 12, UiTokens.FontSmall, "><  "), () => OpenCommandPalette(">"), isRemoteBadge: true);
            ToolTip.SetTip(statusRemoteBtn, "codeLess — Show All Commands");
            statusBranchBtn = MakeStatusBarItem(new IconLabel("branch", "main", 14, UiTokens.FontSmall, "⎇ "), () => OpenBranchPicker());
            statusSyncBtn = MakeStatusBtn("⟳", () => OnSyncStatusClicked());
            statusSyncBtn.IsVisible = false;
            statusProblemsBtn = MakeStatusBarItem(new StatusProblemsContent(), () => SwitchBottomTab("problems"));
            statusMessageLabel = new TextBlock
            {
                Text = "",
                FontSize = UiTokens.FontSmall,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                Margin = new Thickness(8, 0, 8, 0)
            };
            statusChordLabel = new TextBlock
            {
                Text = "",
                FontSize = UiTokens.FontSmall,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(4, 0, 8, 0)
            };

            leftRow.Children.Add(statusRemoteBtn);
            leftRow.Children.Add(BuildRestrictedModeStatusItem());
            leftRow.Children.Add(statusBranchBtn);
            leftRow.Children.Add(statusSyncBtn);
            leftRow.Children.Add(statusProblemsBtn);
            Grid.SetColumn(leftRow, 0);
            grid.Children.Add(leftRow);

            // Transient messages live in the flexible middle column and are ellipsized, so they can never push
            // the right-hand items off the bar.
            var middle = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ClipToBounds = true };
            Grid.SetColumn(statusMessageLabel, 1);
            middle.Children.Add(statusChordLabel);
            middle.Children.Add(statusMessageLabel);
            Grid.SetColumn(middle, 1);
            grid.Children.Add(middle);

            var rightRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 0,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Stretch
            };

            statusLnColBtn = MakeStatusBtn("Ln 1, Col 1", PromptGoToLineModal);
            statusSpacesBtn = MakeStatusBtn("Spaces: 4", OpenIndentationPicker);
            statusEncodingBtn = MakeStatusBtn("UTF-8", () =>
            {
                if (activeTab != null)
                {
                    activeTab.HasBom = !activeTab.HasBom;
                    activeTab.IsDirty = true;
                    UpdateStatusBar();
                }
            });
            statusEolBtn = MakeStatusBtn("CRLF", () =>
            {
                if (activeTab != null)
                {
                    activeTab.EolSequence = activeTab.EolSequence == "\n" ? "\r\n" : "\n";
                    activeTab.IsDirty = true;
                    UpdateStatusBar();
                }
            });
            statusLanguageBtn = MakeStatusBtn("Plain Text", OpenLanguageModePicker);
            statusAiModelBtn = MakeStatusBtn($"✦ {settings.ActiveModel}", ShowByokAndHarnessModal);
            statusNotificationsBellBtn = MakeStatusBtn("🔔", ToggleNotificationsCenter);
            ToolTip.SetTip(statusNotificationsBellBtn, "Notifications");
            statusLspBtn = MakeStatusBtn("", OpenLanguageServerStatusMenu);
            statusLspBtn.IsVisible = false;

            rightRow.Children.Add(BuildUpdateStatusItem()); // hidden unless downloading / Restart to Update
            rightRow.Children.Add(statusLspBtn);
            rightRow.Children.Add(statusLnColBtn);
            rightRow.Children.Add(statusSpacesBtn);
            rightRow.Children.Add(statusEncodingBtn);
            rightRow.Children.Add(statusEolBtn);
            rightRow.Children.Add(statusLanguageBtn);
            rightRow.Children.Add(BuildNetworkStatusButton());
            rightRow.Children.Add(BuildRymiqStatusItem()); // "Rymiq · Pro" when signed in
            rightRow.Children.Add(statusAiModelBtn);
            rightRow.Children.Add(statusNotificationsBellBtn);
            Grid.SetColumn(rightRow, 2);
            grid.Children.Add(rightRow);

            return new Border
            {
                Height = UiTokens.StatusBarHeight,
                Child = grid
            };
        }
    }
}

namespace codeLess.AvaloniaApp
{
    public partial class MainWindow
    {
        public void ApplyTheme(StudioTheme theme, bool persistSetting = true)
        {
            if (theme == null) return;
            currentTheme = theme;
            RefreshExtensionsView();
            if (persistSetting && settings != null)
            {
                settings.ThemeId = theme.Id;
                try
                {
                    string userSettingsPath = codeLess.Core.VscodeSettingsManager.GetUserSettingsPath();
                    if (File.Exists(userSettingsPath) && File.ReadAllText(userSettingsPath).Contains("\"workbench.colorTheme\""))
                        codeLess.Core.VscodeSettingsManager.WriteSetting("workbench.colorTheme", theme.Id);
                }
                catch { }
                try { settings.Save(); } catch { }
            }

            Color textPrimary = AvaloniaColorHelper.ToAvColor(theme.TextPrimary);
            Color textSecondary = AvaloniaColorHelper.ToAvColor(theme.TextSecondary);
            Color accent = AvaloniaColorHelper.ToAvColor(theme.AccentPrimary);
            Color borderCol = AvaloniaColorHelper.ToAvColor(theme.BorderSubtle);
            bool isLight = AvaloniaColorHelper.IsLightColor(theme.EditorBg);

            RequestedThemeVariant = isLight
                ? global::Avalonia.Styling.ThemeVariant.Light
                : global::Avalonia.Styling.ThemeVariant.Dark;
            WorkbenchStyles.Apply(theme);
            InstallChromeStyles(theme);

            Background = AvaloniaColorHelper.ToBrush(theme.EditorBg);

            // Top menu bar
            topMenuBarBorder.Background = AvaloniaColorHelper.ToBrush(theme.TitleBarBg);
            topMenuBarBorder.BorderBrush = new SolidColorBrush(borderCol);
            mainTopMenu.Foreground = new SolidColorBrush(textPrimary);
            if (mainTopMenu.ItemsSource != null)
            {
                foreach (var mi in mainTopMenu.ItemsSource.OfType<MenuItem>())
                    mi.Foreground = new SolidColorBrush(textPrimary);
            }
            commandCenterBtn.Background = WorkbenchStyles.B(UiTokens.Blend(theme.TitleBarBg, theme.FgPrimary, isLight ? 0.04 : 0.05));
            commandCenterBtn.BorderBrush = WorkbenchStyles.B(UiTokens.Blend(theme.TitleBarBg, theme.FgPrimary, isLight ? 0.14 : 0.12));
            commandCenterBtn.BorderThickness = new Thickness(1);
            commandCenterText.Foreground = new SolidColorBrush(textSecondary);
            commandCenterBtn.Foreground = new SolidColorBrush(textSecondary);

            // Activity Bar
            activityBarBorder.Background = AvaloniaColorHelper.ToBrush(theme.ActivityBarBg);
            activityBarBorder.BorderBrush = new SolidColorBrush(borderCol);
            UpdateActivityBarSelectionVisuals();

            // Sidebar
            sidebarBorder.Background = AvaloniaColorHelper.ToBrush(theme.SidebarBg);
            sidebarBorder.BorderBrush = new SolidColorBrush(borderCol);
            sidebarHeaderTitle.Foreground = new SolidColorBrush(textSecondary);
            foreach (var hb in sidebarHeaderIconButtons) WorkbenchStyles.ThemeIconButton(hb, theme);
            sidebarProgressBar.TrackColor = AvaloniaColorHelper.ToAvColor(theme.SidebarBg);
            sidebarProgressBar.BarColor = accent;
            openEditorsHeaderBtn.Foreground = new SolidColorBrush(textSecondary);
            workspaceFolderHeaderBtn.Foreground = new SolidColorBrush(textPrimary);
            outlineHeaderBtn.Foreground = new SolidColorBrush(textSecondary);
            ExplorerTree.ApplyTheme(theme);

            // Tab Strip & Editors
            tabStripBorder.Background = AvaloniaColorHelper.ToBrush(theme.TabBarBg);
            tabStripBorder.BorderBrush = new SolidColorBrush(borderCol);
            if (tabStripBottomLine != null) tabStripBottomLine.Background = new SolidColorBrush(borderCol);
            splitEditorBorder.BorderBrush = new SolidColorBrush(borderCol);
            PrimaryEditor.ApplyTheme(theme);
            SplitEditor.ApplyTheme(theme);
            RefreshTabStrip();
            RefreshOpenEditorsSection();
            RefreshOutlineAndProblems(activeTab);
            RebuildScmListsUi();

            // Bottom Panel
            bottomPanelBorder.Background = AvaloniaColorHelper.ToBrush(theme.TerminalBg);
            bottomPanelBorder.BorderBrush = new SolidColorBrush(borderCol);
            terminalSessionListBorder.Background = AvaloniaColorHelper.ToBrush(theme.SidebarBg);
            terminalSessionListBorder.BorderBrush = new SolidColorBrush(borderCol);
            outputStreamBox.Background = AvaloniaColorHelper.ToBrush(theme.TerminalBg);
            outputStreamBox.Foreground = AvaloniaColorHelper.ToBrush(theme.TerminalText);
            foreach (var ts in terminalSessions)
                ts.Control?.ApplyTheme(theme);
            RefreshBottomTabStyles();
            RefreshTerminalSessionListUi();

            // Right AI Agent Dock
            rightChatDockBorder.Background = AvaloniaColorHelper.ToBrush(theme.ChatBg);
            rightChatDockBorder.BorderBrush = new SolidColorBrush(borderCol);
            chatProgressBar.TrackColor = AvaloniaColorHelper.ToAvColor(theme.ChatBg);
            chatProgressBar.BarColor = accent;
            multiFileChangesetBar.Background = AvaloniaColorHelper.ToBrush(theme.ChatBg);
            multiFileChangesetBar.BorderBrush = new SolidColorBrush(borderCol);
            ApplyChatDockChromeTheme(theme);
            if (scmCommitButton != null) WorkbenchStyles.StylePrimaryButton(scmCommitButton, theme);
            changesetSummaryText.Foreground = new SolidColorBrush(textPrimary);
            RebuildContextPillsBar();
            AgentFeed.ApplyTheme(theme);
            SetAgentMode(currentAgentMode);
            UpdateAgentTrustComposer();
            RefreshAgentTrustBanner();
            ThemeRestrictedBanner(theme);

            // Status Bar
            statusBarBorder.Background = AvaloniaColorHelper.ToBrush(UiTokens.StatusBarBackground(theme));
            Color statusFg = AvaloniaColorHelper.ToAvColor(UiTokens.StatusBarForeground(theme));
            ApplyStatusBarTheme(theme);
            statusBranchBtn.Foreground = new SolidColorBrush(statusFg);
            if (statusSyncBtn != null) statusSyncBtn.Foreground = new SolidColorBrush(statusFg);
            statusProblemsBtn.Foreground = new SolidColorBrush(statusFg);
            statusMessageLabel.Foreground = new SolidColorBrush(statusFg);
            statusChordLabel.Foreground = new SolidColorBrush(Color.FromRgb(250, 204, 21));
            statusLnColBtn.Foreground = new SolidColorBrush(statusFg);
            statusSpacesBtn.Foreground = new SolidColorBrush(statusFg);
            statusEncodingBtn.Foreground = new SolidColorBrush(statusFg);
            statusEolBtn.Foreground = new SolidColorBrush(statusFg);
            statusLanguageBtn.Foreground = new SolidColorBrush(statusFg);
            statusAiModelBtn.Foreground = new SolidColorBrush(statusFg);
            ApplyNetworkPrivacyTheme(theme);

            ApplySearchViewTheme();
            ApplyLanguageServerTheme(theme);

            // Overlays
            CommandPalette.ApplyTheme(theme);
            ModalHost.ApplyTheme(theme);
            ApplyDebugTheme(theme);
            ApplyDevToolsTheme(theme);
        }

        private void UpdateActivityBarSelectionVisuals()
        {
            if (currentTheme == null) return;
            Color activeCol = AvaloniaColorHelper.ToAvColor(currentTheme.TextPrimary);
            Color inactiveCol = AvaloniaColorHelper.ToAvColor(currentTheme.TextSecondary);
            Color accent = AvaloniaColorHelper.ToAvColor(currentTheme.AccentPrimary);

            foreach (var kv in activityBarButtons)
            {
                bool isActive = sidebarBorder.IsVisible && string.Equals(kv.Key, activeSidebarView, StringComparison.OrdinalIgnoreCase);
                kv.Value.Icon.IconColor = isActive ? activeCol : inactiveCol;
                kv.Value.ActiveBar.Background = new SolidColorBrush(accent);
                kv.Value.ActiveBar.IsVisible = isActive;
                kv.Value.Icon.InvalidateVisual();
            }
        }

        public static readonly HashSet<string> DefaultIgnoredBinaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".pdb", ".zip", ".ico", ".png", ".dat", ".bin", ".obj",
            ".cache", ".suo", ".vsix", ".nupkg", ".jpg", ".jpeg", ".gif", ".bmp",
            ".webp", ".pdf", ".woff", ".woff2", ".ttf", ".eot", ".mp3", ".mp4",
            ".wav", ".avi", ".mov", ".tar", ".gz", ".7z", ".so", ".dylib", ".class", ".pyc", ".icns"
        };

        public HashSet<string> GetExcludedFolderSet(string rootDir = null)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".git", "node_modules", "bin", "obj", "dist", "build", "out",
                ".venv", "__pycache__", ".next", "target", "packages", ".vs"
            };
            if (settings != null)
            {
                string[] custom = settings.GetExcludedFoldersList();
                if (custom != null && custom.Length > 0)
                {
                    set.Clear();
                    foreach (string c in custom)
                    {
                        if (!string.IsNullOrWhiteSpace(c))
                            set.Add(c.Trim().Trim('/', '\\'));
                    }
                    set.Add(".vs");
                    set.Add(".git");
                }
            }

            string checkDir = !string.IsNullOrEmpty(rootDir) ? rootDir : workspaceRoot;
            if (!string.IsNullOrEmpty(checkDir))
            {
                try
                {
                    string gitignorePath = Path.Combine(checkDir, ".gitignore");
                    if (File.Exists(gitignorePath))
                    {
                        foreach (string rawLine in File.ReadLines(gitignorePath))
                        {
                            string line = (rawLine ?? "").Trim();
                            if (line.Length == 0 || line[0] == '#' || line[0] == '!') continue;
                            string clean = line.Trim('/');
                            if (clean.Length > 0 && !clean.Contains('*') && !clean.Contains('?') && !clean.Contains('/'))
                                set.Add(clean);
                        }
                    }
                }
                catch { }
            }
            return set;
        }

        public void LoadWorkspace(string rootDir, bool keepCurrentTabs = false)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return;

            if (!keepCurrentTabs && !ConfirmSaveOrDiscardDirtyTabs(openTabs, () => LoadWorkspace(rootDir, keepCurrentTabs)))
                return;

            try { workspaceLoadCts?.Cancel(); } catch { }
            var cts = new CancellationTokenSource();
            workspaceLoadCts = cts;
            int loadGen = ++workspaceLoadGeneration;

            sidebarProgressBar.StartProgress();
            string newRoot = Path.GetFullPath(rootDir);
            string previousRoot = workspaceRoot;
            bool differentFolder = !string.IsNullOrEmpty(previousRoot) &&
                !string.Equals(LspText.PathKey(previousRoot.TrimEnd('/', '\\')), LspText.PathKey(newRoot.TrimEnd('/', '\\')), PathKeyComparison);
            if (!keepCurrentTabs)
            {
                // Open Folder in the same window starts clean, like VS Code reloading the window: the previous folder's
                // editors close (unsaved changes were handled just above).
                CloseAllTabsAfterConfirm();
                // A different folder: its own remembered extra folders, not the previous workspace's.
                additionalWorkspaceFolders.Clear();
                additionalWorkspaceFolders.AddRange(WorkspaceFolders.Load(settings, newRoot));
            }
            workspaceRoot = newRoot;
            AgentUiParity.ActiveWorkspaceRoot = workspaceRoot;
            aiEngine?.McpManager?.OnWorkspaceChanged(workspaceRoot);
            InitializeWorkspaceSettingsWatcher();
            settings.AddRecentWorkspace(workspaceRoot);
            OnDebugWorkspaceChanged();
            LspOnWorkspaceChanged();
            OnWorkspaceTrustFolderOpened();
            if (!keepCurrentTabs && differentFolder) StartFreshTerminalsIn(workspaceRoot); // previous folder's shells end; one new shell here
            else FollowWorkspaceInTerminals(workspaceRoot); // adding / re-rooting folders: idle shells follow

            string folderName = Path.GetFileName(workspaceRoot.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(folderName)) folderName = workspaceRoot;
            workspaceFolderHeaderBtn.Content = new SectionHeaderLabel("▾ " + folderName.ToUpperInvariant());
            string scP = AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform("Ctrl+P");
            string scShiftP = AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform("Ctrl+Shift+P");
            commandCenterText.Text = folderName;
            ToolTip.SetTip(commandCenterBtn, $"Search files by name ({scP}) · Show and run commands ({scShiftP})");

            workspaceFiles.Clear();
            ExplorerTree.Nodes.Clear();
            lock (workspaceIndexLock)
            {
                // New folder: drop the previous workspace's index (frees its memory); rebuilt lazily on first use.
                if (workspaceIndexState != 1)
                {
                    workspaceIndexState = 0;
                    indexCandidateFiles = null;
                    aiEngine?.ClearWorkspaceIndex();
                }
            }

            var excluded = GetExcludedFolderSet(workspaceRoot);
            excluded.Add("DerivedData");
            excluded.Add("Pods");
            excluded.Add(".gradle");
            excluded.Add(".nuxt");
            excluded.Add(".svelte-kit");
            excluded.Add("coverage");
            excluded.Add(".turbo");
            excluded.Add(".cache");

            var seenFiles = new HashSet<string>(PathKeyComparer);
            RefreshExplorerDimmedNames();
            var explorerHidden = GetExplorerHiddenSet();
            var rootNode = new ExplorerTreeNode(folderName)
            {
                Tag = workspaceRoot,
                IsDirectory = true,
                StateImageIndex = 1,
                IsExpanded = true
            };
            PopulateSingleDirectoryLevel(workspaceRoot, rootNode, explorerHidden, addFilesToIndex: true, seenSet: seenFiles);
            ExplorerTree.Nodes.Add(rootNode);

            foreach (string extraDir in additionalWorkspaceFolders)
            {
                if (Directory.Exists(extraDir))
                {
                    var extraNode = new ExplorerTreeNode(Path.GetFileName(extraDir))
                    {
                        Tag = extraDir,
                        IsDirectory = true,
                        StateImageIndex = 1,
                        IsExpanded = true
                    };
                    PopulateSingleDirectoryLevel(extraDir, extraNode, explorerHidden, addFilesToIndex: true, seenSet: seenFiles);
                    ExplorerTree.Nodes.Add(extraNode);
                }
            }

            ExplorerTree.RebuildTreeLayout(preserveScroll: false);
            StartWorkspaceWatcher(workspaceRoot);
            PrimaryEditor.SetWorkspaceContext(workspaceRoot, settings.RecentWorkspaces);
            SplitEditor.SetWorkspaceContext(workspaceRoot, settings.RecentWorkspaces);

            // Fast branch read via .git/HEAD file (zero subprocess spawn)
            string fastBranch = LlmHarnessAndAgentEngine.GetGitBranch(workspaceRoot);
            bool noGit = string.IsNullOrEmpty(fastBranch) || fastBranch == "no-git";
            SetStatusBranch(noGit ? "no-git" : fastBranch);
            scmBranchBanner.Text = noGit ? "No Git repository initialized" : $"Branch: {fastBranch}";

            bool isLiveDesktop = AvaloniaTerminalEmulatorControl.IsDesktopRuntime;
            if (!isLiveDesktop)
            {
                // Headless mode: collect workspace file list synchronously, but keep BM25/symbol indexing lazy until first use.
                CollectWorkspaceFilesRecursive(workspaceRoot, excluded, depth: 0, seenSet: seenFiles, maxLimit: 1400, ct: CancellationToken.None);
                lock (workspaceIndexLock) { workspaceIndexState = 0; indexCandidateFiles = new List<string>(workspaceFiles); }
                if (!noGit) RefreshGitStatus();
                UpdateWindowTitle();
                UpdateStatusBar();
                sidebarProgressBar.StopProgress();
                return;
            }

            // Like VS Code, opening a folder opens no file by itself (Welcome or the empty editor stays; the user picks).
            UpdateWindowTitle();
            UpdateStatusBar();

            string capturedRoot = workspaceRoot;
            bool capturedKeepTabs = keepCurrentTabs;
            var token = cts.Token;
            var ignoreRules = CreateWorkspaceIgnoreRules(capturedRoot);
            var capturedRoots = GetWorkspaceRootFolders().ToList();

            _ = Task.Run(() =>
            {
                // .gitignore-aware walk, no depth limit, capped at MaxIndexedWorkspaceFiles (was: 12,000 files / depth 7).
                var bgFiles = CollectIndexableFiles(ignoreRules, capturedRoots, token, out bool bgCapped);
                WorkspaceFileListCapped = bgCapped;
                if (token.IsCancellationRequested || loadGen != workspaceLoadGeneration) return;

                // The BM25 / symbol index (~25-30 MB for a mid-size repo) is built lazily on first use
                // (AI chat, Go to Definition, workspace symbol search) instead of on every folder open.
                lock (workspaceIndexLock) { workspaceIndexState = 0; indexCandidateFiles = bgFiles.Count <= 1500 ? bgFiles : bgFiles.Take(1500).ToList(); }
                if (token.IsCancellationRequested || loadGen != workspaceLoadGeneration) return;

                List<GitStatusEntry> bgGitEntries = noGit
                    ? new List<GitStatusEntry>()
                    : (LlmHarnessAndAgentEngine.GetGitStatusEntries(capturedRoot) ?? new List<GitStatusEntry>());
                if (token.IsCancellationRequested || loadGen != workspaceLoadGeneration) return;

                MainUi.Post(() =>
                {
                    if (token.IsCancellationRequested || loadGen != workspaceLoadGeneration) return;
                    workspaceFiles.Clear();
                    workspaceFiles.AddRange(bgFiles);
                    ApplyGitEntriesToUi(fastBranch, bgGitEntries);
                    AppendOutputLog($"[Workspace] Loaded '{folderName}' ({workspaceFiles.Count} files{(WorkspaceFileListCapped ? $", capped at {MaxIndexedWorkspaceFiles:N0}: Quick Open / indexing cover the first {MaxIndexedWorkspaceFiles:N0} files" : "")}).");
                    if (WorkspaceFileListCapped) SetStatusMessage($"Large workspace: indexed the first {MaxIndexedWorkspaceFiles:N0} files (node_modules, build output and .gitignore'd files are skipped).");
                    PerfWorkspaceLoadCompletions++;
                    // Startup burst is over: hand freed native pages back to the OS (cheap, non-blocking). The managed
                    // heap is NOT force-compacted here: a blocking full GC right as the user starts working cost ~4%
                    // scroll smoothness in benchmarks. Compaction happens only when the window is in the background.
                    DispatcherTimer.RunOnce(() => ProcessMemoryTrimmer.Trim(compactManagedHeap: false), TimeSpan.FromSeconds(3));
                    sidebarProgressBar.StopProgress();
                });
            }, token);
        }

        private void CollectWorkspaceFilesRecursive(string dirPath, HashSet<string> excluded, int depth, HashSet<string> seenSet, int maxLimit, CancellationToken ct)
        {
            CollectWorkspaceFilesListRecursive(dirPath, excluded, depth, workspaceFiles, seenSet, maxLimit, ct);
        }

        private static void CollectWorkspaceFilesListRecursive(
            string dirPath,
            HashSet<string> excluded,
            int depth,
            List<string> targetList,
            HashSet<string> seenSet,
            int maxLimit,
            CancellationToken ct)
        {
            if (depth > 7 || targetList.Count >= maxLimit || ct.IsCancellationRequested) return;
            try
            {
                foreach (string f in Directory.EnumerateFiles(dirPath))
                {
                    if (ct.IsCancellationRequested || targetList.Count >= maxLimit) return;
                    string name = Path.GetFileName(f);
                    if (string.IsNullOrEmpty(name) || name.StartsWith("unins000.", StringComparison.OrdinalIgnoreCase)) continue;
                    string ext = Path.GetExtension(name);
                    if (!string.IsNullOrEmpty(ext) && DefaultIgnoredBinaryExtensions.Contains(ext)) continue;
                    if (seenSet.Add(f))
                        targetList.Add(f);
                }
                foreach (string sub in Directory.EnumerateDirectories(dirPath))
                {
                    if (ct.IsCancellationRequested || targetList.Count >= maxLimit) return;
                    string subName = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(subName) || (excluded != null && excluded.Contains(subName))) continue;
                    CollectWorkspaceFilesListRecursive(sub, excluded, depth + 1, targetList, seenSet, maxLimit, ct);
                }
            }
            catch { }
        }

        public void EnsureDirectoryNodePopulated(ExplorerTreeNode folderNode)
        {
            if (folderNode == null || !folderNode.IsDirectory) return;
            if (folderNode.Nodes.Count == 1 && folderNode.Nodes[0].Tag == "__LAZY_DIR__")
            {
                folderNode.Nodes.Clear();
                PopulateSingleDirectoryLevel(folderNode.Tag, folderNode, GetExplorerHiddenSet(), addFilesToIndex: false, seenSet: null);
            }
        }

        /// <param name="hiddenNames">Names hidden from the tree (VS Code files.exclude); see GetExplorerHiddenSet.</param>
        private void PopulateSingleDirectoryLevel(string dirPath, ExplorerTreeNode parentNode, HashSet<string> hiddenNames, bool addFilesToIndex, HashSet<string> seenSet = null)
        {
            try
            {
                var subDirs = new List<string>();
                foreach (string d in Directory.EnumerateDirectories(dirPath))
                {
                    string name = Path.GetFileName(d);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (hiddenNames != null && hiddenNames.Contains(name)) continue;
                    subDirs.Add(d);
                }
                subDirs.Sort((a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase));

                foreach (string subDir in subDirs)
                {
                    string name = Path.GetFileName(subDir);
                    var dirNode = new ExplorerTreeNode(name)
                    {
                        Tag = subDir,
                        IsDirectory = true,
                        StateImageIndex = 1,
                        IsExpanded = false,
                        IsDimmed = parentNode.IsDimmed || IsExplorerDimmedName(name),
                        Parent = parentNode
                    };
                    dirNode.Nodes.Add(new ExplorerTreeNode("") { Tag = "__LAZY_DIR__", StateImageIndex = 2, Parent = dirNode });
                    parentNode.Nodes.Add(dirNode);
                }

                var files = new List<string>();
                foreach (string f in Directory.EnumerateFiles(dirPath))
                {
                    string name = Path.GetFileName(f);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (hiddenNames != null && hiddenNames.Contains(name)) continue;
                    files.Add(f);
                }
                files.Sort((a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase));

                foreach (string file in files)
                {
                    string ext = Path.GetExtension(file);
                    bool indexable = string.IsNullOrEmpty(ext) || !DefaultIgnoredBinaryExtensions.Contains(ext);
                    if (addFilesToIndex && indexable && (seenSet != null ? seenSet.Add(file) : !workspaceFiles.Contains(file, PathKeyComparer)))
                        workspaceFiles.Add(file);
                    string fname = Path.GetFileName(file);
                    parentNode.Nodes.Add(new ExplorerTreeNode(fname)
                    {
                        Tag = file,
                        IsDirectory = false,
                        StateImageIndex = 2,
                        IsDimmed = parentNode.IsDimmed || IsExplorerDimmedName(fname),
                        Parent = parentNode
                    });
                }
            }
            catch { }
        }

        public EditorTabBuffer OpenFileInTab(string filePath, bool preview = false)
        {
            return OpenFileInTab(filePath, preview, openBinaryAnyway: false);
        }

        public EditorTabBuffer OpenBinaryFileAnyway(string filePath)
        {
            return OpenFileInTab(filePath, preview: false, openBinaryAnyway: true);
        }

        public EditorTabBuffer OpenFileInTab(string filePath, bool preview, bool openBinaryAnyway)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            string fullPath = Path.GetFullPath(filePath);

            var existing = openTabs.FirstOrDefault(t => string.Equals(t.FilePath, fullPath, PathKeyComparison));
            if (existing == null && File.Exists(fullPath) && !openBinaryAnyway && IsLikelyBinaryFile(fullPath))
            {
                // The text editor would corrupt binary content on save. Only passive media types go to the OS viewer:
                // "open"/xdg-open on an .app, .command, .sh, .desktop, .jar... would execute it on a single click.
                string bext = Path.GetExtension(fullPath);
                if (!string.IsNullOrEmpty(bext) && SafeViewerExtensions.Contains(bext))
                {
                    if (AvaloniaTerminalEmulatorControl.IsDesktopRuntime) OpenWithSystemDefaultApp(fullPath);
                    SetStatusMessage($"'{Path.GetFileName(fullPath)}' opened in the default viewer.");
                }
                else
                {
                    PrimaryEditor?.ShowBinaryPlaceholder(fullPath, () => OpenBinaryFileAnyway(fullPath));
                    SetStatusMessage(HotExitService.BinaryPlaceholderMessage);
                }
                return null;
            }
            if (existing != null)
            {
                if (!preview && existing.IsPreviewTab)
                {
                    existing.IsPreviewTab = false;
                    RefreshTabStrip();
                }
                ActivateTab(existing);
                return existing;
            }

            // Replace existing clean preview tab if opening in preview mode
            if (preview)
            {
                var prevTab = openTabs.FirstOrDefault(t => t.IsPreviewTab && !t.IsDirty && !t.IsPinned);
                if (prevTab != null)
                {
                    openTabs.Remove(prevTab);
                    ReleaseClosedTabReferences(prevTab);
                }
            }
            if (!openBinaryAnyway && TryOpenLargeFileTab(fullPath, preview, out var largeFileTab)) return largeFileTab;

            Encoding fileEnc = new UTF8Encoding(false);
            bool hasBom = false;
            string eol = settings != null ? settings.EffectiveNewFileEol : "\n";
            bool hasFinalNl = false;
            string content = File.Exists(fullPath)
                ? EditorTabBuffer.ReadFilePreservingMetadata(fullPath, settings != null && settings.AutoGuessEncoding, out fileEnc, out hasBom, out eol, out hasFinalNl)
                : "";
            if (openBinaryAnyway && content.IndexOf('\0') >= 0)
                content = content.Replace('\0', '\uFFFD');

            bool isLiveDesktop = AvaloniaTerminalEmulatorControl.IsDesktopRuntime;
            string gitHead = (!isLiveDesktop && File.Exists(fullPath) && !string.IsNullOrEmpty(workspaceRoot))
                ? LlmHarnessAndAgentEngine.GetGitQuickDiffBaseline(workspaceRoot, fullPath)
                : null;

            var tab = new EditorTabBuffer
            {
                FilePath = fullPath,
                RelativePath = !string.IsNullOrEmpty(workspaceRoot) ? LlmHarnessAndAgentEngine.GetRelativePath(workspaceRoot, fullPath) : Path.GetFileName(fullPath),
                FileName = Path.GetFileName(fullPath),
                Language = Path.GetExtension(fullPath).TrimStart('.'),
                Content = content,
                SavedContent = content,
                GitHeadContent = gitHead,
                FileEncoding = fileEnc,
                HasBom = hasBom,
                EolSequence = eol,
                HasFinalNewline = hasFinalNl,
                WordWrap = settings.WordWrap,
                IsDirty = false,
                IsPreviewTab = preview
            };
            tab.RecordDiskBaseline(fullPath);
            tab.SyncLinesFromContent();
            EditorIndentation.ApplyOnOpen(tab, settings); // .editorconfig, else detectIndentation (QA #12)
            if (!tab.IsLargeFile)
                tab.RefreshGutterDiff();
            AnalyzeBufferSoon(tab, OnBufferAnalyzed); // big files: off the UI thread (QA #35)

            openTabs.Add(tab);
            if (File.Exists(fullPath))
                settings.AddRecentFile(fullPath);

            ActivateTab(tab);

            // Fetch Git HEAD asynchronously on live desktop so clicking files in Explorer never waits on a git subprocess
            if (isLiveDesktop && File.Exists(fullPath) && !string.IsNullOrEmpty(workspaceRoot) && !tab.IsLargeFile)
            {
                string capturedWs = workspaceRoot;
                _ = Task.Run(() =>
                {
                    string head = LlmHarnessAndAgentEngine.GetGitQuickDiffBaseline(capturedWs, fullPath); // gutter = working tree vs index
                    if (head != null)
                    {
                        MainUi.Post(() =>
                        {
                            tab.GitHeadContent = head;
                            tab.RefreshGutterDiff();
                            if (ReferenceEquals(activeTab, tab))
                                PrimaryEditor?.Canvas?.InvalidateVisual();
                        });
                    }
                });
            }

            return tab;
        }

        public EditorTabBuffer CreateNewUntitledTab()
        {
            // VS Code: "Untitled-N" (no extension); the language follows the workspace's main language, not a fixed ".cs".
            string name = UntitledFileDefaults.NextUntitledName(openTabs.Select(t => t.FileName));
            var tab = new EditorTabBuffer
            {
                FilePath = "",
                RelativePath = name,
                FileName = name,
                Language = UntitledFileDefaults.DetectWorkspaceExtension(workspaceRoot, workspaceFiles),
                Content = "",
                SavedContent = "",
                EolSequence = settings != null ? settings.EffectiveNewFileEol : (Environment.NewLine == "\n" ? "\n" : "\r\n"),
                WordWrap = settings.WordWrap,
                IsDirty = false,
                IsUntitled = true,
                IsPreviewTab = false
            };
            tab.SyncLinesFromContent();
            openTabs.Add(tab);
            ActivateTab(tab);
            return tab;
        }

        public void ActivateTab(EditorTabBuffer tab)
        {
            SweepClosedLargeFileTabs();
            OnEditorFocusLeaving(activeTab, tab);
            // Remember where the caret was in the editor being left so Back returns there (not to where it was opened).
            if (!suppressNavRecord && !ReferenceEquals(activeTab, tab)) CaptureCurrentNavPosition();
            activeTab = tab;
            if (tab != null) editorMru.Touch(tab); // per-group MRU (Ctrl+Tab order, focus after close)
            if (tab != null)
            {
                PrimaryEditor.LoadBuffer(tab);
                if (isEditorSplit && SplitEditor.CurrentBuffer == null)
                    SplitEditor.LoadBuffer(tab);
                ExplorerTree.ActiveEditorFilePath = tab.FilePath ?? "";
                if (!string.IsNullOrEmpty(tab.FilePath)) RevealFileInExplorer(tab.FilePath);
                ExplorerTree.InvalidateVisual();
                RecordNavigationHistory(tab.FilePath, tab.CursorLine + 1);
            }
            else
            {
                PrimaryEditor.ShowWelcomeScreen();
                ExplorerTree.ActiveEditorFilePath = "";
                ExplorerTree.InvalidateVisual();
            }

            RefreshTabStrip();
            RefreshOpenEditorsSection();
            RefreshOutlineAndProblems(tab);
            RebuildContextPillsBar();
            UpdateWindowTitle();
            UpdateStatusBar();
            LspOnTabActivated(tab);
        }

        public void OpenWelcomeTab()
        {
            showWelcomeTab = true;
            PrimaryEditor.WelcomeEnabled = true;
            ActivateTab(null);
        }

        public bool IsWelcomeTabOpen => showWelcomeTab;

        public void CloseWelcomeTab()
        {
            showWelcomeTab = false;
            PrimaryEditor.WelcomeEnabled = false;
            if (activeTab == null && openTabs.Count > 0)
                ActivateTab(editorMru.MostRecentOther(openTabs, null) ?? openTabs[openTabs.Count - 1]);
            else
            {
                if (activeTab == null) PrimaryEditor.ShowWelcomeScreen(); // now the empty-editor watermark
                RefreshTabStrip();
            }
            UpdateWindowTitle();
        }

        private void ReleaseClosedTabReferences(EditorTabBuffer tab)
        {
            if (tab == null) return;
            bool wasLarge = (tab.Content != null && tab.Content.Length > 64 * 1024) || (tab.Lines != null && tab.Lines.Count > 2000) || tab.IsLargeFile || tab.IsLargeFileViewer;
            editorMru.Remove(tab);
            pendingAutoSave.Remove(tab);
            pendingHotExitBackups.Remove(tab);
            if (pendingHotExitBackups.Count == 0) hotExitBackupTimer?.Stop();
            tabDirtyDots.Remove(tab);
            tabCloseButtons.Remove(tab);
            tabTitleBlocks.Remove(tab);
            if (!string.IsNullOrEmpty(tab.FilePath))
                ExplorerTree?.ProblemCountByFullPath?.Remove(tab.FilePath);
            tab.ExtraCaretsForUndo = null;
            if (ReferenceEquals(pendingDebouncedBuffer, tab)) pendingDebouncedBuffer = null;
            if (ReferenceEquals(lastRenderedTabRef, tab)) lastRenderedTabRef = null;
            if (ReferenceEquals(lastPolledBuffer, tab)) lastPolledBuffer = null;
            if (ReferenceEquals(httpDocBuffer, tab)) { httpDocBuffer = null; httpDoc = null; httpLensCache.Clear(); }
            if (ReferenceEquals(pendingMarkdownBuffer, tab)) pendingMarkdownBuffer = null;
            if (ReferenceEquals(lastDebugDecoratedTab, tab)) lastDebugDecoratedTab = null;
            if (ReferenceEquals(hunkPopupBuffer, tab)) hunkPopupBuffer = null;
            if (ReferenceEquals(focusedEditorBufferForAutoSave, tab)) focusedEditorBufferForAutoSave = null;
            if (ReferenceEquals(savedSymbolPreviewState.Tab, tab)) savedSymbolPreviewState = (null, 0, 0, 0);
            if (isEditorSplit && ReferenceEquals(SplitEditor?.CurrentBuffer, tab))
            {
                var fallback = openTabs.FirstOrDefault(t => !ReferenceEquals(t, tab));
                if (fallback != null)
                    SplitEditor.LoadBuffer(fallback);
                else
                    ToggleSplitEditor();
            }
            PrimaryEditor?.ReleaseBufferReferences(tab);
            SplitEditor?.ReleaseBufferReferences(tab);
            LspOnTabClosed(tab);
            if (wasLarge) ProcessMemoryTrimmer.NotifyLargeFree();
        }

        private readonly Dictionary<string, (int Line, int Col, int ScrollTop)> closedTabStates =
            new Dictionary<string, (int Line, int Col, int ScrollTop)>(StringComparer.OrdinalIgnoreCase);

        private void RecordClosedTabHistory(EditorTabBuffer tab)
        {
            if (tab == null || string.IsNullOrEmpty(tab.FilePath) || !File.Exists(tab.FilePath)) return;
            if (closedTabHistory.Count >= 64)
            {
                var recent = closedTabHistory.Take(32).Reverse().ToList();
                closedTabHistory.Clear();
                foreach (var p in recent) closedTabHistory.Push(p);
            }
            closedTabHistory.Push(tab.FilePath);
            if (closedTabStates.Count >= 64) closedTabStates.Clear();
            closedTabStates[tab.FilePath] = (tab.CursorLine, tab.CursorCol, tab.ScrollTopLine);
        }

        public bool CloseTab(EditorTabBuffer tab, bool forceWithoutPrompt = false)
        {
            if (tab == null) return true;
            if (!forceWithoutPrompt && UntitledFileDefaults.NeedsSavePrompt(tab))
            {
                if (!ConfirmSaveOrDiscardDirtyTabs(new[] { tab }, () => { if (openTabs.Contains(tab)) CloseTab(tab, forceWithoutPrompt: true); }))
                    return false;
            }
            else if (forceWithoutPrompt)
            {
                HotExitService.DeleteBackup(workspaceRoot, tab);
            }

            RecordClosedTabHistory(tab);

            int idx = openTabs.IndexOf(tab);
            openTabs.Remove(tab);
            var nextMru = editorMru.MostRecentOther(openTabs, tab);
            if (tab.OnClosed != null)
            {
                var cb = tab.OnClosed;
                tab.OnClosed = null;
                try { cb(); } catch { }
            }
            ReleaseClosedTabReferences(tab);
            SaveWorkspaceSession();
            SweepClosedLargeFileTabs();

            if (ReferenceEquals(activeTab, tab))
            {
                if (openTabs.Count > 0)
                {
                    // VS Code (workbench.editor.focusRecentEditorAfterClose): the most recently used editor takes over.
                    int nextIdx = Math.Max(0, Math.Min(openTabs.Count - 1, idx));
                    ActivateTab(nextMru ?? openTabs[nextIdx]);
                }
                else
                {
                    ActivateTab(null);
                }
            }
            else
            {
                RefreshTabStrip();
                RefreshOpenEditorsSection();
            }
            return true;
        }

        public void ReopenClosedTab()
        {
            while (closedTabHistory.Count > 0)
            {
                string path = closedTabHistory.Pop();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                if (openTabs.Any(t => string.Equals(t.FilePath, path, PathKeyComparison))) continue;
                var reopened = OpenFileInTab(path, preview: false);
                if (reopened != null && closedTabStates.TryGetValue(path, out var st))
                {
                    reopened.CursorLine = Math.Max(0, Math.Min(reopened.Lines.Count - 1, st.Line));
                    reopened.CursorCol = Math.Max(0, Math.Min((reopened.Lines[reopened.CursorLine] ?? "").Length, st.Col));
                    reopened.ScrollTopLine = Math.Max(0, Math.Min(reopened.Lines.Count - 1, st.ScrollTop));
                    PrimaryEditor?.Canvas?.InvalidateVisual();
                    UpdateStatusBar();
                }
                return;
            }
        }

        public bool SaveActiveTab()
        {
            if (activeTab == null) return false;
            if (TryFormatThenSave(activeTab)) return true;
            return SaveBufferToDisk(activeTab);
        }

        public void SaveAllTabs()
        {
            foreach (var tab in openTabs.ToList())
            {
                if (tab.IsDirty)
                {
                    if (!TryFormatThenSave(tab))
                        SaveBufferToDisk(tab);
                }
            }
        }

        public bool SaveBufferToDisk(EditorTabBuffer tab)
        {
            return SaveBufferToDisk(tab, forceOverwriteConflict: false, forceOverwriteReadOnly: false);
        }

        public bool SaveBufferToDisk(EditorTabBuffer tab, bool forceOverwriteConflict)
        {
            return SaveBufferToDisk(tab, forceOverwriteConflict, forceOverwriteReadOnly: false);
        }

        public bool SaveBufferToDisk(EditorTabBuffer tab, bool forceOverwriteConflict, bool forceOverwriteReadOnly)
        {
            if (tab == null) return false;
            if (tab.IsLargeFileViewer) { SetStatusMessage($"{tab.FileName} is open read-only in the large-file viewer and cannot be saved."); return false; }
            if (tab.IsReadOnlyDiffPreview) { SetStatusMessage($"{tab.FileName} is open in read-only diff preview and cannot be saved."); return false; }
            if (string.IsNullOrWhiteSpace(tab.FilePath) && AvaloniaTerminalEmulatorControl.IsDesktopRuntime && StorageProvider != null)
            {
                // Untitled: ask where to save it (VS Code) instead of silently writing "Untitled-1" somewhere.
                _ = PromptSaveAsAsync(tab);
                return false;
            }
            if (string.IsNullOrWhiteSpace(tab.FilePath))
            {
                HotExitService.DeleteBackup(workspaceRoot, tab);
                string dir = !string.IsNullOrEmpty(workspaceRoot) && Directory.Exists(workspaceRoot)
                    ? workspaceRoot
                    : Path.GetTempPath();
                tab.FilePath = Path.Combine(dir, UntitledFileDefaults.SuggestSaveFileName(tab, workspaceRoot, workspaceFiles));
                tab.FileName = Path.GetFileName(tab.FilePath);
                tab.IsUntitled = false;
            }
            else if (!forceOverwriteConflict && tab.IsDirty && (tab.HasExternalDiskConflict || tab.HasDiskModifiedExternally(out _)))
            {
                tab.HasExternalDiskConflict = true;
                RecordConflictNotification(
                    $"Failed to save '{tab.FileName}': The content of the file is newer.",
                    new[] { "Save As", "Overwrite", "Compare" });
                if (SaveConflictDecisionOverride != null)
                {
                    var decision = SaveConflictDecisionOverride(tab);
                    if (decision == ExternalConflictAction.Overwrite)
                    {
                        // proceed to overwrite
                    }
                    else if (decision == ExternalConflictAction.SaveAs && !string.IsNullOrEmpty(SaveConflictSaveAsPath))
                    {
                        HotExitService.DeleteBackup(workspaceRoot, tab);
                        tab.FilePath = Path.GetFullPath(SaveConflictSaveAsPath);
                        tab.FileName = Path.GetFileName(tab.FilePath);
                        tab.RelativePath = !string.IsNullOrEmpty(workspaceRoot) ? LlmHarnessAndAgentEngine.GetRelativePath(workspaceRoot, tab.FilePath) : tab.FileName;
                        tab.Language = Path.GetExtension(tab.FilePath).TrimStart('.').ToLowerInvariant();
                        tab.HasExternalDiskConflict = false;
                    }
                    else if (decision == ExternalConflictAction.Compare)
                    {
                        OpenDiskConflictDiff(tab);
                        return false;
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    ShowWorkbenchNotification(
                        $"save-conflict:{tab.FilePath}",
                        "error",
                        $"Failed to save '{tab.FileName}': The content of the file is newer.",
                        "Overwrite",
                        () => SaveBufferToDisk(tab, forceOverwriteConflict: true));
                    return false;
                }
            }

            try
            {
                bool isDiskReadOnly = !string.IsNullOrEmpty(tab.FilePath) && File.Exists(tab.FilePath) &&
                                      (File.GetAttributes(tab.FilePath) & FileAttributes.ReadOnly) != 0;
                if ((tab.IsReadOnly || isDiskReadOnly) && !forceOverwriteReadOnly)
                {
                    throw new UnauthorizedAccessException("File is read-only. Select 'Overwrite' to make it writable.");
                }
                if (forceOverwriteReadOnly)
                {
                    tab.IsReadOnly = false;
                    if (!string.IsNullOrEmpty(tab.FilePath) && File.Exists(tab.FilePath))
                    {
                        var attrs = File.GetAttributes(tab.FilePath);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(tab.FilePath, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                string resolvedTarget = !string.IsNullOrEmpty(tab.FilePath) ? EditorTabBuffer.ResolveSymlinkTargetPath(tab.FilePath) : null;
                if (!string.IsNullOrEmpty(tab.FilePath))
                {
                    lock (internalSaveTimestamps)
                    {
                        DateTime now = DateTime.UtcNow;
                        internalSaveTimestamps[tab.FilePath] = now;
                        internalSaveInFlightPaths.Add(tab.FilePath);
                        if (!string.IsNullOrEmpty(resolvedTarget))
                        {
                            internalSaveTimestamps[resolvedTarget] = now;
                            internalSaveInFlightPaths.Add(resolvedTarget);
                        }
                    }
                }
                ApplySaveParticipants(tab);
                tab.SyncContentFromLines();
                var agentSave = BeginAgentTrackedSave(tab);
                try
                {
                    tab.WriteFilePreservingMetadata(tab.FilePath);
                    tab.SavedContent = tab.Content;
                    tab.RecordDiskBaseline(tab.FilePath);
                    if (!string.IsNullOrEmpty(tab.FilePath))
                    {
                        lock (internalSaveTimestamps)
                        {
                            DateTime now = DateTime.UtcNow;
                            internalSaveTimestamps[tab.FilePath] = now;
                            if (!string.IsNullOrEmpty(resolvedTarget)) internalSaveTimestamps[resolvedTarget] = now;
                        }
                    }
                }
                finally
                {
                    lock (internalSaveTimestamps)
                    {
                        if (!string.IsNullOrEmpty(tab.FilePath)) internalSaveInFlightPaths.Remove(tab.FilePath);
                        if (!string.IsNullOrEmpty(resolvedTarget)) internalSaveInFlightPaths.Remove(resolvedTarget);
                    }
                }
                EndAgentTrackedSave(agentSave, tab);
                tab.PreDiffContent = null;
                tab.DiffHunks?.Clear();
                tab.SyncProposedDiffProjection();
                tab.IsDirty = false;
                tab.IsPreviewTab = false;
                tab.IsDeletedOnDisk = false;
                tab.HasExternalDiskConflict = false;
                pendingHotExitBackups.Remove(tab);
                if (pendingHotExitBackups.Count == 0) hotExitBackupTimer?.Stop();
                HotExitService.DeleteBackup(workspaceRoot, tab);
                tab.RefreshGutterDiff();
                if (isEditorSplit)
                {
                    if (ReferenceEquals(PrimaryEditor?.CurrentBuffer, tab)) PrimaryEditor.Canvas.InvalidateVisual();
                    if (ReferenceEquals(SplitEditor?.CurrentBuffer, tab)) SplitEditor.Canvas.InvalidateVisual();
                }
                RefreshTabStrip();
                RefreshOpenEditorsSection();
                RefreshGitStatus();
                UpdateWindowTitle();
                UpdateStatusBar();
                SetStatusMessage($"Saved {tab.FileName}");
                LspOnSaved(tab);
                return true;
            }
            catch (Exception ex)
            {
                SetStatusMessage("Save error: " + ex.Message);
                string errMsg = $"Failed to save '{tab.FileName}': {ex.Message}";
                RecordConflictNotification(errMsg, new[] { "Retry", "Save As", "Overwrite" });
                if (SaveFailureDecisionOverride != null)
                {
                    var decision = SaveFailureDecisionOverride(tab);
                    if (decision == SaveFailureAction.Retry)
                    {
                        var prev = SaveFailureDecisionOverride;
                        SaveFailureDecisionOverride = null;
                        try { return SaveBufferToDisk(tab, forceOverwriteConflict, forceOverwriteReadOnly); }
                        finally { SaveFailureDecisionOverride = prev; }
                    }
                    if (decision == SaveFailureAction.Overwrite)
                    {
                        var prev = SaveFailureDecisionOverride;
                        SaveFailureDecisionOverride = null;
                        try { return SaveBufferToDisk(tab, forceOverwriteConflict: true, forceOverwriteReadOnly: true); }
                        finally { SaveFailureDecisionOverride = prev; }
                    }
                    if (decision == SaveFailureAction.SaveAs)
                    {
                        string saveAsTarget = !string.IsNullOrEmpty(SaveFailureSaveAsPath) ? SaveFailureSaveAsPath : SaveConflictSaveAsPath;
                        if (!string.IsNullOrEmpty(saveAsTarget))
                        {
                            HotExitService.DeleteBackup(workspaceRoot, tab);
                            tab.FilePath = Path.GetFullPath(saveAsTarget);
                            tab.FileName = Path.GetFileName(tab.FilePath);
                            tab.RelativePath = !string.IsNullOrEmpty(workspaceRoot) ? LlmHarnessAndAgentEngine.GetRelativePath(workspaceRoot, tab.FilePath) : tab.FileName;
                            tab.Language = Path.GetExtension(tab.FilePath).TrimStart('.').ToLowerInvariant();
                            tab.IsReadOnly = false;
                            tab.HasExternalDiskConflict = false;
                            var prev = SaveFailureDecisionOverride;
                            SaveFailureDecisionOverride = null;
                            try { return SaveBufferToDisk(tab, forceOverwriteConflict: true, forceOverwriteReadOnly: true); }
                            finally { SaveFailureDecisionOverride = prev; }
                        }
                    }
                }
                else
                {
                    ShowWorkbenchNotification(
                        $"save-error:{tab.FilePath}",
                        "error",
                        errMsg,
                        "Overwrite",
                        () => SaveBufferToDisk(tab, forceOverwriteConflict: true, forceOverwriteReadOnly: true));
                }
                return false;
            }
        }

        public void OpenDiskConflictDiff(EditorTabBuffer tab)
        {
            if (tab == null || string.IsNullOrEmpty(tab.FilePath) || !File.Exists(tab.FilePath)) return;
            try
            {
                string disk = EditorTabBuffer.ReadFilePreservingMetadata(tab.FilePath, settings != null && settings.AutoGuessEncoding, out var enc, out bool bom, out string eol, out bool finalNl);
                tab.PreDiffContent = InlineDiffReview.Normalize(disk ?? "");
                InlineDiffReview.Refresh(tab);
                tab.SyncProposedDiffProjection();
                if (ReferenceEquals(activeTab, tab))
                {
                    PrimaryEditor.LoadBuffer(tab);
                }
                if (isEditorSplit && ReferenceEquals(SplitEditor?.CurrentBuffer, tab))
                {
                    SplitEditor.LoadBuffer(tab);
                }
            }
            catch { }
        }

        public void RevertActiveTab()
        {
            RevertTabToDisk(activeTab);
        }

        public void RevertTabToDisk(EditorTabBuffer tab)
        {
            if (tab == null || string.IsNullOrEmpty(tab.FilePath) || !File.Exists(tab.FilePath)) return;
            if (tab.IsLargeFileViewer) return;
            tab.PushUndoSnapshot();
            tab.PreDiffContent = null;
            tab.DiffHunks?.Clear();
            tab.SyncProposedDiffProjection();
            string disk = EditorTabBuffer.ReadFilePreservingMetadata(tab.FilePath, settings != null && settings.AutoGuessEncoding, out var enc, out bool bom, out string eol, out bool finalNl);
            tab.FileEncoding = enc;
            tab.HasBom = bom;
            tab.EolSequence = eol;
            tab.HasFinalNewline = finalNl;
            tab.Content = disk;
            tab.SavedContent = disk;
            tab.RecordDiskBaseline(tab.FilePath);
            tab.SyncLinesFromContent();
            tab.IsDirty = false;
            tab.IsDeletedOnDisk = false;
            tab.HasExternalDiskConflict = false;
            pendingHotExitBackups.Remove(tab);
            if (pendingHotExitBackups.Count == 0) hotExitBackupTimer?.Stop();
            HotExitService.DeleteBackup(workspaceRoot, tab);
            tab.RefreshGutterDiff();
            if (ReferenceEquals(activeTab, tab))
                PrimaryEditor.LoadBuffer(tab);
            if (isEditorSplit && ReferenceEquals(SplitEditor?.CurrentBuffer, tab))
                SplitEditor.LoadBuffer(tab);
            RefreshTabStrip();
            RefreshOpenEditorsSection();
            UpdateWindowTitle();
            UpdateStatusBar();
            LspOnBufferModified(tab);
        }

        public void ScheduleHotExitBackup(EditorTabBuffer buf)
        {
            if (buf == null || !HotExitService.IsEnabled(settings)) return;
            if (!UntitledFileDefaults.NeedsSavePrompt(buf))
            {
                pendingHotExitBackups.Remove(buf);
                HotExitService.DeleteBackup(workspaceRoot, buf);
                return;
            }
            pendingHotExitBackups.Add(buf);
            if (hotExitBackupTimer == null)
            {
                hotExitBackupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HotExitService.DefaultDebounceDelayMs) };
                hotExitBackupTimer.Tick += (s, e) =>
                {
                    hotExitBackupTimer.Stop();
                    FlushPendingHotExitBackups();
                };
            }
            hotExitBackupTimer.Stop();
            hotExitBackupTimer.Start();
        }

        public void DrainOneShotDebounceTimers()
        {
            if (fsChangeDebounceTimer != null && fsChangeDebounceTimer.IsEnabled)
            {
                fsChangeDebounceTimer.Stop();
                fsFirstPendingUtc = DateTime.MinValue;
                FlushFsChanges();
            }
            if (statusMessageTimer != null && statusMessageTimer.IsEnabled)
            {
                statusMessageTimer.Stop();
                if (statusMessageLabel != null) statusMessageLabel.Text = "";
            }
            if (debouncedUiSyncTimer != null && debouncedUiSyncTimer.IsEnabled)
            {
                debouncedUiSyncTimer.Stop();
                pendingDebouncedBuffer = null;
            }
            FlushDevToolsDebounce();
        }

        public void FlushPendingHotExitBackups()
        {
            hotExitBackupTimer?.Stop();
            if (!HotExitService.IsEnabled(settings))
            {
                pendingHotExitBackups.Clear();
                return;
            }
            if (pendingHotExitBackups.Count == 0) return;
            foreach (var buf in pendingHotExitBackups.ToList())
            {
                int idx = openTabs.IndexOf(buf);
                if (idx >= 0 && UntitledFileDefaults.NeedsSavePrompt(buf))
                {
                    HotExitService.WriteTabBackup(workspaceRoot, buf, idx);
                }
                else
                {
                    HotExitService.DeleteBackup(workspaceRoot, buf);
                }
            }
            pendingHotExitBackups.Clear();
        }

        private void OnEditorBufferModified(EditorTabBuffer buf)
        {
            if (buf == null) return;
            if (!string.IsNullOrEmpty(buf.FilePath) || !string.IsNullOrEmpty(buf.FileName))
            {
                lastEditLocation = (!string.IsNullOrEmpty(buf.FilePath) ? buf.FilePath : buf.FileName, buf.CursorLine + 1, buf.CursorCol + 1);
            }
            if (buf.IsDirty && UntitledFileDefaults.IsEmptyUntitled(buf)) buf.IsDirty = false; // empty untitled: nothing to save (VS Code)
            LspOnBufferModified(buf);
            bool previewChanged = false;
            if (buf.IsDirty && buf.IsPreviewTab)
            {
                buf.IsPreviewTab = false;
                previewChanged = true;
            }

            bool tabMetaChanged = previewChanged ||
                                  !ReferenceEquals(lastRenderedTabRef, activeTab) ||
                                  lastRenderedTabDirty != buf.IsDirty ||
                                  lastRenderedTabPreview != buf.IsPreviewTab ||
                                  lastRenderedOpenTabCount != openTabs.Count;

            if (tabMetaChanged)
            {
                RefreshTabStrip();
                RefreshOpenEditorsSection();
                UpdateWindowTitle();
                lastRenderedTabRef = activeTab;
                lastRenderedTabDirty = buf.IsDirty;
                lastRenderedTabPreview = buf.IsPreviewTab;
                lastRenderedOpenTabCount = openTabs.Count;
            }

            RefreshChangesetBanner();
            UpdateStatusBar();
            if (isEditorSplit)
            {
                if (ReferenceEquals(PrimaryEditor?.CurrentBuffer, buf)) PrimaryEditor.Canvas?.InvalidateVisual();
                if (ReferenceEquals(SplitEditor?.CurrentBuffer, buf)) SplitEditor.Canvas?.InvalidateVisual();
            }
            if (HotExitService.IsEnabled(settings))
                ScheduleHotExitBackup(buf);

            var effAutoSave = EffectiveAutoSaveSettings;
            bool autoSaveAfterDelay = effAutoSave != null && effAutoSave.AutoSave;

            // For large files on live desktop, coalesce Outline/Problems/AutoSave/GutterDiff rebuilds via 280ms idle debounce
            if (buf.Lines != null && buf.Lines.Count > AvaloniaVirtualEditorCanvas.DeferAnalysisLineThreshold)
            {
                pendingDebouncedBuffer = buf;
                if (debouncedUiSyncTimer == null)
                {
                    debouncedUiSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
                    debouncedUiSyncTimer.Tick += (s, e) =>
                    {
                        debouncedUiSyncTimer.Stop();
                        var target = pendingDebouncedBuffer;
                        pendingDebouncedBuffer = null;
                        if (target == null) return;
                        var effTarget = EffectiveAutoSaveSettings;
                        if (effTarget != null && effTarget.AutoSave && !string.IsNullOrEmpty(target.FilePath) && File.Exists(target.FilePath))
                            ScheduleAutoSave(target);
                        if (!target.IsLargeFile)
                            target.RefreshGutterDiff();
                        if (ReferenceEquals(target, activeTab))
                            PrimaryEditor?.Canvas?.InvalidateVisual(); // gutter bars now; outline / squiggles when analyzed
                        if (isEditorSplit && ReferenceEquals(SplitEditor?.CurrentBuffer, target))
                            SplitEditor?.Canvas?.InvalidateVisual();
                        // the AST / diagnostics pass runs on the thread pool; a result for an outdated version is dropped (QA #35)
                        if (!target.IsLargeFile)
                            AnalyzeBufferSoon(target, OnBufferAnalyzed);
                    };
                }
                debouncedUiSyncTimer.Stop();
                debouncedUiSyncTimer.Start();
            }
            else
            {
                if (autoSaveAfterDelay && !string.IsNullOrEmpty(buf.FilePath) && File.Exists(buf.FilePath))
                    ScheduleAutoSave(buf);
                if (!buf.IsLargeFile && !buf.IsAnalysisCurrent)
                    LlmHarnessAndAgentEngine.AnalyzeBufferAstAndDiagnostics(buf);
                RefreshOutlineAndProblems(buf);
            }
        }

        private void RefreshChangesetBanner()
        {
            int pendingFiles = openTabs.Count(t => t.HasPendingDiff);
            if (pendingFiles > 0)
            {
                changesetSummaryText.Text = pendingFiles == 1 ? "1 file pending review" : $"{pendingFiles} files pending review";
                multiFileChangesetBar.IsVisible = true;
            }
            else
            {
                multiFileChangesetBar.IsVisible = false;
            }
            RefreshAgentTrustBanner();
        }

        private volatile EditorTabBuffer[] openTabsSnapshot = Array.Empty<EditorTabBuffer>();

        public void RefreshTabStrip()
        {
            openTabsSnapshot = openTabs.ToArray();
            if (windowClosed || tabStripStack == null || currentTheme == null) return;
            tabStripStack.Children.Clear();

            Color activeBg = AvaloniaColorHelper.ToAvColor(currentTheme.ActiveTabBg);
            Color inactiveBg = AvaloniaColorHelper.ToAvColor(currentTheme.TabBarBg);
            Color textPrimary = AvaloniaColorHelper.ToAvColor(currentTheme.TextPrimary);
            Color textSecondary = AvaloniaColorHelper.ToAvColor(currentTheme.TextSecondary);
            Color accent = AvaloniaColorHelper.ToAvColor(currentTheme.AccentPrimary);
            Color borderCol = AvaloniaColorHelper.ToAvColor(currentTheme.BorderSubtle);

            lastRenderedTabRef = activeTab;
            lastRenderedTabDirty = activeTab?.IsDirty ?? false;
            lastRenderedTabPreview = activeTab?.IsPreviewTab ?? false;
            lastRenderedOpenTabCount = openTabs.Count;
            var weakWin = new WeakReference<MainWindow>(this);
            if (showWelcomeTab) // closable like VS Code: with no files open the editor area then shows the empty watermark
            {
                bool isWelcomeActive = (activeTab == null);
                var wRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                wRow.Children.Add(new VectorIconControl { IconName = "logo", Width = 13, Height = 13, IconColor = accent });
                wRow.Children.Add(new TextBlock
                {
                    Text = "Welcome",
                    FontSize = UiTokens.FontUi,
                    Foreground = new SolidColorBrush(isWelcomeActive ? textPrimary : textSecondary),
                    VerticalAlignment = VerticalAlignment.Center
                });
                var wClose = WorkbenchStyles.IconButton("close", "Close", () => { if (weakWin.TryGetTarget(out var w)) w.CloseWelcomeTab(); }, currentTheme, 20, 14);
                WorkbenchStyles.ThemeIconButton(wClose, currentTheme, isWelcomeActive);
                wRow.Children.Add(wClose);

                var wTabBorder = new Border
                {
                    Child = wRow,
                    Height = UiTokens.TabHeight,
                    Padding = new Thickness(12, 0, 6, 0),
                    Background = new SolidColorBrush(isWelcomeActive ? activeBg : inactiveBg),
                    BorderBrush = new SolidColorBrush(isWelcomeActive ? accent : borderCol),
                    BorderThickness = isWelcomeActive ? new Thickness(0, UiTokens.TabIndicatorWidth, 0, 0) : new Thickness(0, 0, 1, 1)
                };
                wTabBorder.PointerPressed += (s, e) => { if (weakWin.TryGetTarget(out var w)) w.OpenWelcomeTab(); };
                tabStripStack.Children.Add(wTabBorder);
            }

            var disambiguatedFolders = WorkbenchParityHelper.ComputeDisambiguatedFolders(openTabs);
            tabDirtyDots.Clear();
            tabCloseButtons.Clear();
            tabTitleBlocks.Clear();

            foreach (var tab in openTabs)
            {
                var captured = tab;
                bool isActive = ReferenceEquals(captured, activeTab);

                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(AvaloniaExplorerTree.CreateSetiFileIconControl(captured.FileName, currentTheme));

                string labelText = (captured.IsPinned ? "◈ " : "") + captured.FileName + (captured.IsDeletedOnDisk ? " (deleted)" : "");
                var titleTb = new TextBlock
                {
                    Text = labelText,
                    FontSize = UiTokens.FontUi,
                    FontStyle = captured.IsPreviewTab ? FontStyle.Italic : FontStyle.Normal,
                    FontWeight = FontWeight.Normal,
                    TextDecorations = captured.IsDeletedOnDisk ? TextDecorations.Strikethrough : null,
                    Foreground = new SolidColorBrush(isActive ? textPrimary : textSecondary),
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(titleTb);
                tabTitleBlocks[captured] = titleTb;

                if (!string.IsNullOrEmpty(captured.FilePath) &&
                    disambiguatedFolders.TryGetValue(captured.FilePath, out string disambigFolder) &&
                    !string.IsNullOrEmpty(disambigFolder))
                {
                    row.Children.Add(new TextBlock
                    {
                        Text = disambigFolder,
                        FontSize = UiTokens.FontSmall,
                        FontStyle = captured.IsPreviewTab ? FontStyle.Italic : FontStyle.Normal,
                        Foreground = new SolidColorBrush(AvaloniaColorHelper.ToAvColor(currentTheme.FgMuted)),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 0, 0)
                    });
                }

                TextBlock dirtyDot = null;
                if (captured.IsDirty)
                {
                    dirtyDot = new TextBlock
                    {
                        Text = "●",
                        FontSize = 11,
                        Foreground = new SolidColorBrush(accent),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 0, 0)
                    };
                    row.Children.Add(dirtyDot);
                    tabDirtyDots[captured] = dirtyDot;
                }

                // VS Code: the close glyph shows on the active tab and on hover; a dirty tab shows its dot instead until hovered.
                var weakTab = new WeakReference<EditorTabBuffer>(captured);
                var closeBtn = WorkbenchStyles.IconButton("close", "Close (Ctrl+W)", () =>
                {
                    if (weakWin.TryGetTarget(out var w) && weakTab.TryGetTarget(out var t)) w.CloseTab(t);
                }, currentTheme, 20, 14);
                WorkbenchStyles.ThemeIconButton(closeBtn, currentTheme, isActive);
                closeBtn.IsVisible = !captured.IsDirty;
                closeBtn.Opacity = (!captured.IsDirty && isActive) ? 1 : 0;
                row.Children.Add(closeBtn);
                tabCloseButtons[captured] = closeBtn;

                var tabBorder = new Border
                {
                    Child = row,
                    Height = UiTokens.TabHeight,
                    Padding = new Thickness(12, 0, 6, 0),
                    Background = new SolidColorBrush(isActive ? activeBg : inactiveBg),
                    BorderBrush = new SolidColorBrush(isActive ? accent : borderCol),
                    BorderThickness = isActive ? new Thickness(0, UiTokens.TabIndicatorWidth, 0, 0) : new Thickness(0, 0, 1, 1)
                };
                var tabHoverBrush = new SolidColorBrush(AvaloniaColorHelper.ToAvColor(UiTokens.Hover(currentTheme, currentTheme.TabBarBg)));
                tabBorder.PointerEntered += (s, e) =>
                {
                    if (weakWin.TryGetTarget(out var w) && weakTab.TryGetTarget(out var t)) w.SetTabHoverState(t, true);
                    if (!isActive) tabBorder.Background = tabHoverBrush;
                };
                tabBorder.PointerExited += (s, e) =>
                {
                    if (weakWin.TryGetTarget(out var w) && weakTab.TryGetTarget(out var t)) w.SetTabHoverState(t, false);
                    if (!isActive) tabBorder.Background = new SolidColorBrush(inactiveBg);
                };
                tabBorder.PointerPressed += (s, e) =>
                {
                    if (!weakWin.TryGetTarget(out var w) || !weakTab.TryGetTarget(out var t)) return;
                    var props = e.GetCurrentPoint(tabBorder).Properties;
                    if (props.IsRightButtonPressed)
                    {
                        w.OpenTabContextMenu(t, tabBorder);
                        e.Handled = true;
                    }
                    else if (props.IsMiddleButtonPressed)
                    {
                        w.CloseTab(t);
                        e.Handled = true;
                    }
                    else
                    {
                        if (e.ClickCount >= 2 && t.IsPreviewTab)
                            t.IsPreviewTab = false;
                        w.ActivateTab(t);
                    }
                };
                tabStripStack.Children.Add(tabBorder);
            }
        }

        public void RefreshOpenEditorsSection()
        {
            if (windowClosed || openEditorsStack == null || currentTheme == null) return;
            openEditorsStack.Children.Clear();
            openEditorsHeaderBtn.Content = new SectionHeaderLabel((openEditorsStack.IsVisible ? "▾ " : "▸ ") + $"OPEN EDITORS ({openTabs.Count})");

            Color textPrimary = AvaloniaColorHelper.ToAvColor(currentTheme.TextPrimary);
            Color textSecondary = AvaloniaColorHelper.ToAvColor(currentTheme.TextSecondary);
            Color accent = AvaloniaColorHelper.ToAvColor(currentTheme.AccentPrimary);

            var disambiguatedFolders = WorkbenchParityHelper.ComputeDisambiguatedFolders(openTabs);
            var weakWin = new WeakReference<MainWindow>(this);
            foreach (var tab in openTabs)
            {
                var captured = tab;
                var weakTab = new WeakReference<EditorTabBuffer>(captured);
                bool isActive = ReferenceEquals(captured, activeTab);
                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("18,Auto,*,Auto"),
                    Height = 22,
                    Margin = new Thickness(8, 0, 6, 0)
                };
                // VS Code: a real close button, shown on the active row and on hover; unsaved files show a dot instead
                // until hovered. (Was a "✕" text glyph on every row that activated the editor when clicked.)
                var dirtyDot = new TextBlock
                {
                    Name = "OpenEditorDirtyDot",
                    Text = "●",
                    FontSize = 10,
                    Foreground = new SolidColorBrush(textSecondary),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                var closeBtn = WorkbenchStyles.IconButton("close", "Close (" + AvaloniaCommandPaletteOverlay.FormatShortcutForPlatform("Ctrl+W") + ")",
                    () => { if (weakWin.TryGetTarget(out var w) && weakTab.TryGetTarget(out var t)) w.CloseTab(t); }, currentTheme, 18, 12);
                closeBtn.Name = "OpenEditorCloseBtn";
                closeBtn.VerticalAlignment = VerticalAlignment.Center;
                var lead = new Grid { Width = 18 };
                lead.Children.Add(dirtyDot);
                lead.Children.Add(closeBtn);
                rowGrid.Children.Add(lead);
                void UpdateLead(bool hovered)
                {
                    bool showClose = hovered || (isActive && !captured.IsDirty);
                    closeBtn.IsVisible = showClose;
                    dirtyDot.IsVisible = !showClose && captured.IsDirty;
                }
                UpdateLead(false);
                var iconCtrl = AvaloniaExplorerTree.CreateSetiFileIconControl(captured.FileName, currentTheme, new Thickness(0, 0, 5, 0));
                Grid.SetColumn(iconCtrl, 1);
                rowGrid.Children.Add(iconCtrl);
                string disambig = (!string.IsNullOrEmpty(captured.FilePath) && disambiguatedFolders.TryGetValue(captured.FilePath, out string df) && !string.IsNullOrEmpty(df))
                    ? $" — {df}"
                    : "";
                var nameTb = new TextBlock
                {
                    Text = captured.FileName + (captured.IsDeletedOnDisk ? " (deleted)" : "") + disambig,
                    FontSize = 11.5,
                    FontStyle = captured.IsPreviewTab ? FontStyle.Italic : FontStyle.Normal,
                    FontWeight = isActive ? FontWeight.SemiBold : FontWeight.Normal,
                    TextDecorations = captured.IsDeletedOnDisk ? TextDecorations.Strikethrough : null,
                    Foreground = new SolidColorBrush(isActive ? textPrimary : textSecondary),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(nameTb, 2);
                rowGrid.Children.Add(nameTb);

                var btn = new Button
                {
                    Content = rowGrid,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(0),
                    Height = 22,
                    Background = isActive
                        ? WorkbenchStyles.B(UiTokens.ListInactiveSelection(currentTheme, currentTheme.BgSidebar))
                        : Brushes.Transparent
                };
                btn.Click += (s, e) => { if (weakWin.TryGetTarget(out var w) && weakTab.TryGetTarget(out var t)) w.ActivateTab(t); };
                btn.PointerEntered += (s, e) => UpdateLead(true);
                btn.PointerExited += (s, e) => UpdateLead(false);
                openEditorsStack.Children.Add(btn);
            }
        }

        public void RefreshOutlineAndProblems(EditorTabBuffer tab)
        {
            if (windowClosed || outlineListBox == null || problemsListBox == null || currentTheme == null) return;
            Color textPrimary = AvaloniaColorHelper.ToAvColor(currentTheme.TextPrimary);
            Color textSecondary = AvaloniaColorHelper.ToAvColor(currentTheme.TextSecondary);
            outlineListBox.Foreground = new SolidColorBrush(textPrimary);

            var symItems = new List<Control>();
            if (tab?.Symbols != null)
            {
                foreach (var s in tab.Symbols)
                {
                    symItems.Add(new LiteralTextBlock($"{s.Kind}  {s.Name}   :{s.LineNumber}")
                    {
                        FontSize = 11.5,
                        Foreground = new SolidColorBrush(textPrimary)
                    });
                }
            }
            if (symItems.Count == 0)
            {
                symItems.Add(new LiteralTextBlock("No symbols in active editor")
                {
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(textSecondary)
                });
            }
            outlineListBox.ItemsSource = symItems;

            var probItems = new List<Control>();
            int errCount = 0;
            int warnCount = 0;
            string filter = (ProblemsFilterText ?? "").Trim();
            if (tab?.Diagnostics != null)
            {
                if (!string.IsNullOrEmpty(tab.FilePath))
                {
                    ExplorerTree.ProblemCountByFullPath[tab.FilePath] = tab.Diagnostics.Count;
                    ExplorerTree.InvalidateVisual();
                }
                foreach (var d in tab.Diagnostics)
                {
                    bool isErr = string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase);
                    if (isErr) errCount++; else warnCount++;
                    string rowText = $"{(isErr ? "⊗" : "△")} [{d.Severity}] {tab.FileName}:{d.LineNumber} — {d.Message}";
                    if (!string.IsNullOrEmpty(filter) && rowText.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    var probRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
                    probRow.Children.Add(AvaloniaExplorerTree.CreateSetiFileIconControl(tab.FileName, currentTheme));
                    probRow.Children.Add(new LiteralTextBlock(rowText)
                    {
                        SetiFileName = tab.FileName,
                        SetiIsLight = currentTheme != null && currentTheme.IsLight,
                        FontFamily = new FontFamily("Cascadia Code, Consolas, Menlo, monospace"),
                        FontSize = 11.5,
                        Foreground = new SolidColorBrush(isErr ? Color.FromRgb(248, 113, 113) : Color.FromRgb(250, 204, 21)),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    probItems.Add(probRow);
                }
            }
            AppendTaskProblemsForOtherFiles(probItems, tab, ref errCount, ref warnCount);
            if (probItems.Count == 0)
            {
                probItems.Add(new LiteralTextBlock("No problems have been detected in the workspace.")
                {
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(textSecondary),
                    Margin = new Thickness(8, 6)
                });
            }
            problemsListBox.ItemsSource = probItems;
            int totalProbs = errCount + warnCount;
            btmProblemsTabBtn.Content = new LiteralTextBlock($"PROBLEMS ({totalProbs})");
            SetStatusProblems(errCount, warnCount);
        }

        public void UpdateWindowTitle()
        {
            string folderName = !string.IsNullOrEmpty(workspaceRoot)
                ? Path.GetFileName(workspaceRoot.TrimEnd('\\', '/'))
                : "";

            if (activeTab != null)
            {
                string dirtyPrefix = activeTab.IsDirty ? "● " : "";
                string deletedSuffix = activeTab.IsDeletedOnDisk ? " (deleted)" : "";
                Title = !string.IsNullOrEmpty(folderName)
                    ? $"{dirtyPrefix}{activeTab.FileName}{deletedSuffix} — {folderName} — codeLess"
                    : $"{dirtyPrefix}{activeTab.FileName}{deletedSuffix} — codeLess";
            }
            else if (!string.IsNullOrEmpty(folderName))
            {
                Title = showWelcomeTab ? $"Welcome — {folderName} — codeLess" : $"{folderName} — codeLess";
            }
            else
            {
                Title = "codeLess";
            }
            App.WindowManager?.RefreshAllWindowMenus();
        }

        public void UpdateStatusBar()
        {
            if (statusLnColBtn == null) return;
            if (activeTab != null)
            {
                statusLnColBtn.IsVisible = true;
                statusSpacesBtn.IsVisible = true;
                statusEncodingBtn.IsVisible = true;
                statusEolBtn.IsVisible = true;
                statusLanguageBtn.IsVisible = true;

                int carets = PrimaryEditor.Canvas.TotalCursorCount;
                int selectedChars = activeTab.HasSelection() ? (activeTab.GetSelectedText() ?? "").Length : 0;
                if (PrimaryEditor.Canvas.ExtraCursors != null && PrimaryEditor.Canvas.ExtraCursors.Count > 0 && activeTab.Lines != null)
                {
                    foreach (var ec in PrimaryEditor.Canvas.ExtraCursors)
                    {
                        if (!ec.HasSelection) continue;
                        int sLine = ec.AnchorLine, sCol = ec.AnchorCol, eLine = ec.Line, eCol = ec.Col;
                        if (sLine > eLine || (sLine == eLine && sCol > eCol))
                        {
                            int tl = sLine; sLine = eLine; eLine = tl;
                            int tc = sCol; sCol = eCol; eCol = tc;
                        }
                        sLine = Math.Max(0, Math.Min(activeTab.Lines.Count - 1, sLine));
                        eLine = Math.Max(0, Math.Min(activeTab.Lines.Count - 1, eLine));
                        if (sLine == eLine)
                        {
                            string ln = activeTab.Lines[sLine] ?? "";
                            int sc = Math.Max(0, Math.Min(ln.Length, sCol));
                            int ecCol = Math.Max(0, Math.Min(ln.Length, eCol));
                            selectedChars += Math.Max(0, ecCol - sc);
                        }
                        else
                        {
                            string firstLn = activeTab.Lines[sLine] ?? "";
                            selectedChars += Math.Max(0, firstLn.Length - Math.Max(0, Math.Min(firstLn.Length, sCol))) + 1;
                            for (int ml = sLine + 1; ml < eLine; ml++)
                                selectedChars += (activeTab.Lines[ml] ?? "").Length + 1;
                            string lastLn = activeTab.Lines[eLine] ?? "";
                            selectedChars += Math.Max(0, Math.Min(lastLn.Length, eCol));
                        }
                    }
                }
                int effTabSize = (activeTab.CustomTabSize.HasValue && activeTab.CustomTabSize.Value > 0)
                    ? activeTab.CustomTabSize.Value
                    : Math.Max(1, settings?.TabSize ?? 4);
                string curLineText = (activeTab.Lines != null && activeTab.CursorLine >= 0 && activeTab.CursorLine < activeTab.Lines.Count)
                    ? (activeTab.Lines[activeTab.CursorLine] ?? "")
                    : "";
                int clampedCol = Math.Max(0, Math.Min(activeTab.CursorCol, curLineText.Length));
                int visualCol1 = EditorTextLayout.VisualColumn(curLineText, clampedCol, effTabSize) + 1;
                statusLnColBtn.Content = new LiteralTextBlock(WorkbenchParityHelper.FormatStatusLnCol(activeTab.CursorLine + 1, visualCol1, selectedChars, carets));
                statusSpacesBtn.Content = new LiteralTextBlock(StatusIndentationText);
                statusEncodingBtn.Content = new LiteralTextBlock(activeTab.StatusEncodingDisplayName);
                statusEolBtn.Content = new LiteralTextBlock(activeTab.EolLabel);
                statusLanguageBtn.Content = new LiteralTextBlock(MapLanguageDisplayName(activeTab.Language));
            }
            else
            {
                statusLnColBtn.IsVisible = false;
                statusSpacesBtn.IsVisible = false;
                statusEncodingBtn.IsVisible = false;
                statusEolBtn.IsVisible = false;
                statusLanguageBtn.IsVisible = false;

                statusLnColBtn.Content = new LiteralTextBlock("");
                statusSpacesBtn.Content = new LiteralTextBlock("");
                statusEncodingBtn.Content = new LiteralTextBlock("");
                statusEolBtn.Content = new LiteralTextBlock("");
                statusLanguageBtn.Content = new LiteralTextBlock("");
            }
            statusAiModelBtn.Content = new LiteralTextBlock($"✦ {settings.ActiveModel}");
            UpdateDebugStatusItems();
            UpdateLspStatusItem();
        }

        public static string MapLanguageDisplayName(string ext)
        {
            switch ((ext ?? "").TrimStart('.').ToLowerInvariant())
            {
                case "cs": return "C#";
                case "py": return "Python";
                case "js": return "JavaScript";
                case "jsx": return "JavaScript React";
                case "ts": return "TypeScript";
                case "tsx": return "TypeScript React";
                case "rs": return "Rust";
                case "json": return "JSON";
                case "md": return "Markdown";
                case "ps1": return "PowerShell";
                case "sh":
                case "zsh": return "Shell Script";
                case "html": return "HTML";
                case "css": return "CSS";
                case "yaml":
                case "yml": return "YAML";
                default: return string.IsNullOrEmpty(ext) ? "Plain Text" : ext.ToUpperInvariant();
            }
        }

        public string GetTabTitleText(EditorTabBuffer tab)
        {
            if (tab != null && tabTitleBlocks.TryGetValue(tab, out var tb) && tb != null)
                return tb.Text ?? "";
            return "";
        }

        public bool IsTabTitleStrikethrough(EditorTabBuffer tab)
        {
            if (tab != null && tabTitleBlocks.TryGetValue(tab, out var tb) && tb != null)
                return tb.TextDecorations != null && tb.TextDecorations.Count > 0;
            return false;
        }

        public void ToggleActiveTabEol()
        {
            if (activeTab == null) return;
            activeTab.EolSequence = activeTab.EolSequence == "\n" ? "\r\n" : "\n";
            activeTab.IsDirty = true;
            UpdateStatusBar();
            RefreshTabStrip();
        }

        public void SetStatusMessage(string msg)
        {
            ApplyStatusMessage(msg);
        }

        /// <summary>Output panel cap: beyond this the oldest lines are dropped (long installs / task logs grew the
        /// TextBox, and every append copied and re-laid-out the whole text).</summary>
        public const int OutputPanelMaxChars = 256 * 1024;

        public void AppendOutputLog(string line)
        {
            if (outputStreamBox == null) return;
            outputStreamBox.Text = AppendCappedLog(outputStreamBox.Text, line, OutputPanelMaxChars);
        }

        /// <summary>Appends a line; past <paramref name="maxChars"/> trims to three quarters of it at a line start.</summary>
        public static string AppendCappedLog(string text, string line, int maxChars)
        {
            string next = (text ?? "") + (line ?? "") + "\n";
            if (next.Length <= maxChars) return next;
            int cut = next.Length - maxChars * 3 / 4;
            int nl = next.IndexOf('\n', cut);
            return nl >= 0 && nl + 1 < next.Length ? next.Substring(nl + 1) : next.Substring(cut);
        }
    }
}
