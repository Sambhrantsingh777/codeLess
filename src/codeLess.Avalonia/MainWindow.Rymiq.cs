using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Rymiq AI in the Avalonia workbench: account panel (activity bar "Accounts &amp; BYOK Providers"), status-bar item,
    /// tier picker in the chat composer, inline sign-in prompt, error actions (Upgrade / Switch to Economy / Sign in),
    /// inline suggestions (ghost text) wiring and the rymiq.* / editor.action.inlineSuggest.* commands.
    /// Everything shown about the account (plan, usage, tier labels, availability) comes from the server snapshot via
    /// <see cref="RymiqAccountView"/>; nothing here decides plans, prices, quotas or routing.
    /// Account events are subscribed only while the window is open (Opened / Closed), never in the constructor.
    /// </summary>
    public partial class MainWindow
    {
        public const string RymiqAccountDialogId = "rymiq-account";

        private RymiqAccountService rymiqAccountOverride;
        private RymiqAccountService rymiqSubscribed;
        private bool rymiqInitialized;
        private bool rymiqWindowOpen;
        private Button statusRymiqBtn;
        private Border rymiqToast;
        private ContentControl rymiqPanelHost;
        private Border chatRymiqSignInBar;
        private bool suppressChatModelChange;
        private InlineCompletionService inlineCompletions;
        private readonly RateGate inlineFailureGate = new RateGate(TimeSpan.FromMinutes(1));
        private Func<InlineCompletionContext, ByokVendor, CancellationToken, Task<string>> inlineProviderOverride;
        private static int sharedRymiqRestoreStarted;

        /// <summary>
        /// The account that authenticates the "rymiq" vendor for this window: a test-injected one, else the engine's,
        /// else the process-wide <see cref="RymiqAccountService.Shared"/> (creating it touches neither network nor keychain).
        /// </summary>
        public RymiqAccountService RymiqAccount
        {
            get => rymiqAccountOverride ?? (aiEngine != null ? aiEngine.RymiqAccount : RymiqAccountService.Shared);
            set
            {
                rymiqAccountOverride = value;
                if (value != null && aiEngine != null) aiEngine.RymiqAccount = value;
                if (rymiqWindowOpen) { SubscribeRymiq(); OnRymiqAccountChanged(); }
            }
        }

        /// <summary>The window's inline completion service (null until the first edit that could use it). Test hook.</summary>
        public InlineCompletionService InlineCompletions => inlineCompletions;

        /// <summary>Tests: replaces the inline provider call (applied now and when the service is created).</summary>
        public Func<InlineCompletionContext, ByokVendor, CancellationToken, Task<string>> InlineCompletionProviderOverride
        {
            get => inlineProviderOverride;
            set { inlineProviderOverride = value; if (inlineCompletions != null) inlineCompletions.ProviderOverride = value; }
        }

        /// <summary>Tests: opens Manage plan / Upgrade URLs instead of the system browser.</summary>
        public Action<string> RymiqUrlOpenerForTests { get; set; }

        /// <summary>Last inline-suggestion failure shown in the status bar ("" = none). Test hook.</summary>
        public string LastInlineFailureStatus { get; private set; } = "";

        /// <summary>Text of the visible Rymiq notification ("" when none). Test hook.</summary>
        public string RymiqNotificationText
        {
            get
            {
                if (rymiqToast == null || rymiqToast.Parent == null) return "";
                foreach (var tb in rymiqToast.GetLogicalDescendants().OfType<TextBlock>()) if (!string.IsNullOrEmpty(tb.Text)) return tb.Text;
                return "";
            }
        }

        /// <summary>Labels of the visible Rymiq notification's buttons. Test hook.</summary>
        public List<string> RymiqNotificationActions =>
            rymiqToast == null || rymiqToast.Parent == null ? new List<string>()
                : rymiqToast.GetLogicalDescendants().OfType<Button>().Select(b => b.Content as string).Where(s => !string.IsNullOrEmpty(s)).ToList();

        /// <summary>Index of the active provider (stored as a name or an id) in the composer's provider names.</summary>
        private int ChatProviderIndex(List<string> names)
        {
            string active = settings?.ActiveProvider ?? "";
            int i = names.FindIndex(n => string.Equals(n, active, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) return i;
            string norm = StudioSettings.NormalizeProviderId(active);
            return names.FindIndex(n => string.Equals(StudioSettings.NormalizeProviderId(n), norm, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Selects the composer's AI provider by name or id (tests, commands): models, sign-in prompt and status follow.</summary>
        public void SelectChatProvider(string nameOrId)
        {
            settings.ActiveProvider = nameOrId;
            SyncChatProviderCombo();
            OnRymiqAccountChanged();
        }

        /// <summary>After Settings changed the provider: the composer follows (provider, models, sign-in prompt).</summary>
        private void SyncChatProviderCombo()
        {
            if (chatProviderCombo == null) return;
            var names = (chatProviderCombo.ItemsSource as System.Collections.IEnumerable)?.Cast<object>().Select(o => o?.ToString() ?? "").ToList() ?? new List<string>();
            int idx = ChatProviderIndex(names);
            if (idx >= 0 && chatProviderCombo.SelectedIndex != idx)
            {
                string keep = settings.ActiveModel;
                chatProviderCombo.SelectedIndex = idx; // SelectionChanged repopulates the models
                if (!string.IsNullOrEmpty(keep) && settings.ActiveModel != keep && !ActiveProviderIsRymiq) { settings.ActiveModel = keep; PopulateModelsForActiveProvider(); }
            }
            else PopulateModelsForActiveProvider();
        }

        private bool ActiveProviderIsRymiq =>
            string.Equals(StudioSettings.NormalizeProviderId(settings?.ActiveProvider), RymiqEndpoints.VendorId, StringComparison.OrdinalIgnoreCase);

        // ------------------------------------------------------------------ lifecycle

        private void InitRymiq()
        {
            if (rymiqInitialized) return;
            rymiqInitialized = true;
            if (PrimaryEditor != null) PrimaryEditor.InlineCompletionsFactory = GetOrCreateInlineCompletions;
            if (SplitEditor != null) SplitEditor.InlineCompletionsFactory = GetOrCreateInlineCompletions;
            Opened += (s, e) =>
            {
                rymiqWindowOpen = true;
                SubscribeRymiq();
                StartRymiqConfigureAndRestore();
                OnRymiqAccountChanged();
            };
            Closed += (s, e) =>
            {
                rymiqWindowOpen = false;
                UnsubscribeRymiq();
                try { inlineCompletions?.Dispose(); } catch { }
            };
        }

        /// <summary>Configure (base URL from settings) and restore the saved session, off the UI thread.</summary>
        private void StartRymiqConfigureAndRestore()
        {
            if (rymiqAccountOverride != null) return; // injected accounts (tests) keep their own server
            var s = settings;
            bool restore = AvaloniaTerminalEmulatorControl.IsDesktopRuntime && Interlocked.Exchange(ref sharedRymiqRestoreStarted, 1) == 0;
            _ = Task.Run(async () =>
            {
                try
                {
                    var acct = RymiqAccountService.Shared;
                    acct.Configure(s);
                    if (restore) await acct.RestoreSessionAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }

        /// <summary>Settings were applied: base URL may have changed, the ghost-text toggle may be off.</summary>
        private void ApplyRymiqSettings()
        {
            if (rymiqAccountOverride == null)
            {
                var s = settings;
                _ = Task.Run(() => { try { RymiqAccountService.Shared.Configure(s); } catch { } });
            }
            if (!settings.EnableInlineGhostText) HideAllInlineSuggestions();
            inlineCompletions?.ResetCooldown();
            SyncChatProviderCombo();
            OnRymiqAccountChanged();
        }

        private void SubscribeRymiq()
        {
            var acct = RymiqAccount;
            if (ReferenceEquals(acct, rymiqSubscribed)) return;
            UnsubscribeRymiq();
            rymiqSubscribed = acct;
            acct.StateChanged += OnRymiqStateChangedAnyThread;
            acct.SignInPromptReady += OnRymiqPromptReadyAnyThread;
            acct.SignedOut += OnRymiqSignedOutAnyThread;
            acct.UsageUpdated += OnRymiqUsageUpdatedAnyThread;
        }

        private void UnsubscribeRymiq()
        {
            var acct = rymiqSubscribed;
            if (acct == null) return;
            rymiqSubscribed = null;
            acct.StateChanged -= OnRymiqStateChangedAnyThread;
            acct.SignInPromptReady -= OnRymiqPromptReadyAnyThread;
            acct.SignedOut -= OnRymiqSignedOutAnyThread;
            acct.UsageUpdated -= OnRymiqUsageUpdatedAnyThread;
        }

        private void OnRymiqStateChangedAnyThread(object sender, RymiqStateChangedEventArgs e)
        {
            if (windowClosed) return;
            MainUi.Post(OnRymiqAccountChanged);
        }

        private void OnRymiqPromptReadyAnyThread(object sender, RymiqSignInPrompt e)
        {
            if (windowClosed) return;
            MainUi.Post(OnRymiqAccountChanged);
        }

        private void OnRymiqUsageUpdatedAnyThread(object sender, EventArgs e)
        {
            if (windowClosed) return;
            MainUi.Post(OnRymiqAccountChanged);
        }

        private void OnRymiqSignedOutAnyThread(object sender, RymiqSignedOutEventArgs e)
        {
            if (windowClosed) return;
            string notice = RymiqAccountView.SignedOutNotice(e);
            MainUi.Post(() =>
            {
                if (windowClosed) return;
                OnRymiqAccountChanged();
                if (notice != null)
                    ShowRymiqNotification("warning", notice, new[] { ("Sign In", (Action)StartRymiqSignIn) });
            });
        }

        /// <summary>UI thread: re-renders everything that shows account state.</summary>
        private void OnRymiqAccountChanged()
        {
            if (windowClosed) return;
            UpdateRymiqStatusItem();
            RefreshRymiqAccountPanel();
            RefreshChatRymiqSignInBar();
            if (ActiveProviderIsRymiq && chatModelCombo != null) PopulateModelsForActiveProvider();
            if (RymiqAccount.IsSignedIn) inlineCompletions?.ResetCooldown();
            rymiqSettingsHooks?.RaiseChanged();
        }

        private RymiqSettingsHooks rymiqSettingsHooks;

        /// <summary>Rymiq AI rows of the Settings dialog: account (sign in / out with the code inline) and tier.</summary>
        private RymiqSettingsHooks BuildRymiqSettingsHooks()
        {
            var acct = RymiqAccount;
            rymiqSettingsHooks = new RymiqSettingsHooks
            {
                Account = acct,
                CurrentTier = CurrentRymiqTier(),
                SignIn = () => StartRymiqSignInCore(false),
                SignOut = RymiqSignOut,
                CancelSignIn = () => acct.CancelSignIn()
            };
            return rymiqSettingsHooks;
        }

        // ------------------------------------------------------------------ status bar

        private Button BuildRymiqStatusItem()
        {
            statusRymiqBtn = MakeStatusBarItem("", ShowRymiqAccountPanel);
            statusRymiqBtn.Name = "StatusRymiqItem";
            statusRymiqBtn.IsVisible = false;
            return statusRymiqBtn;
        }

        /// <summary>Status-bar text ("" when hidden). Test hook.</summary>
        public string RymiqStatusItemText =>
            statusRymiqBtn != null && statusRymiqBtn.IsVisible ? (statusRymiqBtn.Content as TextBlock)?.Text ?? "" : "";

        /// <summary>Status-bar tooltip. Test hook.</summary>
        public string RymiqStatusItemTooltip => statusRymiqBtn == null ? "" : ToolTip.GetTip(statusRymiqBtn) as string ?? "";

        private void UpdateRymiqStatusItem()
        {
            if (statusRymiqBtn == null) return;
            var snap = RymiqAccount.GetSnapshot();
            string text = RymiqAccountView.StatusBarText(snap, ActiveProviderIsRymiq);
            statusRymiqBtn.IsVisible = text != null;
            if (text == null) return;
            if (statusRymiqBtn.Content is TextBlock tb) tb.Text = text;
            else statusRymiqBtn.Content = new LiteralTextBlock(text) { FontSize = UiTokens.FontSmall, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(statusRymiqBtn, RymiqAccountView.StatusBarTooltip(snap));
        }

        // ------------------------------------------------------------------ account panel

        /// <summary>True while the account panel is the open modal. Test hook.</summary>
        public bool IsRymiqAccountPanelOpen => ModalHost != null && ModalHost.IsVisible && ModalHost.ActiveDialogId == RymiqAccountDialogId;

        /// <summary>"signedOut", "signingIn" or "signedIn" for the rendered panel ("" when closed). Test hook.</summary>
        public string RymiqAccountPanelState { get; private set; } = "";

        /// <summary>Every text of the account panel (labels and buttons), newline-separated. Test hook.</summary>
        public string RymiqAccountPanelText
        {
            get
            {
                if (rymiqPanelHost == null || !IsRymiqAccountPanelOpen) return "";
                var sb = new StringBuilder();
                foreach (var c in rymiqPanelHost.GetLogicalDescendants())
                {
                    if (c is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) sb.AppendLine(tb.Text);
                    else if (c is Button b && b.Content is string bs) sb.AppendLine(bs);
                }
                return sb.ToString();
            }
        }

        /// <summary>Finds a named control in the account panel (tests click its buttons).</summary>
        public Control FindRymiqPanelControl(string name) =>
            rymiqPanelHost?.GetLogicalDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);

        public void ShowRymiqAccountPanel()
        {
            rymiqPanelHost = new ContentControl { Name = "RymiqAccountPanel" };
            ModalHost.ShowModal(RymiqAccountDialogId, "Rymiq AI Account", rymiqPanelHost, 520);
            RebuildRymiqAccountPanel();
            var acct = RymiqAccount;
            if (acct.IsSignedIn)
            {
                _ = Task.Run(async () =>
                {
                    try { await acct.GetMeAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    if (!windowClosed) MainUi.Post(OnRymiqAccountChanged);
                });
            }
        }

        private void RefreshRymiqAccountPanel()
        {
            if (IsRymiqAccountPanelOpen) RebuildRymiqAccountPanel();
            else RymiqAccountPanelState = "";
        }

        private void RebuildRymiqAccountPanel()
        {
            if (rymiqPanelHost == null || currentTheme == null) return;
            var acct = RymiqAccount;
            var snap = acct.GetSnapshot();
            Control body;
            if (snap.State == RymiqAccountState.SignedIn) { body = BuildRymiqSignedInPanel(acct, snap); RymiqAccountPanelState = "signedIn"; }
            else if (snap.State == RymiqAccountState.SigningIn) { body = BuildRymiqSigningInPanel(acct); RymiqAccountPanelState = "signingIn"; }
            else { body = BuildRymiqSignedOutPanel(snap); RymiqAccountPanelState = "signedOut"; }
            rymiqPanelHost.Content = body;
        }

        private TextBlock RymiqText(string text, bool secondary = false, double size = UiTokens.FontUi, FontWeight? weight = null)
        {
            var tb = new TextBlock
            {
                Text = text ?? "",
                FontSize = size,
                TextWrapping = TextWrapping.Wrap,
                Foreground = WorkbenchStyles.B(secondary ? currentTheme.TextSecondary : currentTheme.TextPrimary)
            };
            if (weight.HasValue) tb.FontWeight = weight.Value;
            return tb;
        }

        private Button RymiqButton(string name, string text, Action onClick, bool primary)
        {
            var b = new Button { Name = name, Content = text, Padding = new Thickness(14, 4), MinHeight = UiTokens.ControlHeight, VerticalContentAlignment = VerticalAlignment.Center };
            if (primary) WorkbenchStyles.StylePrimaryButton(b, currentTheme); else WorkbenchStyles.StyleSecondaryButton(b, currentTheme);
            b.Click += (s, e) => onClick?.Invoke();
            return b;
        }

        private Control BuildRymiqSignedOutPanel(RymiqAccountSnapshot snap)
        {
            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(RymiqText("Rymiq AI", size: UiTokens.FontUi + 3, weight: FontWeight.SemiBold));
            if (snap.State == RymiqAccountState.Error && !string.IsNullOrEmpty(snap.Message))
            {
                var err = RymiqText(snap.Message);
                err.Foreground = WorkbenchStyles.B(AgentTrustColors.Warning(currentTheme));
                stack.Children.Add(err);
            }
            var signIn = RymiqButton("RymiqSignInBtn", RymiqAccountView.SignInButtonText, StartRymiqSignIn, true);
            signIn.HorizontalAlignment = HorizontalAlignment.Left;
            stack.Children.Add(signIn);
            stack.Children.Add(RymiqText(RymiqAccountView.ByokAlternativeText, secondary: true));
            var byok = new Button { Name = "RymiqByokLink", Content = "Configure BYOK providers…", Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = WorkbenchStyles.B(currentTheme.AccentPrimary), HorizontalAlignment = HorizontalAlignment.Left };
            byok.Classes.Add("flat");
            byok.Click += (s, e) => { ModalHost.CloseModal(); ShowSettingsModal(); };
            stack.Children.Add(byok);
            return stack;
        }

        private Control BuildRymiqSigningInPanel(RymiqAccountService acct)
        {
            var stack = new StackPanel { Spacing = 10 };
            var prompt = acct.PendingSignInPrompt;
            if (prompt == null || string.IsNullOrEmpty(prompt.UserCode))
            {
                stack.Children.Add(RymiqText("Starting sign-in…", secondary: true));
            }
            else
            {
                stack.Children.Add(RymiqText(RymiqAccountView.EnterCodeLabel, secondary: true));
                var code = new SelectableTextBlock
                {
                    Name = "RymiqUserCode",
                    Text = RymiqAccountView.FormatUserCode(prompt.UserCode),
                    FontFamily = new FontFamily("Cascadia Code, Consolas, Menlo, monospace"),
                    FontSize = 28,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = WorkbenchStyles.B(currentTheme.TextPrimary)
                };
                stack.Children.Add(code);
            }
            var spinRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            spinRow.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 120, Height = 4, VerticalAlignment = VerticalAlignment.Center });
            spinRow.Children.Add(RymiqText(RymiqAccountView.WaitingForBrowserText, secondary: true, size: UiTokens.FontSmall));
            stack.Children.Add(spinRow);
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            string url = prompt?.LoginUrl;
            bool hasUrl = RymiqEndpoints.IsSafeLoginUrl(url);
            string userCode = RymiqAccountView.FormatUserCode(prompt?.UserCode);
            var copyCode = RymiqButton("RymiqCopyCodeBtn", RymiqAccountView.CopyCodeButtonText, () => { if (userCode.Length > 0) _ = CopyPathToClipboardAsync(userCode); }, false);
            copyCode.IsEnabled = userCode.Length > 0;
            var copy = RymiqButton("RymiqCopyLinkBtn", "Copy sign-in link", () => { if (hasUrl) _ = CopyPathToClipboardAsync(url); }, false);
            var reopen = RymiqButton("RymiqOpenBrowserBtn", "Open browser again", () => { if (hasUrl) { var o = acct.BrowserOpener; try { o?.Invoke(url); } catch { } } }, false);
            var cancel = RymiqButton("RymiqCancelSignInBtn", "Cancel", () => acct.CancelSignIn(), false);
            copy.IsEnabled = reopen.IsEnabled = hasUrl;
            foreach (var b in new[] { copyCode, copy, reopen, cancel }) { b.Margin = new Thickness(0, 0, 8, 6); row.Children.Add(b); }
            stack.Children.Add(row);
            return stack;
        }

        private Control BuildRymiqSignedInPanel(RymiqAccountService acct, RymiqAccountSnapshot snap)
        {
            var stack = new StackPanel { Spacing = 8 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(RymiqText(RymiqAccountView.AccountTitle(snap), size: UiTokens.FontUi + 2, weight: FontWeight.SemiBold));
            if (!string.IsNullOrEmpty(snap.PlanLabel))
            {
                var accent = WorkbenchStyles.C(currentTheme.AccentPrimary);
                head.Children.Add(new Border
                {
                    Name = "RymiqPlanBadge",
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
                    BorderBrush = new SolidColorBrush(accent),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock { Text = snap.PlanLabel, FontSize = UiTokens.FontBadge + 1, Foreground = WorkbenchStyles.B(currentTheme.TextPrimary) }
                });
            }
            stack.Children.Add(head);
            string status = RymiqAccountView.PlanStatusText(snap);
            if (!string.IsNullOrEmpty(status)) stack.Children.Add(RymiqText(status, secondary: true, size: UiTokens.FontSmall));
            string period = RymiqAccountView.PeriodEndText(snap);
            if (!string.IsNullOrEmpty(period)) stack.Children.Add(RymiqText(period, secondary: true, size: UiTokens.FontSmall));

            string credits = RymiqAccountView.CreditsText(snap);
            if (!string.IsNullOrEmpty(credits))
            {
                stack.Children.Add(WorkbenchStyles.SectionLabel("Credits", currentTheme));
                stack.Children.Add(RymiqText(credits));
                double f = RymiqAccountView.CreditsFraction(snap);
                if (f >= 0) stack.Children.Add(new ProgressBar { Name = "RymiqCreditsBar", Minimum = 0, Maximum = 100, Value = f * 100, Height = 6 });
            }
            string fairUse = RymiqAccountView.DailyFairUseText(snap);
            if (!string.IsNullOrEmpty(fairUse)) stack.Children.Add(RymiqText(fairUse, secondary: true, size: UiTokens.FontSmall));

            var usage = RymiqAccountView.UsageRows(snap);
            if (usage.Count > 0)
            {
                stack.Children.Add(WorkbenchStyles.SectionLabel("Usage", currentTheme));
                foreach (var u in usage)
                {
                    var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                    g.Children.Add(RymiqText(u.Label, secondary: true, size: UiTokens.FontSmall));
                    var t = RymiqText(u.Text, size: UiTokens.FontSmall);
                    Grid.SetColumn(t, 1);
                    g.Children.Add(t);
                    stack.Children.Add(g);
                    if (u.Fraction >= 0) stack.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = u.Fraction * 100, Height = 3 });
                }
            }

            var tiers = RymiqAccountView.TierChoices(acct);
            if (tiers.Count > 0)
            {
                stack.Children.Add(WorkbenchStyles.SectionLabel("Models", currentTheme));
                string current = CurrentRymiqTier();
                foreach (var tc in tiers)
                {
                    var row = new StackPanel { Spacing = 1, Margin = new Thickness(0, 0, 0, 4) };
                    var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    line.Children.Add(RymiqText((tc.Id == current ? "✓ " : "") + tc.Label, weight: FontWeight.SemiBold));
                    var avail = RymiqText(tc.Available ? "Available" : RymiqAccountView.UpgradeHint, secondary: tc.Available, size: UiTokens.FontSmall);
                    if (!tc.Available) avail.Foreground = WorkbenchStyles.B(AgentTrustColors.Warning(currentTheme));
                    avail.VerticalAlignment = VerticalAlignment.Center;
                    line.Children.Add(avail);
                    row.Children.Add(line);
                    if (!string.IsNullOrEmpty(tc.Description)) row.Children.Add(RymiqText(tc.Description, secondary: true, size: UiTokens.FontSmall));
                    stack.Children.Add(row);
                }
            }

            string route = RymiqAccountView.LastRouteText(snap);
            if (!string.IsNullOrEmpty(route)) stack.Children.Add(RymiqText(route, secondary: true, size: UiTokens.FontSmall));
            string store = RymiqAccountView.TokenStoreText(snap);
            if (!string.IsNullOrEmpty(store)) stack.Children.Add(RymiqText(store, secondary: true, size: UiTokens.FontSmall));

            var buttons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var list = new List<Button>();
            if (!string.IsNullOrEmpty(snap.BillingUrl))
            {
                string billing = snap.BillingUrl;
                list.Add(RymiqButton("RymiqManagePlanBtn", "Manage plan", () => OpenRymiqUrl(billing), true));
            }
            list.Add(RymiqButton("RymiqRefreshBtn", "Refresh", RefreshRymiqAccount, list.Count == 0));
            list.Add(RymiqButton("RymiqSignOutBtn", "Sign out", RymiqSignOut, false));
            foreach (var b in list) { b.Margin = new Thickness(0, 0, 8, 6); buttons.Children.Add(b); }
            stack.Children.Add(buttons);
            return new ScrollViewer { Content = stack, MaxHeight = 560, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        }

        private void OpenRymiqUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var t = RymiqUrlOpenerForTests;
            if (t != null) { t(url); return; }
            RymiqEndpoints.OpenUrlInBrowser(url);
        }

        private void RefreshRymiqAccount()
        {
            var acct = RymiqAccount;
            _ = Task.Run(async () =>
            {
                string err = null;
                try { await acct.RefreshMeAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { err = ex.Message; }
                if (windowClosed) return;
                MainUi.Post(() =>
                {
                    OnRymiqAccountChanged();
                    if (err != null) SetStatusMessage("Rymiq AI: " + err);
                });
            });
        }

        // ------------------------------------------------------------------ commands

        /// <summary>rymiq.signIn: opens the account panel and starts the browser sign-in (code shown in the panel).</summary>
        public void StartRymiqSignIn() => StartRymiqSignInCore(true);

        private void StartRymiqSignInCore(bool openPanel)
        {
            var acct = RymiqAccount;
            if (openPanel && !IsRymiqAccountPanelOpen) ShowRymiqAccountPanel();
            if (acct.IsSignedIn || acct.State == RymiqAccountState.SigningIn) { RefreshRymiqAccountPanel(); return; }
            _ = Task.Run(async () =>
            {
                string err = null;
                try { await acct.BeginSignInAsync(RymiqEndpoints.DefaultDeviceName(), null, CancellationToken.None).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { err = ex.Message; }
                if (windowClosed) return;
                MainUi.Post(() =>
                {
                    if (windowClosed) return;
                    OnRymiqAccountChanged();
                    if (err != null) ShowRymiqNotification("error", "Rymiq AI sign-in failed: " + err, new[] { ("Try Again", (Action)StartRymiqSignIn) });
                    else if (acct.IsSignedIn) { inlineCompletions?.ResetCooldown(); SetStatusMessage("Signed in to Rymiq AI"); }
                });
            });
            RefreshRymiqAccountPanel();
        }

        /// <summary>rymiq.signOut.</summary>
        public void RymiqSignOut()
        {
            var acct = RymiqAccount;
            if (acct.State == RymiqAccountState.SigningIn) acct.CancelSignIn();
            _ = Task.Run(async () =>
            {
                try { await acct.SignOutAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                if (!windowClosed) MainUi.Post(OnRymiqAccountChanged);
            });
        }

        private AvaloniaEditorControl ActiveEditorControl =>
            SplitEditor != null && ReferenceEquals(FocusManager?.GetFocusedElement(), SplitEditor.Canvas) ? SplitEditor : PrimaryEditor;

        /// <summary>editor.action.inlineSuggest.trigger (Alt+\ / ⌥\): asks now, bypassing the debounce.</summary>
        public void TriggerInlineSuggestionCommand()
        {
            var ed = ActiveEditorControl;
            if (ed == null) return;
            if (!settings.EnableInlineGhostText) { SetStatusMessage("Inline suggestions are turned off (Toggle Inline Suggestions)"); return; }
            string reason = ed.TriggerInlineSuggestion();
            if (!string.IsNullOrEmpty(reason)) SetStatusMessage(RymiqAccountView.SkipReasonStatus(reason));
        }

        /// <summary>editor.action.inlineSuggest.hide (Esc while a suggestion is shown).</summary>
        public void HideAllInlineSuggestions()
        {
            PrimaryEditor?.HideInlineSuggestion();
            SplitEditor?.HideInlineSuggestion();
        }

        /// <summary>editor.action.inlineSuggest.toggle: flips EnableInlineGhostText (saved).</summary>
        public void ToggleInlineSuggestions()
        {
            settings.EnableInlineGhostText = !settings.EnableInlineGhostText;
            try { settings.Save(); } catch { }
            if (!settings.EnableInlineGhostText) HideAllInlineSuggestions();
            else inlineCompletions?.ResetCooldown();
            SetStatusMessage(settings.EnableInlineGhostText ? "Inline suggestions enabled" : "Inline suggestions disabled");
        }

        /// <summary>True while either editor shows a ghost suggestion (context key inlineSuggestionVisible).</summary>
        public bool IsInlineSuggestionVisible =>
            PrimaryEditor?.IsInlineSuggestionVisible == true || SplitEditor?.IsInlineSuggestionVisible == true;

        private List<PaletteEntryItem> BuildRymiqPaletteCommands()
        {
            return new List<PaletteEntryItem>
            {
                new PaletteEntryItem { Category = "Rymiq AI", Title = "Rymiq AI: Sign In", Execute = StartRymiqSignIn },
                new PaletteEntryItem { Category = "Rymiq AI", Title = "Rymiq AI: Sign Out", Execute = RymiqSignOut },
                new PaletteEntryItem { Category = "Rymiq AI", Title = "Rymiq AI: Show Account", Execute = ShowRymiqAccountPanel },
                new PaletteEntryItem { Category = "Editor", Title = "Trigger Inline Suggestion", Execute = TriggerInlineSuggestionCommand },
                new PaletteEntryItem { Category = "Editor", Title = "Hide Inline Suggestion", Execute = HideAllInlineSuggestions },
                new PaletteEntryItem { Category = "Preferences", Title = "Toggle Inline Suggestions", Execute = ToggleInlineSuggestions },
            };
        }

        // ------------------------------------------------------------------ inline suggestions

        /// <summary>Editor factory: the shared service, created on the first edit that could use it (keeps the engine lazy).</summary>
        private InlineCompletionService GetOrCreateInlineCompletions()
        {
            if (windowClosed || settings == null || !settings.EnableInlineGhostText) return null;
            if (inlineCompletions == null)
            {
                var svc = new InlineCompletionService(EnsureAiEngine(), settings)
                {
                    ActiveVendorProvider = ResolvePreferredVendor,
                    WorkspaceRootProvider = () => workspaceRoot,
                    ProviderOverride = inlineProviderOverride
                };
                svc.RequestFailed += OnInlineRequestFailedAnyThread;
                inlineCompletions = svc;
            }
            return inlineCompletions;
        }

        /// <summary>Provider errors: a subtle status message at most once a minute, never a modal.</summary>
        private void OnInlineRequestFailedAnyThread(Exception ex)
        {
            if (windowClosed) return;
            string msg = RymiqAccountView.InlineFailureStatus(ex);
            if (string.IsNullOrEmpty(msg) || !inlineFailureGate.TryPass(DateTime.UtcNow)) return;
            MainUi.Post(() =>
            {
                if (windowClosed) return;
                LastInlineFailureStatus = msg;
                SetStatusMessage(msg);
            });
        }

        // ------------------------------------------------------------------ chat composer: tiers + sign-in prompt

        /// <summary>Current Rymiq tier (active model when it is a tier, else the persisted one, else Balanced).</summary>
        private string CurrentRymiqTier() => RymiqAccountView.CurrentTier(settings, settings?.ActiveModel);

        /// <summary>Composer model picker entries (tests). For Rymiq AI: the server tier labels.</summary>
        public List<string> ChatModelPickerItems =>
            chatModelCombo?.ItemsSource is System.Collections.IEnumerable e ? e.Cast<object>().Select(o => o?.ToString() ?? "").ToList() : new List<string>();

        /// <summary>Selected composer model entry (tests).</summary>
        public string ChatModelPickerSelection => chatModelCombo?.SelectedItem?.ToString() ?? "";

        private void PopulateRymiqTierPicker()
        {
            var choices = RymiqAccountView.TierChoices(RymiqAccount);
            int idx = RymiqAccountView.IndexOfTier(choices, CurrentRymiqTier());
            if (chatModelCombo.ItemsSource is List<RymiqTierChoice> shown && idx >= 0 && chatModelCombo.SelectedIndex == idx &&
                shown.Select(c => c.Id + "\u0001" + c.DisplayText).SequenceEqual(choices.Select(c => c.Id + "\u0001" + c.DisplayText)))
                return; // unchanged (usage updates arrive after every request): keep an open dropdown open
            bool prev = suppressChatModelChange;
            suppressChatModelChange = true;
            try
            {
                chatModelCombo.ItemsSource = choices;
                chatModelCombo.SelectedIndex = idx >= 0 ? idx : Math.Max(0, RymiqAccountView.IndexOfTier(choices, RymiqModels.Balanced));
            }
            finally { suppressChatModelChange = prev; }
        }

        /// <summary>The user picked a tier in the composer.</summary>
        private void OnRymiqTierPicked(RymiqTierChoice tc)
        {
            if (tc == null) return;
            if (!tc.Available)
            {
                MainUi.Post(PopulateRymiqTierPicker); // revert after the ComboBox finished its own selection change
                string billing = RymiqAccount.GetSnapshot().BillingUrl;
                var actions = new List<(string, Action)>();
                if (!string.IsNullOrEmpty(billing)) actions.Add(("Upgrade", () => OpenRymiqUrl(billing)));
                ShowRymiqNotification("info", tc.Label + " is not included in your Rymiq AI plan.", actions.ToArray());
                return;
            }
            SetRymiqTier(tc.Id);
        }

        /// <summary>Selects a tier for the rymiq vendor and persists it like other model choices. Test hook.</summary>
        public void SetRymiqTier(string tierId)
        {
            if (!RymiqModels.IsTier(tierId)) return;
            settings.ActiveModel = tierId;
            RymiqAccountView.RememberTier(settings, tierId);
            if (aiEngine != null)
                foreach (var v in aiEngine.Vendors) if (VendorReadiness.IsRymiq(v)) v.SelectedModel = tierId;
            try { settings.Save(); } catch { }
            if (ActiveProviderIsRymiq && chatModelCombo != null && !suppressChatModelChange) PopulateRymiqTierPicker();
            UpdateStatusBar();
        }

        private Control BuildChatRymiqSignInBar()
        {
            var text = new TextBlock { Text = "Rymiq AI needs you to sign in.", FontSize = UiTokens.FontSmall, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var btn = new Button { Name = "ChatRymiqSignInBtn", Content = RymiqAccountView.SignInButtonText, FontSize = UiTokens.FontSmall, Padding = new Thickness(10, 2), MinHeight = 22, VerticalAlignment = VerticalAlignment.Center };
            btn.Click += (s, e) => StartRymiqSignIn();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2, 0, 4) };
            g.Children.Add(text);
            Grid.SetColumn(btn, 1);
            g.Children.Add(btn);
            chatRymiqSignInBar = new Border { Name = "ChatRymiqSignInBar", Child = g, Padding = new Thickness(6, 4), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), IsVisible = false };
            ApplyChatRymiqSignInBarTheme();
            return chatRymiqSignInBar;
        }

        private void ApplyChatRymiqSignInBarTheme()
        {
            if (chatRymiqSignInBar == null || currentTheme == null) return;
            var accent = WorkbenchStyles.C(currentTheme.AccentPrimary);
            chatRymiqSignInBar.Background = new SolidColorBrush(Color.FromArgb(28, accent.R, accent.G, accent.B));
            chatRymiqSignInBar.BorderBrush = new SolidColorBrush(Color.FromArgb(110, accent.R, accent.G, accent.B));
            if (chatRymiqSignInBar.Child is Grid g)
            {
                foreach (var c in g.Children)
                {
                    if (c is TextBlock tb) tb.Foreground = WorkbenchStyles.B(currentTheme.TextPrimary);
                    else if (c is Button b) WorkbenchStyles.StylePrimaryButton(b, currentTheme);
                }
            }
        }

        /// <summary>True while the composer shows the inline "Sign in to Rymiq AI" prompt. Test hook.</summary>
        public bool IsChatRymiqSignInPromptVisible => chatRymiqSignInBar != null && chatRymiqSignInBar.IsVisible;

        private void RefreshChatRymiqSignInBar()
        {
            if (chatRymiqSignInBar == null) return;
            chatRymiqSignInBar.IsVisible = ActiveProviderIsRymiq && !RymiqAccount.IsSignedIn;
            ApplyChatRymiqSignInBarTheme();
        }

        /// <summary>Send with Rymiq AI while signed out: keep the prompt, show the inline sign-in prompt instead of failing.</summary>
        private bool InterceptRymiqSignedOutSend()
        {
            if (!ActiveProviderIsRymiq || RymiqAccount.IsSignedIn) return false;
            RefreshChatRymiqSignInBar();
            SetStatusMessage("Sign in to Rymiq AI to send this message, or pick another provider.");
            return true;
        }

        /// <summary>Model text for the status bar: the tier's server label for Rymiq AI, the model id otherwise.</summary>
        private string ActiveModelDisplayText()
        {
            if (!ActiveProviderIsRymiq) return settings.ActiveModel;
            string id = CurrentRymiqTier();
            return RymiqAccount.GetModelLabel(id) ?? RymiqModels.FallbackLabel(id);
        }

        // ------------------------------------------------------------------ chat errors

        /// <summary>Error card for a failed Rymiq AI turn with Upgrade / Switch to &lt;fallback tier&gt; / Sign in actions.</summary>
        private void AddRymiqErrorCard(RymiqApiException e, string prompt)
        {
            var actions = new List<(string Label, Action Run)>();
            if (RymiqAccountView.NeedsSignIn(e)) actions.Add((RymiqAccountView.SignInButtonText, StartRymiqSignIn));
            if (RymiqAccountView.CanUpgrade(e)) { string url = e.UpgradeUrl; actions.Add(("Upgrade", () => OpenRymiqUrl(url))); }
            // Any tier the server names in fallback_model (economy after a quota, balanced after a fair-use cap, ...).
            string fallbackTier = RymiqAccountView.FallbackTier(e, CurrentRymiqTier());
            if (fallbackTier != null)
            {
                string p = prompt;
                string tier = fallbackTier;
                actions.Add((RymiqAccountView.SwitchActionLabel(e, CurrentRymiqTier(), RymiqAccount), () =>
                {
                    SetRymiqTier(tier);
                    string label = RymiqModels.GetDisplayLabel(tier, RymiqAccount);
                    ShowRymiqNotification("info", "Switched to " + label + ".", new[] { ("Retry", (Action)(() => SubmitChatMessage(p))) });
                }));
            }
            AgentFeed.AddMessage(new AvaloniaAgentFeedItem { Role = "error", Content = e.Message ?? "", Actions = actions });
        }

        // ------------------------------------------------------------------ notifications

        private void ShowRymiqNotification(string icon, string message, (string Label, Action Run)[] actions)
        {
            var host = CommandPalette?.Parent as Panel;
            if (host == null || currentTheme == null) { SetStatusMessage(message); return; }
            if (rymiqToast != null) host.Children.Remove(rymiqToast);
            Border toast = null;
            void Close() { if (toast != null) host.Children.Remove(toast); if (ReferenceEquals(rymiqToast, toast)) rymiqToast = null; }
            var buttons = new List<Button>();
            foreach (var (label, run) in actions ?? new (string, Action)[0])
            {
                var b = new Button { Content = label };
                var act = run;
                b.Click += (s, e) => { Close(); act?.Invoke(); };
                buttons.Add(b);
            }
            toast = WorkbenchStyles.BuildNotification(currentTheme, icon, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, null, buttons.ToArray(), true, () => Close());
            toast.Margin = new Thickness(0, 0, 12, UiTokens.StatusBarHeight + 10);
            toast.ZIndex = 185;
            rymiqToast = toast;
            host.Children.Add(toast);
        }
    }
}
