using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace codeLess.Studio
{
    /// <summary>
    /// Rymiq AI in the Windows workbench (parity with MainWindow.Rymiq.cs): account window (activity bar
    /// "Accounts &amp; BYOK Providers"), status-bar item, tier picker next to the composer's provider picker, sign-in
    /// prompt instead of a failed send, error actions (Upgrade / Switch to Economy / Sign in), the shared inline
    /// completion service for ghost text and the rymiq.* / editor.action.inlineSuggest.* commands.
    /// Everything shown about the account comes from the server snapshot (<see cref="RymiqAccountView"/>).
    /// Account events are subscribed once the form is shown, and removed when it closes. STRICT C# 5.
    /// </summary>
    public partial class CodeLessMainForm
    {
        private Label statusRymiqItem;
        private RymiqAccountService rymiqSubscribedWin;
        private bool rymiqInitializedWin;
        private CodeLessDropdown quickRymiqTierCombo;
        private bool suppressTierComboWin;
        private RymiqAccountFormWin rymiqAccountForm;
        private InlineCompletionService inlineCompletionsWin;
        private readonly RateGate inlineFailureGateWin = new RateGate(TimeSpan.FromMinutes(1));
        private Action layoutComposerFooterWin;
        private static int sharedRymiqRestoreStartedWin;

        /// <summary>Palette entries: category, title, shortcut, command id.</summary>
        public static readonly string[][] RymiqPaletteCommands = new string[][]
        {
            new string[] { "Rymiq AI", "Rymiq AI: Sign In", "", "rymiq.signIn" },
            new string[] { "Rymiq AI", "Rymiq AI: Sign Out", "", "rymiq.signOut" },
            new string[] { "Rymiq AI", "Rymiq AI: Show Account", "", "rymiq.showAccount" },
            new string[] { "Editor", "Trigger Inline Suggestion", "Alt+\\", "editor.action.inlineSuggest.trigger" },
            new string[] { "Editor", "Hide Inline Suggestion", "Escape", "editor.action.inlineSuggest.hide" },
            new string[] { "Preferences", "Toggle Inline Suggestions", "", "editor.action.inlineSuggest.toggle" }
        };

        /// <summary>The account behind the "rymiq" vendor (the engine's, by default the process-wide one).</summary>
        public RymiqAccountService RymiqAccountWin
        {
            get { return aiEngine != null ? aiEngine.RymiqAccount : RymiqAccountService.Shared; }
        }

        // ------------------------------------------------------------------ lifecycle

        /// <summary>Form shown: subscribe, Configure + restore the saved session off the UI thread.</summary>
        private void InitRymiqWin()
        {
            if (rymiqInitializedWin) return;
            rymiqInitializedWin = true;
            SubscribeRymiqWin();
            IdePersistentSettings s = settings;
            RymiqAccountService acct = RymiqAccountWin;
            bool restore = Interlocked.Exchange(ref sharedRymiqRestoreStartedWin, 1) == 0;
            Task.Run(async delegate
            {
                try
                {
                    acct.Configure(s);
                    if (restore) await acct.RestoreSessionAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
            this.FormClosed += delegate
            {
                UnsubscribeRymiqWin();
                if (inlineCompletionsWin != null) { try { inlineCompletionsWin.Dispose(); } catch { } }
                if (rymiqAccountForm != null && !rymiqAccountForm.IsDisposed) { try { rymiqAccountForm.Close(); } catch { } }
            };
            OnRymiqAccountChangedWin();
        }

        /// <summary>Settings were applied: base URL may have changed, ghost text may be off.</summary>
        private void ApplyRymiqSettingsWin()
        {
            IdePersistentSettings s = settings;
            RymiqAccountService acct = RymiqAccountWin;
            Task.Run(delegate { try { acct.Configure(s); } catch { } });
            if (!settings.EnableInlineGhostText) HideInlineSuggestionsWin();
            if (inlineCompletionsWin != null) inlineCompletionsWin.ResetCooldown();
            OnRymiqAccountChangedWin();
        }

        private void SubscribeRymiqWin()
        {
            RymiqAccountService acct = RymiqAccountWin;
            if (ReferenceEquals(acct, rymiqSubscribedWin)) return;
            UnsubscribeRymiqWin();
            rymiqSubscribedWin = acct;
            acct.StateChanged += OnRymiqStateChangedWin;
            acct.SignInPromptReady += OnRymiqPromptReadyWin;
            acct.SignedOut += OnRymiqSignedOutWin;
            acct.UsageUpdated += OnRymiqUsageUpdatedWin;
        }

        private void UnsubscribeRymiqWin()
        {
            RymiqAccountService acct = rymiqSubscribedWin;
            if (acct == null) return;
            rymiqSubscribedWin = null;
            acct.StateChanged -= OnRymiqStateChangedWin;
            acct.SignInPromptReady -= OnRymiqPromptReadyWin;
            acct.SignedOut -= OnRymiqSignedOutWin;
            acct.UsageUpdated -= OnRymiqUsageUpdatedWin;
        }

        private void OnRymiqStateChangedWin(object sender, RymiqStateChangedEventArgs e) { PostToUiWin(OnRymiqAccountChangedWin); }
        private void OnRymiqPromptReadyWin(object sender, RymiqSignInPrompt e) { PostToUiWin(OnRymiqAccountChangedWin); }
        private void OnRymiqUsageUpdatedWin(object sender, EventArgs e) { PostToUiWin(OnRymiqAccountChangedWin); }

        private void OnRymiqSignedOutWin(object sender, RymiqSignedOutEventArgs e)
        {
            string notice = RymiqAccountView.SignedOutNotice(e);
            PostToUiWin(delegate
            {
                OnRymiqAccountChangedWin();
                if (notice != null)
                    ShowToastNotificationWithActions("Rymiq AI", notice, "Sign In", StartRymiqSignInWin, null, null, 0);
            });
        }

        /// <summary>UI thread: everything that shows account state.</summary>
        private void OnRymiqAccountChangedWin()
        {
            if (IsDisposed) return;
            UpdateRymiqStatusItemWin();
            if (rymiqAccountForm != null && !rymiqAccountForm.IsDisposed) rymiqAccountForm.RefreshView();
            RefreshRymiqVendorLabelWin();
            RefreshQuickTierComboWin();
            if (statusRightLabel != null) statusRightLabel.Text = GetActiveModelDisplayName();
            if (RymiqAccountWin.IsSignedIn && inlineCompletionsWin != null) inlineCompletionsWin.ResetCooldown();
        }

        private ByokVendor ActiveVendorWin()
        {
            if (aiEngine == null || aiEngine.Vendors == null || aiEngine.Vendors.Count == 0) return null;
            int idx = quickVendorCombo != null ? Math.Max(0, quickVendorCombo.SelectedIndex) : 0;
            return idx < aiEngine.Vendors.Count ? aiEngine.Vendors[idx] : aiEngine.Vendors[0];
        }

        private bool ActiveVendorIsRymiqWin()
        {
            return VendorReadiness.IsRymiq(ActiveVendorWin());
        }

        private ByokVendor RymiqVendorWin()
        {
            if (aiEngine == null || aiEngine.Vendors == null) return null;
            foreach (ByokVendor v in aiEngine.Vendors) if (VendorReadiness.IsRymiq(v)) return v;
            return null;
        }

        // ------------------------------------------------------------------ status bar

        private Label CreateRymiqStatusItemWin(Func<string, string, Action<Control>, Label> createStatusItem)
        {
            statusRymiqItem = createStatusItem("", "", delegate (Control c) { ShowRymiqAccountWin(); });
            statusRymiqItem.Visible = false;
            return statusRymiqItem;
        }

        private void UpdateRymiqStatusItemWin()
        {
            if (statusRymiqItem == null) return;
            RymiqAccountSnapshot snap = RymiqAccountWin.GetSnapshot();
            string text = RymiqAccountView.StatusBarText(snap, ActiveVendorIsRymiqWin());
            bool vis = text != null;
            bool changed = statusRymiqItem.Visible != vis || (vis && statusRymiqItem.Text != text);
            statusRymiqItem.Visible = vis;
            if (vis)
            {
                statusRymiqItem.Text = text;
                if (statusMessageToolTip != null) statusMessageToolTip.SetToolTip(statusRymiqItem, RymiqAccountView.StatusBarTooltip(snap));
            }
            if (changed) LayoutStatusBarItems();
        }

        // ------------------------------------------------------------------ composer: vendor label + tier picker

        private string RymiqVendorItemText(ByokVendor v)
        {
            return RymiqEndpoints.VendorName + " · " + (aiEngine != null ? aiEngine.GetModelBadge(v) : RymiqModels.FallbackLabel(v.SelectedModel));
        }

        private void RefreshRymiqVendorLabelWin()
        {
            if (quickVendorCombo == null || aiEngine == null) return;
            for (int i = 0; i < aiEngine.Vendors.Count && i < quickVendorCombo.Items.Count; i++)
            {
                if (!VendorReadiness.IsRymiq(aiEngine.Vendors[i])) continue;
                string t = RymiqVendorItemText(aiEngine.Vendors[i]);
                if (!string.Equals(quickVendorCombo.Items[i] as string, t, StringComparison.Ordinal))
                {
                    quickVendorCombo.Items[i] = t;
                    quickVendorCombo.Invalidate();
                }
            }
        }

        private CodeLessDropdown CreateQuickTierComboWin()
        {
            quickRymiqTierCombo = new CodeLessDropdown
            {
                Location = new Point(200, 3),
                Width = 120,
                Height = 24,
                Visible = false,
                Font = new Font("Segoe UI", 8.3f)
            };
            quickRymiqTierCombo.SelectedIndexChanged += delegate
            {
                if (suppressTierComboWin) return;
                int i = quickRymiqTierCombo.SelectedIndex;
                RymiqTierChoice c = i >= 0 && i < quickRymiqTierCombo.Items.Count ? quickRymiqTierCombo.Items[i] as RymiqTierChoice : null;
                if (c == null) return;
                if (!c.Available)
                {
                    BeginInvoke(new Action(RefreshQuickTierComboWin)); // revert to the current tier
                    ShowRymiqUpgradeToastWin(c.Label + " is not included in your Rymiq AI plan.");
                    return;
                }
                SetRymiqTierWin(c.Id);
            };
            return quickRymiqTierCombo;
        }

        /// <summary>Shows the tier picker next to the provider picker while Rymiq AI is the active vendor.</summary>
        private void RefreshQuickTierComboWin()
        {
            if (quickRymiqTierCombo == null) return;
            ByokVendor v = ActiveVendorWin();
            bool show = VendorReadiness.IsRymiq(v);
            if (quickRymiqTierCombo.Visible != show)
            {
                quickRymiqTierCombo.Visible = show;
                if (layoutComposerFooterWin != null) layoutComposerFooterWin();
            }
            if (!show) return;
            List<RymiqTierChoice> choices = RymiqAccountView.TierChoices(RymiqAccountWin);
            int want = RymiqAccountView.IndexOfTier(choices, RymiqModels.NormalizeTier(v.SelectedModel));
            if (quickRymiqTierCombo.Items.Count == choices.Count && quickRymiqTierCombo.SelectedIndex == Math.Max(0, want))
            {
                bool same = true;
                for (int i = 0; i < choices.Count && same; i++)
                {
                    RymiqTierChoice old = quickRymiqTierCombo.Items[i] as RymiqTierChoice;
                    same = old != null && old.Id == choices[i].Id && old.DisplayText == choices[i].DisplayText;
                }
                if (same) return; // unchanged (usage updates arrive after every request)
            }
            suppressTierComboWin = true;
            try
            {
                quickRymiqTierCombo.Items.Clear();
                foreach (RymiqTierChoice c in choices) quickRymiqTierCombo.Items.Add(c);
                int idx = RymiqAccountView.IndexOfTier(choices, RymiqModels.NormalizeTier(v.SelectedModel));
                if (quickRymiqTierCombo.Items.Count > 0) quickRymiqTierCombo.SelectedIndex = Math.Max(0, idx);
            }
            finally { suppressTierComboWin = false; }
        }

        /// <summary>Splits the provider picker's slot when the tier picker is shown (called from the footer layout).</summary>
        private void LayoutQuickTierComboWin()
        {
            if (quickRymiqTierCombo == null || quickVendorCombo == null || !quickRymiqTierCombo.Visible) return;
            int total = quickVendorCombo.Width;
            int tierW = Math.Max(84, total * 45 / 100);
            quickVendorCombo.Width = Math.Max(70, total - tierW - 3);
            quickRymiqTierCombo.Location = new Point(quickVendorCombo.Right + 3, quickVendorCombo.Top);
            quickRymiqTierCombo.Width = Math.Max(60, total - quickVendorCombo.Width - 3);
            quickRymiqTierCombo.Height = quickVendorCombo.Height;
        }

        /// <summary>Selects a tier for the rymiq vendor and persists it with the other vendor settings.</summary>
        public void SetRymiqTierWin(string tierId)
        {
            if (!RymiqModels.IsTier(tierId)) return;
            ByokVendor v = RymiqVendorWin();
            if (v != null) v.SelectedModel = tierId;
            RymiqAccountView.RememberTier(settings, tierId);
            if (aiEngine != null) aiEngine.SyncVendorsToSettings(settings);
            else settings.Save();
            RefreshRymiqVendorLabelWin();
            RefreshQuickTierComboWin();
            if (statusRightLabel != null) statusRightLabel.Text = GetActiveModelDisplayName();
        }

        private void ShowRymiqUpgradeToastWin(string message)
        {
            string billing = RymiqAccountWin.GetSnapshot().BillingUrl;
            if (string.IsNullOrEmpty(billing)) ShowToastNotification("Rymiq AI", message);
            else ShowToastNotificationWithActions("Rymiq AI", message, "Upgrade", delegate { RymiqEndpoints.OpenUrlInBrowser(billing); }, null, null, 8000);
        }

        /// <summary>Send with Rymiq AI while signed out: keeps the prompt and offers sign-in instead of failing.</summary>
        private bool InterceptRymiqSignedOutSendWin()
        {
            if (!ActiveVendorIsRymiqWin() || RymiqAccountWin.IsSignedIn) return false;
            if (agentFeedControl != null)
                agentFeedControl.AddErrorCard(RymiqAccountView.SignInButtonText, "Rymiq AI needs you to sign in. Your prompt is still in the composer.\n\n" + RymiqAccountView.ByokAlternativeText + ".");
            ShowToastNotificationWithActions("Rymiq AI", "Sign in to Rymiq AI to send this message, or pick another provider.", RymiqAccountView.SignInButtonText, StartRymiqSignInWin, "Use BYOK...", OpenByokConfigurationDialog, 0);
            if (statusLeftLabel != null) statusLeftLabel.Text = "Sign in to Rymiq AI";
            return true;
        }

        /// <summary>A failed Rymiq AI turn: error card + Upgrade / Switch to &lt;fallback tier&gt; / Sign in actions.</summary>
        private void ShowRymiqTurnErrorWin(RymiqApiException e, string prompt)
        {
            if (e == null) return;
            if (agentFeedControl != null) agentFeedControl.AddErrorCard("Rymiq AI", e.Message ?? "");
            string firstText = null, secondText = null;
            Action first = null, second = null;
            if (RymiqAccountView.NeedsSignIn(e)) { firstText = RymiqAccountView.SignInButtonText; first = StartRymiqSignInWin; }
            if (RymiqAccountView.CanUpgrade(e))
            {
                string url = e.UpgradeUrl;
                Action up = delegate { RymiqEndpoints.OpenUrlInBrowser(url); };
                if (first == null) { firstText = "Upgrade"; first = up; } else { secondText = "Upgrade"; second = up; }
            }
            ByokVendor rv = RymiqVendorWin();
            string currentTier = rv != null ? rv.SelectedModel : null;
            // Any tier the server names in fallback_model (economy after a quota, balanced after a fair-use cap, ...).
            string fallbackTier = RymiqAccountView.FallbackTier(e, currentTier);
            if (fallbackTier != null)
            {
                string p = prompt;
                string tier = fallbackTier;
                string switchText = RymiqAccountView.SwitchActionLabel(e, currentTier, RymiqAccountWin);
                Action sw = delegate
                {
                    SetRymiqTierWin(tier);
                    string label = RymiqModels.GetDisplayLabel(tier, RymiqAccountWin);
                    ShowToastNotificationWithActions("Rymiq AI", "Switched to " + label + ".", "Retry", delegate
                    {
                        if (promptInputBox != null) promptInputBox.Text = p;
                        SubmitAgentPromptAsync();
                    }, null, null, 0);
                };
                if (first == null) { firstText = switchText; first = sw; }
                else { secondText = switchText; second = sw; }
            }
            if (first != null) ShowToastNotificationWithActions("Rymiq AI", e.Message ?? "", firstText, first, secondText, second, 0);
        }

        // ------------------------------------------------------------------ account window + commands

        public void ShowRymiqAccountWin()
        {
            if (rymiqAccountForm == null || rymiqAccountForm.IsDisposed)
            {
                rymiqAccountForm = new RymiqAccountFormWin(this, activeTheme ?? StudioTheme.GetBuiltInThemes()[0]);
                rymiqAccountForm.Show(this);
            }
            else rymiqAccountForm.Activate();
            rymiqAccountForm.RefreshView();
            RymiqAccountService acct = RymiqAccountWin;
            if (acct.IsSignedIn)
            {
                Task.Run(async delegate
                {
                    try { await acct.GetMeAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    PostToUiWin(OnRymiqAccountChangedWin);
                });
            }
        }

        internal void OpenByokDialogFromAccountWin()
        {
            OpenByokConfigurationDialog();
        }

        /// <summary>rymiq.signIn: opens the account window and starts the browser sign-in (the code shows there).</summary>
        public void StartRymiqSignInWin()
        {
            ShowRymiqAccountWin();
            BeginRymiqSignInWin();
        }

        /// <summary>Starts the browser sign-in without opening the account window (Settings / BYOK dialogs show the code inline).</summary>
        internal void BeginRymiqSignInWin()
        {
            RymiqAccountService acct = RymiqAccountWin;
            if (acct.IsSignedIn || acct.State == RymiqAccountState.SigningIn) return;
            Task.Run(async delegate
            {
                string err = null;
                try { await acct.BeginSignInAsync(RymiqEndpoints.DefaultDeviceName(), null, CancellationToken.None).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { err = ex.Message; }
                string e2 = err;
                PostToUiWin(delegate
                {
                    OnRymiqAccountChangedWin();
                    if (e2 != null) ShowToastNotificationWithActions("Rymiq AI", "Sign-in failed: " + e2, "Try Again", StartRymiqSignInWin, null, null, 0);
                    else if (acct.IsSignedIn && statusLeftLabel != null) statusLeftLabel.Text = "Signed in to Rymiq AI";
                });
            });
        }

        /// <summary>rymiq.signOut.</summary>
        public void RymiqSignOutWin()
        {
            RymiqAccountService acct = RymiqAccountWin;
            if (acct.State == RymiqAccountState.SigningIn) acct.CancelSignIn();
            Task.Run(async delegate
            {
                try { await acct.SignOutAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                PostToUiWin(OnRymiqAccountChangedWin);
            });
        }

        internal void RefreshRymiqAccountWin()
        {
            RymiqAccountService acct = RymiqAccountWin;
            Task.Run(async delegate
            {
                string err = null;
                try { await acct.RefreshMeAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { err = ex.Message; }
                string e2 = err;
                PostToUiWin(delegate
                {
                    OnRymiqAccountChangedWin();
                    if (e2 != null && statusLeftLabel != null) statusLeftLabel.Text = "Rymiq AI: " + e2;
                });
            });
        }

        private CodeLessEditorControl ActiveEditorControlWin()
        {
            if (splitEditorControl != null && splitEditorControl.Visible && splitEditorControl.ContainsFocus) return splitEditorControl;
            return editorControl;
        }

        /// <summary>editor.action.inlineSuggest.trigger (Alt+\).</summary>
        public void TriggerInlineSuggestionWin()
        {
            CodeLessEditorControl ed = ActiveEditorControlWin();
            if (ed == null) return;
            if (!settings.EnableInlineGhostText) { statusLeftLabel.Text = "Inline suggestions are turned off (Toggle Inline Suggestions)"; return; }
            if (ed.InlineCompletions == null) ed.InlineCompletions = EnsureInlineCompletionsWin();
            string reason = ed.TriggerInlineSuggestion();
            if (!string.IsNullOrEmpty(reason)) statusLeftLabel.Text = RymiqAccountView.SkipReasonStatus(reason);
        }

        /// <summary>editor.action.inlineSuggest.hide.</summary>
        public void HideInlineSuggestionsWin()
        {
            if (editorControl != null) editorControl.HideInlineSuggestion();
            if (splitEditorControl != null) splitEditorControl.HideInlineSuggestion();
        }

        /// <summary>editor.action.inlineSuggest.toggle.</summary>
        public void ToggleInlineSuggestionsWin()
        {
            settings.EnableInlineGhostText = !settings.EnableInlineGhostText;
            settings.Save();
            ApplySettingsToEditors();
            if (!settings.EnableInlineGhostText) HideInlineSuggestionsWin();
            else if (inlineCompletionsWin != null) inlineCompletionsWin.ResetCooldown();
            statusLeftLabel.Text = settings.EnableInlineGhostText ? "Inline suggestions enabled" : "Inline suggestions disabled";
        }

        public bool IsInlineSuggestionVisibleWin
        {
            get
            {
                return (editorControl != null && editorControl.IsInlineSuggestionVisible) ||
                       (splitEditorControl != null && splitEditorControl.IsInlineSuggestionVisible);
            }
        }

        private void BindRymiqKeybindingsWin()
        {
            keybindingsWin.BindAction("rymiq.signIn", StartRymiqSignInWin);
            keybindingsWin.BindAction("rymiq.signOut", RymiqSignOutWin);
            keybindingsWin.BindAction("rymiq.showAccount", ShowRymiqAccountWin);
            keybindingsWin.BindAction("editor.action.inlineSuggest.trigger", TriggerInlineSuggestionWin);
            keybindingsWin.BindAction("editor.action.inlineSuggest.hide", HideInlineSuggestionsWin);
            keybindingsWin.BindAction("editor.action.inlineSuggest.toggle", ToggleInlineSuggestionsWin);
        }

        private bool ExecuteRymiqCommandWin(string id)
        {
            switch (id)
            {
                case "rymiq.signIn": StartRymiqSignInWin(); return true;
                case "rymiq.signOut": RymiqSignOutWin(); return true;
                case "rymiq.showAccount": ShowRymiqAccountWin(); return true;
                case "editor.action.inlineSuggest.trigger": TriggerInlineSuggestionWin(); return true;
                case "editor.action.inlineSuggest.hide": HideInlineSuggestionsWin(); return true;
                case "editor.action.inlineSuggest.toggle": ToggleInlineSuggestionsWin(); return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ inline suggestions

        /// <summary>The form's shared inline completion service (both editors).</summary>
        private InlineCompletionService EnsureInlineCompletionsWin()
        {
            if (inlineCompletionsWin == null && aiEngine != null)
            {
                InlineCompletionService svc = new InlineCompletionService(aiEngine, settings);
                svc.ActiveVendorProvider = ActiveVendorWin;
                svc.WorkspaceRootProvider = delegate { return workspaceRoot; };
                svc.RequestFailed += OnInlineRequestFailedWin;
                inlineCompletionsWin = svc;
            }
            return inlineCompletionsWin;
        }

        /// <summary>Provider errors: a subtle status message at most once a minute, never a dialog.</summary>
        private void OnInlineRequestFailedWin(Exception ex)
        {
            string msg = RymiqAccountView.InlineFailureStatus(ex);
            if (string.IsNullOrEmpty(msg) || !inlineFailureGateWin.TryPass(DateTime.UtcNow)) return;
            PostToUiWin(delegate { if (statusLeftLabel != null) statusLeftLabel.Text = msg; });
        }
    }

    /// <summary>
    /// "Rymiq AI account" row for the Settings / BYOK dialogs: status text and Sign in / Sign out (the code appears
    /// inline while signing in, with Cancel). Follows the account while its handle exists. STRICT C# 5.
    /// </summary>
    public class RymiqAccountRowWin : Panel
    {
        private readonly RymiqAccountService account;
        private readonly StudioTheme theme;
        private readonly Label statusLabel;
        private readonly Button actionBtn;
        private readonly Button cancelBtn;
        private bool subscribed;

        public RymiqAccountRowWin(RymiqAccountService account, StudioTheme theme)
        {
            this.account = account;
            this.theme = theme;
            this.Height = 30;
            this.BackColor = Color.Transparent;
            statusLabel = new Label
            {
                AutoSize = false,
                AutoEllipsis = true,
                Location = new Point(0, 0),
                Size = new Size(240, 28),
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = theme.FgPrimary
            };
            actionBtn = new Button { Size = new Size(150, 26), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 8.6f), Cursor = Cursors.Hand, UseMnemonic = false };
            cancelBtn = new Button { Text = "Cancel", Size = new Size(70, 26), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 8.6f), Cursor = Cursors.Hand, UseMnemonic = false, Visible = false };
            cancelBtn.BackColor = theme.BgElevated;
            cancelBtn.ForeColor = theme.FgPrimary;
            cancelBtn.FlatAppearance.BorderColor = theme.BorderSubtle;
            actionBtn.Click += delegate
            {
                if (account == null) return;
                if (account.IsSignedIn)
                {
                    Task.Run(async delegate { try { await account.SignOutAsync(CancellationToken.None).ConfigureAwait(false); } catch { } });
                }
                else
                {
                    CodeLessMainForm main = Application.OpenForms.Count > 0 ? FindMainForm() : null;
                    if (main != null) main.BeginRymiqSignInWin();
                    else Task.Run(async delegate { try { await account.BeginSignInAsync(RymiqEndpoints.DefaultDeviceName(), null, CancellationToken.None).ConfigureAwait(false); } catch { } });
                }
                RefreshView();
            };
            cancelBtn.Click += delegate { if (account != null) account.CancelSignIn(); RefreshView(); };
            this.Controls.Add(statusLabel);
            this.Controls.Add(actionBtn);
            this.Controls.Add(cancelBtn);
            this.Resize += delegate { LayoutRow(); };
            this.HandleCreated += delegate { Subscribe(); };
            this.HandleDestroyed += delegate { Unsubscribe(); };
            RefreshView();
        }

        private static CodeLessMainForm FindMainForm()
        {
            foreach (Form f in Application.OpenForms)
            {
                CodeLessMainForm m = f as CodeLessMainForm;
                if (m != null) return m;
            }
            return null;
        }

        public string StatusText { get { return statusLabel.Text; } }

        private void LayoutRow()
        {
            int right = this.Width;
            if (cancelBtn.Visible) { cancelBtn.Location = new Point(right - cancelBtn.Width, 1); right = cancelBtn.Left - 6; }
            if (actionBtn.Visible) { actionBtn.Location = new Point(right - actionBtn.Width, 1); right = actionBtn.Left - 8; }
            statusLabel.Width = Math.Max(60, right);
        }

        private void Subscribe()
        {
            if (subscribed || account == null) return;
            subscribed = true;
            account.StateChanged += OnChangedAnyThread;
            account.SignInPromptReady += OnPromptAnyThread;
            account.UsageUpdated += OnUsageAnyThread;
        }

        private void Unsubscribe()
        {
            if (!subscribed || account == null) return;
            subscribed = false;
            account.StateChanged -= OnChangedAnyThread;
            account.SignInPromptReady -= OnPromptAnyThread;
            account.UsageUpdated -= OnUsageAnyThread;
        }

        private void OnChangedAnyThread(object s, RymiqStateChangedEventArgs e) { Post(); }
        private void OnPromptAnyThread(object s, RymiqSignInPrompt e) { Post(); }
        private void OnUsageAnyThread(object s, EventArgs e) { Post(); }

        private void Post()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(RefreshView)); } catch (InvalidOperationException) { }
        }

        public void RefreshView()
        {
            if (IsDisposed) return;
            RymiqAccountSnapshot snap = account != null ? account.GetSnapshot() : null;
            cancelBtn.Visible = false;
            actionBtn.Visible = true;
            if (snap == null) { statusLabel.Text = "Not available"; actionBtn.Visible = false; }
            else if (snap.IsSignedIn)
            {
                statusLabel.Text = "Signed in as " + RymiqAccountView.AccountTitle(snap) + (string.IsNullOrEmpty(snap.PlanLabel) ? "" : " · " + snap.PlanLabel);
                actionBtn.Text = "Sign out";
                actionBtn.BackColor = theme.BgElevated;
                actionBtn.ForeColor = theme.FgPrimary;
                actionBtn.FlatAppearance.BorderSize = 1;
                actionBtn.FlatAppearance.BorderColor = theme.BorderSubtle;
            }
            else if (snap.State == RymiqAccountState.SigningIn)
            {
                RymiqSignInPrompt p = account.PendingSignInPrompt;
                statusLabel.Text = p == null || string.IsNullOrEmpty(p.UserCode) ? "Starting sign-in…" : RymiqAccountView.EnterCodeText(p.UserCode);
                actionBtn.Visible = false;
                cancelBtn.Visible = true;
            }
            else
            {
                statusLabel.Text = string.IsNullOrEmpty(snap.Message) ? "Not signed in" : snap.Message;
                actionBtn.Text = RymiqAccountView.SignInButtonText;
                actionBtn.BackColor = theme.AccentPrimary;
                actionBtn.ForeColor = Color.White;
                actionBtn.FlatAppearance.BorderSize = 0;
            }
            LayoutRow();
        }
    }

    /// <summary>
    /// Rymiq AI account window (Windows): signed out (Sign in + BYOK alternative), signing in (code in large monospace,
    /// Copy sign-in link, Open browser again, progress, Cancel) or signed in (plan badge, period, credits bar, usage,
    /// tiers with server descriptions and availability, Manage plan / Refresh / Sign out, token store). STRICT C# 5.
    /// </summary>
    public class RymiqAccountFormWin : CodeLessChromelessForm
    {
        private readonly CodeLessMainForm owner;
        private readonly StudioTheme theme;
        private readonly FlowLayoutPanel body;

        public RymiqAccountFormWin(CodeLessMainForm owner, StudioTheme theme)
        {
            this.owner = owner;
            this.theme = theme;
            this.Text = "Rymiq AI Account";
            this.Size = new Size(520, 560);
            this.StartPosition = FormStartPosition.CenterParent;
            this.FormBorderStyle = FormBorderStyle.None;
            this.BackColor = theme.BgSidebar;
            this.ForeColor = theme.FgPrimary;
            this.EnableEdgeResize = true;
            body = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                Padding = new Padding(22, 16, 22, 16),
                BackColor = theme.BgSidebar
            };
            Panel titleBar = BuildDarkDialogTitleBar("Rymiq AI Account", theme, false, false);
            this.Controls.Add(body);
            this.Controls.Add(titleBar);
            this.KeyPreview = true;
            this.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) this.Close(); };
        }

        /// <summary>"signedOut", "signingIn" or "signedIn".</summary>
        public string ViewState { get; private set; }

        private int ContentWidth { get { return Math.Max(240, body.ClientSize.Width - body.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth); } }

        private Label AddText(string text, bool secondary, float size, bool bold)
        {
            Label l = new Label
            {
                Text = text ?? "",
                AutoSize = true,
                MaximumSize = new Size(ContentWidth, 0),
                UseMnemonic = false,
                Font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", size),
                ForeColor = secondary ? theme.FgSecondary : theme.FgPrimary,
                Margin = new Padding(0, 2, 0, 4)
            };
            body.Controls.Add(l);
            return l;
        }

        private Button MakeButton(string text, bool primary, Action onClick)
        {
            Button b = new Button
            {
                Text = text,
                AutoSize = true,
                MinimumSize = new Size(0, UiTokens.ControlHeight + 2),
                Padding = new Padding(10, 0, 10, 0),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9f),
                Cursor = Cursors.Hand,
                UseMnemonic = false,
                BackColor = primary ? theme.AccentPrimary : theme.BgElevated,
                ForeColor = primary ? Color.White : theme.FgPrimary,
                Margin = new Padding(0, 0, 8, 6)
            };
            b.FlatAppearance.BorderSize = primary ? 0 : 1;
            b.FlatAppearance.BorderColor = theme.BorderSubtle;
            b.Click += delegate { if (onClick != null) onClick(); };
            return b;
        }

        private void AddButtons(params Button[] buttons)
        {
            FlowLayoutPanel row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = true, MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(0, 6, 0, 0), BackColor = theme.BgSidebar };
            foreach (Button b in buttons) if (b != null) row.Controls.Add(b);
            body.Controls.Add(row);
        }

        private void AddBar(double fraction, int height)
        {
            if (fraction < 0) return;
            int w = ContentWidth;
            Panel bar = new Panel { Size = new Size(w, height), BackColor = theme.BgElevated, Margin = new Padding(0, 0, 0, 6) };
            int fill = (int)Math.Round(Math.Max(0, Math.Min(1, fraction)) * w);
            Color fc = theme.AccentPrimary;
            bar.Paint += delegate (object s, PaintEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(fc)) e.Graphics.FillRectangle(b, 0, 0, fill, bar.Height);
            };
            body.Controls.Add(bar);
        }

        public void RefreshView()
        {
            if (IsDisposed) return;
            RymiqAccountService acct = owner.RymiqAccountWin;
            RymiqAccountSnapshot snap = acct.GetSnapshot();
            body.SuspendLayout();
            try
            {
                foreach (Control c in body.Controls) c.Dispose();
                body.Controls.Clear();
                if (snap.State == RymiqAccountState.SignedIn) { BuildSignedIn(acct, snap); ViewState = "signedIn"; }
                else if (snap.State == RymiqAccountState.SigningIn) { BuildSigningIn(acct); ViewState = "signingIn"; }
                else { BuildSignedOut(snap); ViewState = "signedOut"; }
            }
            finally { body.ResumeLayout(true); }
        }

        private void BuildSignedOut(RymiqAccountSnapshot snap)
        {
            AddText("Rymiq AI", false, 12f, true);
            if (snap.State == RymiqAccountState.Error && !string.IsNullOrEmpty(snap.Message))
            {
                Label err = AddText(snap.Message, false, 9f, false);
                err.ForeColor = AgentTrustColors.Warning(theme);
            }
            AddButtons(MakeButton(RymiqAccountView.SignInButtonText, true, owner.BeginRymiqSignInWin));
            AddText(RymiqAccountView.ByokAlternativeText, true, 9f, false);
            LinkLabel byok = new LinkLabel { Text = "Configure BYOK providers…", AutoSize = true, LinkColor = theme.AccentPrimary, ActiveLinkColor = theme.AccentPrimary, Margin = new Padding(0, 2, 0, 4), Font = new Font("Segoe UI", 9f) };
            byok.LinkClicked += delegate { this.Close(); owner.BeginInvoke(new Action(delegate { owner.OpenByokDialogFromAccountWin(); })); };
            body.Controls.Add(byok);
        }

        private void BuildSigningIn(RymiqAccountService acct)
        {
            RymiqSignInPrompt p = acct.PendingSignInPrompt;
            if (p == null || string.IsNullOrEmpty(p.UserCode))
            {
                AddText("Starting sign-in…", true, 9f, false);
            }
            else
            {
                AddText(RymiqAccountView.EnterCodeLabel, true, 9f, false);
                Label code = AddText(RymiqAccountView.FormatUserCode(p.UserCode), false, 20f, true);
                code.Font = new Font("Consolas", 22f, FontStyle.Bold);
            }
            ProgressBar spin = new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Size = new Size(160, 6), Margin = new Padding(0, 4, 0, 4) };
            body.Controls.Add(spin);
            AddText(RymiqAccountView.WaitingForBrowserText, true, 8.5f, false);
            string userCode = p != null ? RymiqAccountView.FormatUserCode(p.UserCode) : "";
            Button copyCode = MakeButton(RymiqAccountView.CopyCodeButtonText, false, delegate { if (userCode.Length > 0) { try { Clipboard.SetText(userCode); } catch { } } });
            copyCode.Enabled = userCode.Length > 0;
            string url = p != null ? p.LoginUrl : null;
            bool hasUrl = RymiqEndpoints.IsSafeLoginUrl(url);
            Button copy = MakeButton("Copy sign-in link", false, delegate { if (hasUrl) { try { Clipboard.SetText(url); } catch { } } });
            Button reopen = MakeButton("Open browser again", false, delegate
            {
                if (!hasUrl) return;
                Action<string> o = acct.BrowserOpener;
                try { if (o != null) o(url); } catch { }
            });
            copy.Enabled = reopen.Enabled = hasUrl;
            AddButtons(copyCode, copy, reopen, MakeButton("Cancel", false, acct.CancelSignIn));
        }

        private void BuildSignedIn(RymiqAccountService acct, RymiqAccountSnapshot snap)
        {
            FlowLayoutPanel head = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4), BackColor = theme.BgSidebar };
            Label title = new Label { Text = RymiqAccountView.AccountTitle(snap), AutoSize = true, UseMnemonic = false, Font = new Font("Segoe UI Semibold", 11.5f), ForeColor = theme.FgPrimary, Margin = new Padding(0, 0, 8, 0) };
            head.Controls.Add(title);
            if (!string.IsNullOrEmpty(snap.PlanLabel))
            {
                Label badge = new Label
                {
                    Text = snap.PlanLabel,
                    AutoSize = true,
                    UseMnemonic = false,
                    Font = new Font("Segoe UI Semibold", 8f),
                    ForeColor = theme.FgPrimary,
                    BackColor = Color.FromArgb(60, theme.AccentPrimary),
                    Padding = new Padding(6, 1, 6, 1),
                    Margin = new Padding(0, 4, 0, 0)
                };
                head.Controls.Add(badge);
            }
            body.Controls.Add(head);
            string status = RymiqAccountView.PlanStatusText(snap);
            if (!string.IsNullOrEmpty(status)) AddText(status, true, 8.6f, false);
            string period = RymiqAccountView.PeriodEndText(snap);
            if (!string.IsNullOrEmpty(period)) AddText(period, true, 8.6f, false);

            string credits = RymiqAccountView.CreditsText(snap);
            if (!string.IsNullOrEmpty(credits))
            {
                AddText("CREDITS", true, 8f, true);
                AddText(credits, false, 9f, false);
                AddBar(RymiqAccountView.CreditsFraction(snap), 6);
            }
            string fairUse = RymiqAccountView.DailyFairUseText(snap);
            if (!string.IsNullOrEmpty(fairUse)) AddText(fairUse, true, 8.6f, false);
            List<RymiqUsageRow> usage = RymiqAccountView.UsageRows(snap);
            if (usage.Count > 0)
            {
                AddText("USAGE", true, 8f, true);
                foreach (RymiqUsageRow u in usage)
                {
                    AddText(u.Label + ":  " + u.Text, false, 8.8f, false);
                    if (u.Fraction >= 0) AddBar(u.Fraction, 3);
                }
            }
            List<RymiqTierChoice> tiers = RymiqAccountView.TierChoices(acct);
            if (tiers.Count > 0)
            {
                AddText("MODELS", true, 8f, true);
                foreach (RymiqTierChoice t in tiers)
                {
                    Label l = AddText(t.Label + (t.Available ? "" : "  —  " + RymiqAccountView.UpgradeHint), false, 9f, true);
                    if (!t.Available) l.ForeColor = AgentTrustColors.Warning(theme);
                    if (!string.IsNullOrEmpty(t.Description)) AddText(t.Description, true, 8.4f, false);
                }
            }
            string route = RymiqAccountView.LastRouteText(snap);
            if (!string.IsNullOrEmpty(route)) AddText(route, true, 8.4f, false);
            string store = RymiqAccountView.TokenStoreText(snap);
            if (!string.IsNullOrEmpty(store)) AddText(store, true, 8.4f, false);

            string billing = snap.BillingUrl;
            Button manage = string.IsNullOrEmpty(billing) ? null : MakeButton("Manage plan", true, delegate { RymiqEndpoints.OpenUrlInBrowser(billing); });
            AddButtons(manage, MakeButton("Refresh", manage == null, owner.RefreshRymiqAccountWin), MakeButton("Sign out", false, owner.RymiqSignOutWin));
        }
    }
}
