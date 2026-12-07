using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using codeLess.AvaloniaApp;
using codeLess.Core;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// Rymiq AI in the Avalonia workbench, against <see cref="FakeRymiqGateway"/>: account panel states, status item,
    /// tier picker with server labels, inline suggestions (ghost text), commands, chat streaming, error actions and the
    /// Settings dialog's provider rows. Temp settings dir + file token store: never the real keychain or settings.
    /// </summary>
    [Collection("SequentialWorkbench")]
    public class RymiqWorkbenchHeadlessTests : IDisposable
    {
        private readonly string settingsDir = RymiqTestUtil.NewTempDir();
        private readonly string tokenDir = RymiqTestUtil.NewTempDir();
        private readonly string ws = RymiqTestUtil.NewTempDir();
        private readonly string prevSettingsDir = Environment.GetEnvironmentVariable("CODELESS_SETTINGS_DIR");
        private readonly string prevSecretStore = Environment.GetEnvironmentVariable("CODELESS_SECRET_STORE");
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();
        private readonly List<MainWindow> windows = new List<MainWindow>();

        public RymiqWorkbenchHeadlessTests()
        {
            Environment.SetEnvironmentVariable("CODELESS_SETTINGS_DIR", settingsDir);
            Environment.SetEnvironmentVariable("CODELESS_SECRET_STORE", "file");
        }

        public void Dispose()
        {
            foreach (var w in windows) { try { w.SuppressUnsavedPrompts = true; w.Close(); } catch { } }
            try { Dispatcher.UIThread.RunJobs(); } catch { }
            gw.Dispose();
            Environment.SetEnvironmentVariable("CODELESS_SETTINGS_DIR", prevSettingsDir);
            Environment.SetEnvironmentVariable("CODELESS_SECRET_STORE", prevSecretStore);
            RymiqTestUtil.TryDelete(settingsDir);
            RymiqTestUtil.TryDelete(tokenDir);
            RymiqTestUtil.TryDelete(ws);
        }

        private MainWindow Open(RymiqAccountService acct, string provider = null)
        {
            var w = new MainWindow(ws) { SuppressUnsavedPrompts = true, Width = 1400, Height = 900 };
            windows.Add(w);
            w.RymiqAccount = acct;
            w.Show();
            Dispatcher.UIThread.RunJobs();
            if (provider != null) w.SelectChatProvider(provider);
            Dispatcher.UIThread.RunJobs();
            return w;
        }

        private static async Task<bool> WaitUntil(Func<bool> cond, int timeoutMs = 8000)
        {
            var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < end)
            {
                Dispatcher.UIThread.RunJobs();
                if (cond()) return true;
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();
            return cond();
        }

        private async Task<RymiqAccountService> SignedIn()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, tokenDir);
            await a.GetMeAsync(CancellationToken.None);
            return a;
        }

        private static void Render(AvaloniaVirtualEditorCanvas canvas)
        {
            canvas.Measure(new Size(900, 600));
            canvas.Arrange(new Rect(0, 0, 900, 600));
            using (var bmp = new RenderTargetBitmap(new PixelSize(10, 10)))
            using (var ctx = bmp.CreateDrawingContext())
                canvas.Render(ctx);
        }

        private static void Type(AvaloniaVirtualEditorCanvas canvas, string text)
        {
            foreach (char ch in text)
                canvas.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = ch.ToString() });
        }

        private static void Press(AvaloniaVirtualEditorCanvas canvas, Key key, KeyModifiers mods = KeyModifiers.None)
        {
            canvas.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = mods });
        }

        // ------------------------------------------------------------------ account panel + status item

        [AvaloniaFact]
        public void AccountPanel_SignedOut_OffersSignInAndByok_StatusItemOnlyForRymiq()
        {
            var w = Open(RymiqTestUtil.NewAccount(gw, tokenDir));
            Assert.Equal("", w.RymiqStatusItemText); // signed out, another provider: nothing in the status bar
            w.ShowRymiqAccountPanel();
            Dispatcher.UIThread.RunJobs();
            Assert.True(w.IsRymiqAccountPanelOpen);
            Assert.Equal("signedOut", w.RymiqAccountPanelState);
            string text = w.RymiqAccountPanelText;
            Assert.Contains(RymiqAccountView.SignInButtonText, text);
            Assert.Contains(RymiqAccountView.ByokAlternativeText, text);
            Assert.NotNull(w.FindRymiqPanelControl("RymiqByokLink"));

            w.SelectChatProvider("Rymiq AI");
            Assert.Equal("Sign in", w.RymiqStatusItemText);
            Assert.True(w.IsChatRymiqSignInPromptVisible);
        }

        [AvaloniaFact]
        public async Task SignIn_ShowsCodeInPanel_ThenPlanCreditsUsageAndTiers()
        {
            gw.PendingPollsBeforeApproval = int.MaxValue;
            var acct = RymiqTestUtil.NewAccount(gw, tokenDir);
            var w = Open(acct, "rymiq");
            w.StartRymiqSignIn();
            Assert.True(w.IsRymiqAccountPanelOpen);
            Assert.True(await WaitUntil(() => w.RymiqAccountPanelText.Contains("KQ7M-4HXT")), w.RymiqAccountPanelText);
            Assert.Equal("signingIn", w.RymiqAccountPanelState);
            string signing = w.RymiqAccountPanelText;
            Assert.Contains(RymiqAccountView.EnterCodeLabel, signing);
            Assert.DoesNotContain("Confirm", signing);
            Assert.Contains("in your browser", signing);
            Assert.Contains("Copy sign-in link", signing);
            Assert.Contains(RymiqAccountView.CopyCodeButtonText, signing);
            Assert.Contains(RymiqAccountView.WaitingForBrowserText, signing);
            Assert.Contains("Open browser again", signing);
            Assert.Contains("Cancel", signing);
            Assert.Equal("Rymiq · Signing in…", w.RymiqStatusItemText);

            gw.PendingPollsBeforeApproval = 0;
            Assert.True(await WaitUntil(() => w.RymiqAccountPanelState == "signedIn" && w.RymiqAccountPanelText.Contains("(srv)")), w.RymiqAccountPanelText);
            string t = w.RymiqAccountPanelText;
            Assert.Contains("Plan A", t);
            Assert.Contains("40 requests · uses credits", t);     // credit-billed tier, not "unlimited"
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(t, "uses credits"));  // High Thinking is off this plan: no row
            Assert.Contains("Dec 31, 2026", t);
            Assert.Contains("$1.23 of $9.99 used", t);
            Assert.Contains("120 / 200", t);
            Assert.Contains("unlimited", t);
            Assert.Contains("Economy (srv)", t);
            Assert.Contains("High Thinking (srv)", t);
            Assert.Contains(RymiqAccountView.UpgradeHint, t);
            Assert.Contains("Manage plan", t);
            Assert.Contains("Refresh", t);
            Assert.Contains("Sign out", t);
            Assert.Contains("Session stored in", t);
            Assert.Equal("Rymiq · Plan A", w.RymiqStatusItemText);
            Assert.Contains("$1.23", w.RymiqStatusItemTooltip);
            Assert.False(w.IsChatRymiqSignInPromptVisible);

            string opened = null;
            w.RymiqUrlOpenerForTests = u => opened = u;
            ((Button)w.FindRymiqPanelControl("RymiqManagePlanBtn")).RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(gw.WebUrl + "/#ide", opened);
        }

        [AvaloniaFact]
        public async Task SessionRevoked_ShowsNotification()
        {
            var acct = await SignedIn();
            var w = Open(acct, "rymiq");
            acct.HandleSessionEnded("session_revoked", "Your session was revoked.");
            Assert.True(await WaitUntil(() => w.RymiqNotificationText.Length > 0));
            Assert.Contains("Sign In", w.RymiqNotificationActions);
            Assert.Equal("Sign in", w.RymiqStatusItemText);
        }

        // ------------------------------------------------------------------ model picker

        [AvaloniaFact]
        public async Task ModelPicker_ListsThreeServerTiers_PersistsChoice_UpgradeForUnavailable()
        {
            var acct = await SignedIn();
            var w = Open(acct, "Rymiq AI");
            Assert.Equal(new[] { "Economy (srv)", "Balanced (srv)", "High Thinking (srv) — Upgrade" }, w.ChatModelPickerItems);
            Assert.Equal("Balanced (srv)", w.ChatModelPickerSelection);

            var combo = w.GetLogicalDescendants().OfType<ComboBox>().First(c => c.ItemsSource is List<RymiqTierChoice>);
            combo.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(RymiqModels.Economy, w.CurrentSettings.ActiveModel);
            Assert.Equal(RymiqModels.Economy, RymiqAccountView.SavedTier(w.CurrentSettings));
            Assert.Equal(RymiqModels.Economy, w.HarnessEngine.Vendors.First(v => v.Id == "rymiq").SelectedModel);

            combo.SelectedIndex = 2; // not on this plan
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(RymiqModels.Economy, w.CurrentSettings.ActiveModel);
            Assert.Equal("Economy (srv)", w.ChatModelPickerSelection);
            Assert.Contains("not included", w.RymiqNotificationText);
            Assert.Contains("Upgrade", w.RymiqNotificationActions);
        }

        [AvaloniaFact]
        public void ModelPicker_SignedOut_SendKeepsPromptAndShowsSignInPrompt()
        {
            var w = Open(RymiqTestUtil.NewAccount(gw, tokenDir), "rymiq");
            Assert.Equal(3, w.ChatModelPickerItems.Count); // fallback labels until /me
            var input = w.GetLogicalDescendants().OfType<TextBox>().First(t => t.Name == "ChatPromptInput");
            input.Text = "explain this";
            w.SubmitChatMessage();
            Assert.Equal("explain this", input.Text);
            Assert.True(w.IsChatRymiqSignInPromptVisible);
            Assert.DoesNotContain(w.AgentFeed.Items, i => i.Role == "user");
        }

        // ------------------------------------------------------------------ inline suggestions

        [AvaloniaFact]
        public async Task GhostText_Appears_TypeThrough_TabAccepts_EscDismisses_MultiLine()
        {
            var acct = await SignedIn();
            string path = Path.Combine(ws, "calc.cs");
            File.WriteAllText(path, "var total = ");
            var w = Open(acct, "rymiq");
            string reply = "ath.Max(a, b);";
            w.InlineCompletionProviderOverride = (ctx, v, ct) => Task.FromResult(reply);
            var tab = w.OpenFileInTab(path, preview: false);
            var canvas = w.PrimaryEditor.Canvas;
            Render(canvas);
            tab.CursorLine = 0; tab.CursorCol = tab.Lines[0].Length;
            Assert.False(w.IsAgentEngineCreated && w.InlineCompletions != null && w.InlineCompletions.ProviderRequestCount > 0);

            Type(canvas, "M");
            Assert.True(await WaitUntil(() => w.PrimaryEditor.IsInlineSuggestionVisible), w.InlineCompletions?.LastSkipReason);
            Assert.Equal("ath.Max(a, b);", w.PrimaryEditor.InlineSuggestionText);
            Assert.True(w.IsInlineSuggestionVisible);
            Render(canvas);
            Assert.Equal(1, canvas.LastFrameGhostLineCount);

            Type(canvas, "a"); // type-through: the rest stays, no new request
            Assert.True(w.PrimaryEditor.IsInlineSuggestionVisible);
            Assert.Equal("th.Max(a, b);", w.PrimaryEditor.InlineSuggestionText);

            Press(canvas, Key.Tab);
            Assert.Equal("var total = Math.Max(a, b);", tab.Lines[0]);

            // Esc dismisses (explicit trigger bypasses the debounce)
            reply = "// done";
            w.TriggerInlineSuggestionCommand();
            Assert.True(await WaitUntil(() => w.PrimaryEditor.IsInlineSuggestionVisible));
            Press(canvas, Key.Escape);
            Assert.False(w.PrimaryEditor.IsInlineSuggestionVisible);
            Assert.Equal("var total = Math.Max(a, b);", tab.Lines[0]);

            // Multi-line ghost: extra lines render below the caret line; a caret jump hides it
            reply = "\nConsole.WriteLine(total);\nreturn total;";
            Type(canvas, " "); // new position (the previous one is cached); debounced request
            Assert.Equal("var total = Math.Max(a, b); ", tab.Lines[0]);
            Assert.True(await WaitUntil(() => w.PrimaryEditor.IsInlineSuggestionVisible));
            Render(canvas);
            Assert.Equal(3, canvas.LastFrameGhostLineCount);
            Press(canvas, Key.Left);
            Assert.False(w.PrimaryEditor.IsInlineSuggestionVisible);
        }

        [AvaloniaFact]
        public async Task GhostText_FromGatewayRealtime_AndToggleTurnsItOff()
        {
            var acct = await SignedIn();
            string path = Path.Combine(ws, "app.py");
            File.WriteAllText(path, "def run():\n    return ");
            var w = Open(acct, "rymiq");
            var tab = w.OpenFileInTab(path, preview: false);
            var canvas = w.PrimaryEditor.Canvas;
            Render(canvas);
            tab.CursorLine = 1; tab.CursorCol = tab.Lines[1].Length;
            Type(canvas, "x");
            Assert.True(await WaitUntil(() => w.PrimaryEditor.IsInlineSuggestionVisible, 10000), w.InlineCompletions?.LastSkipReason);
            Assert.Equal(gw.CompletionText, w.PrimaryEditor.InlineSuggestionText);

            bool before = w.CurrentSettings.EnableInlineGhostText;
            try
            {
                w.ToggleInlineSuggestions();
                Assert.False(w.CurrentSettings.EnableInlineGhostText);
                Assert.False(w.PrimaryEditor.IsInlineSuggestionVisible);
                Type(canvas, "y");
                await Task.Delay(300);
                Dispatcher.UIThread.RunJobs();
                Assert.False(w.PrimaryEditor.IsInlineSuggestionVisible);
            }
            finally { w.CurrentSettings.EnableInlineGhostText = before; }
        }

        [AvaloniaFact]
        public async Task InlineFailures_ShowSubtleStatusAtMostOncePerMinute()
        {
            var acct = await SignedIn();
            string path = Path.Combine(ws, "f.cs");
            File.WriteAllText(path, "int a = ");
            var w = Open(acct, "rymiq");
            int calls = 0;
            w.InlineCompletionProviderOverride = (ctx, v, ct) => { Interlocked.Increment(ref calls); throw new InvalidOperationException("boom " + calls); };
            var tab = w.OpenFileInTab(path, preview: false);
            var canvas = w.PrimaryEditor.Canvas;
            tab.CursorLine = 0; tab.CursorCol = tab.Lines[0].Length;
            w.TriggerInlineSuggestionCommand();
            Assert.True(await WaitUntil(() => w.LastInlineFailureStatus.Length > 0));
            Assert.Contains("boom 1", w.LastInlineFailureStatus);
            w.TriggerInlineSuggestionCommand();
            Assert.True(await WaitUntil(() => calls >= 2));
            await Task.Delay(100);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("boom 1", w.LastInlineFailureStatus); // second failure within the minute: not shown again
            Assert.False(w.ModalHost.IsVisible);
        }

        // ------------------------------------------------------------------ commands

        [AvaloniaFact]
        public void Commands_AreRegistered_Bound_AndInPalette()
        {
            var w = Open(RymiqTestUtil.NewAccount(gw, tokenDir));
            var ids = new[] { "rymiq.signIn", "rymiq.signOut", "rymiq.showAccount", "editor.action.inlineSuggest.trigger", "editor.action.inlineSuggest.hide", "editor.action.inlineSuggest.toggle" };
            foreach (var id in ids)
            {
                Assert.Contains(CommandRegistry.AllCommands, c => c.Id == id);
                Assert.True(w.KeybindingManager.HasCommand(id), id);
            }
            var trigger = CommandRegistry.AllCommands.First(c => c.Id == "editor.action.inlineSuggest.trigger");
            Assert.Equal("alt+\\", trigger.DefaultKeyMac);
            Assert.Equal("alt+\\", trigger.DefaultKeyWin);
            var hide = CommandRegistry.AllCommands.First(c => c.Id == "editor.action.inlineSuggest.hide");
            Assert.Equal("inlineSuggestionVisible", hide.When);
            var palette = w.BuildAllPaletteCommands();
            Assert.Contains(palette, p => p.Title == "Rymiq AI: Sign In" && p.Id == "rymiq.signIn");
            Assert.Contains(palette, p => p.Title == "Toggle Inline Suggestions" && p.Id == "editor.action.inlineSuggest.toggle");
            Assert.Contains(palette, p => p.Id == "editor.action.inlineSuggest.trigger" && !string.IsNullOrEmpty(p.Shortcut));

            w.KeybindingManager.ExecuteCommand("rymiq.showAccount");
            Assert.True(w.IsRymiqAccountPanelOpen);
        }

        // ------------------------------------------------------------------ chat streaming + errors

        [AvaloniaFact]
        public async Task ChatStreaming_ReachesTheFeed_ThenFinalReplyReplacesIt()
        {
            var acct = await SignedIn();
            var w = Open(acct, "rymiq");
            w.AwaitChatTurnsAsynchronously = true;
            string reply = await w.SendChatMessageAsync("say hi");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Hello", reply);
            Assert.True(w.ChatStreamUpdateCount > 0);
            Assert.Contains("Hello ", w.LastStreamedChatText);
            Assert.DoesNotContain(w.AgentFeed.Items, i => i.IsStreaming);
            Assert.Contains(w.AgentFeed.Items, i => i.Role == "assistant" && (i.Content ?? "").Contains("Hello"));
        }

        [AvaloniaFact]
        public async Task ChatQuotaError_OffersUpgradeAndSwitchToEconomy()
        {
            var acct = await SignedIn();
            gw.ChatErrorResponder = r => (402, "{\"error\":{\"code\":\"quota_exceeded\",\"message\":\"Quota used.\",\"upgrade_url\":\"" + gw.WebUrl + "/#ide\",\"fallback_model\":\"economy\"}}", null);
            var w = Open(acct, "rymiq");
            w.AwaitChatTurnsAsynchronously = true;
            await w.SendChatMessageAsync("big task");
            Dispatcher.UIThread.RunJobs();
            var card = w.AgentFeed.Items.Last(i => i.Role == "error");
            var labels = card.Actions.Select(a => a.Label).ToList();
            Assert.Contains("Upgrade", labels);
            Assert.Contains("Switch to Economy (srv)", labels); // the tier label comes from the server (/me)
            card.Actions.First(a => a.Label == "Switch to Economy (srv)").Run();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(RymiqModels.Economy, w.CurrentSettings.ActiveModel);
            Assert.Contains("Retry", w.RymiqNotificationActions);
        }

        // ------------------------------------------------------------------ settings dialog

        [AvaloniaFact]
        public async Task SettingsDialog_HidesKeyForRymiq_ShowsAccountTierAndAutocomplete()
        {
            var acct = await SignedIn();
            var w = Open(acct, "rymiq");
            w.ShowSettingsModal();
            Dispatcher.UIThread.RunJobs();
            var body = w.ModalHost.ActiveDialogBody;
            T Find<T>(string name) where T : Control => body.GetLogicalDescendants().OfType<T>().First(c => c.Name == name);
            Assert.False(Find<Control>(SettingsDialogView.ApiKeyRowName).IsVisible);
            Assert.False(Find<Control>(SettingsDialogView.ModelRowName).IsVisible);
            Assert.True(Find<Control>(SettingsDialogView.RymiqAccountRowName).IsVisible);
            var tiers = Find<ComboBox>(SettingsDialogView.RymiqTierComboName);
            Assert.Equal(new[] { "Economy (srv)", "Balanced (srv)", "High Thinking (srv) — Upgrade" }, ((IEnumerable<RymiqTierChoice>)tiers.ItemsSource).Select(c => c.DisplayText));
            Assert.Contains(body.GetLogicalDescendants().OfType<TextBlock>(), t => (t.Text ?? "").StartsWith("Signed in as"));
            Assert.NotNull(Find<CheckBox>(SettingsDialogView.InlineSuggestCheckName));
            Assert.NotNull(Find<TextBox>(SettingsDialogView.AutocompleteModelBoxName));
            Assert.NotNull(Find<TextBox>(SettingsDialogView.InlineDebounceBoxName));

            var provider = Find<ComboBox>(SettingsDialogView.ProviderComboName);
            provider.SelectedIndex = ((IEnumerable<string>)provider.ItemsSource).ToList().FindIndex(n => n.Contains("OpenAI"));
            Dispatcher.UIThread.RunJobs();
            Assert.True(Find<Control>(SettingsDialogView.ApiKeyRowName).IsVisible);
            Assert.False(Find<Control>(SettingsDialogView.RymiqAccountRowName).IsVisible);

            provider.SelectedIndex = ((IEnumerable<string>)provider.ItemsSource).ToList().FindIndex(n => n.Contains("Rymiq"));
            tiers.SelectedIndex = 0;
            Find<TextBox>(SettingsDialogView.InlineDebounceBoxName).Text = "90";
            Find<Button>(SettingsDialogView.SaveName).RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(RymiqModels.Economy, w.CurrentSettings.ActiveModel);
            Assert.Equal(90, w.CurrentSettings.InlineCompletionDebounceMs);
        }
    }
}
