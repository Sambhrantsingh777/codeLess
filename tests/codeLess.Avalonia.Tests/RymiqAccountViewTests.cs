using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// Shared (Core, C# 5) presentation logic of the Rymiq AI UI used by both workbenches: status bar text, credits,
    /// usage rows, tier choices from the server, tier persistence, error actions, the once-a-minute gate and the inline
    /// suggestion anchor rules. Plain facts, no UI, no process-wide state.
    /// </summary>
    public class RymiqAccountViewTests : IDisposable
    {
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();
        private readonly string dir = RymiqTestUtil.NewTempDir();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        private static RymiqAccountSnapshot Signed(string plan = "Plan A")
        {
            var s = new RymiqAccountSnapshot { State = RymiqAccountState.SignedIn, Email = "dev@example.com", PlanLabel = plan, CreditsUsedMicros = 1230000, CreditsIncludedMicros = 9990000, LastRouteLabel = "Route X" };
            s.Models.Add(new RymiqModelInfo { Id = "economy", Label = "Eco (srv)" });
            s.Models.Add(new RymiqModelInfo { Id = "high-thinking", Label = "Deep (srv)", Available = false });
            s.Usage.Add(new RymiqUsageMeter { Key = "autocomplete", Used = 1800, Limit = null });
            s.Usage.Add(new RymiqUsageMeter { Key = "economy", Used = 120, Limit = 200 });
            s.Usage.Add(new RymiqUsageMeter { Key = "high_thinking", Used = 5, Limit = 0 });
            return s;
        }

        [Fact]
        public void StatusBar_SignedInShowsServerPlan_SignedOutOnlyForRymiq()
        {
            Assert.Equal("Rymiq · Plan A", RymiqAccountView.StatusBarText(Signed(), false));
            Assert.Equal("Rymiq", RymiqAccountView.StatusBarText(Signed(""), true));
            var outSnap = new RymiqAccountSnapshot();
            Assert.Null(RymiqAccountView.StatusBarText(outSnap, false));
            Assert.Equal("Sign in", RymiqAccountView.StatusBarText(outSnap, true));
            Assert.Null(RymiqAccountView.StatusBarText(new RymiqAccountSnapshot { State = RymiqAccountState.SigningIn }, false));

            string tip = RymiqAccountView.StatusBarTooltip(Signed());
            Assert.Contains("$1.23 of $9.99 used", tip);
            Assert.Contains("Route X", tip);
            Assert.Contains("signed out", RymiqAccountView.StatusBarTooltip(outSnap));
        }

        [Fact]
        public void CreditBilledTiers_AreNotUnlimited_AndTiersOffThePlanAreHidden()
        {
            var s = new RymiqAccountSnapshot { State = RymiqAccountState.SignedIn };
            s.Models.Add(new RymiqModelInfo { Id = "balanced", Label = "Balanced" });
            s.Models.Add(new RymiqModelInfo { Id = "high-thinking", Label = "High Thinking", Available = false });
            s.Usage.Add(new RymiqUsageMeter { Key = "balanced", Used = 2, Limit = null, Billing = "credits" });
            s.Usage.Add(new RymiqUsageMeter { Key = "high_thinking", Used = 0, Limit = null, Billing = "credits" });
            var rows = RymiqAccountView.UsageRows(s);
            Assert.Single(rows);
            Assert.Equal("2 requests · uses credits", rows[0].Text);
            Assert.False(rows[0].IsUnlimited);
            Assert.DoesNotContain(rows, r => r.Text.Contains("unlimited"));

            Assert.Equal("<$0.01", RymiqAccountView.FormatMicros(300));
            Assert.Equal("$0.00", RymiqAccountView.FormatMicros(0));
            Assert.Equal("Approve in your browser · code KQ7M-4HXT", RymiqAccountView.EnterCodeText("kq7m-4hxt"));
        }

        [Fact]
        public void Credits_Usage_Period_AreFormattedFromServerValues()
        {
            var s = Signed();
            Assert.Equal("$1.23 of $9.99 used", RymiqAccountView.CreditsText(s));
            Assert.Equal(0.123, RymiqAccountView.CreditsFraction(s), 3);
            Assert.Equal("", RymiqAccountView.CreditsText(new RymiqAccountSnapshot()));
            Assert.Equal(-1, RymiqAccountView.CreditsFraction(new RymiqAccountSnapshot()));

            var rows = RymiqAccountView.UsageRows(s);
            Assert.Equal(3, rows.Count);
            Assert.Equal("Autocomplete", rows[0].Label);
            Assert.Equal("1,800 · unlimited", rows[0].Text);
            Assert.True(rows[0].IsUnlimited);
            Assert.Equal(-1, rows[0].Fraction);
            Assert.Equal("Eco (srv)", rows[1].Label);  // tier key → server label
            Assert.Equal("120 / 200", rows[1].Text);
            Assert.Equal(0.6, rows[1].Fraction, 3);
            Assert.Equal("Deep (srv)", rows[2].Label); // high_thinking → high-thinking
            Assert.Equal(1, rows[2].Fraction);

            s.PeriodEnd = "2026-12-31T00:00:00Z";
            Assert.Equal("Current period ends Dec 31, 2026", RymiqAccountView.PeriodEndText(s));
            s.PeriodEnd = "end of month";
            Assert.Equal("Current period ends end of month", RymiqAccountView.PeriodEndText(s));
            s.PlanStatus = "grace";
            Assert.Equal("Grace period", RymiqAccountView.PlanStatusText(s));
            s.TokenStoreName = "macOS Keychain";
            s.TokenStoreIsHardwareBacked = true;
            Assert.Equal("Session stored in macOS Keychain", RymiqAccountView.TokenStoreText(s));
        }

        [Fact]
        public async Task TierChoices_UseServerLabelsAndAvailability_FallbackBeforeMe()
        {
            var fresh = RymiqTestUtil.NewAccount(gw, dir);
            var before = RymiqAccountView.TierChoices(fresh);
            Assert.Equal(RymiqModels.TierIds, before.ConvertAll(c => c.Id).ToArray());
            Assert.All(before, c => Assert.True(c.Available));

            var acct = await RymiqTestUtil.SignedInAccount(gw, dir);
            await acct.GetMeAsync(CancellationToken.None);
            var tiers = RymiqAccountView.TierChoices(acct);
            Assert.Equal(new[] { "Economy (srv)", "Balanced (srv)", "High Thinking (srv) — Upgrade" }, tiers.ConvertAll(c => c.DisplayText).ToArray());
            Assert.False(tiers[2].Available);
            Assert.Equal(1, RymiqAccountView.IndexOfTier(tiers, "balanced"));
            Assert.Equal(1, RymiqAccountView.IndexOfTier(tiers, "unknown")); // normalized to Balanced
        }

        [Fact]
        public void TierPersistence_UsesTheRymiqVendorEntry()
        {
            var settings = new IdePersistentSettings();
            Assert.Null(RymiqAccountView.SavedTier(settings));
            Assert.Equal(RymiqModels.Balanced, RymiqAccountView.CurrentTier(settings, "gpt-4o"));
            RymiqAccountView.RememberTier(settings, "not-a-tier");
            Assert.Null(RymiqAccountView.SavedTier(settings));
            RymiqAccountView.RememberTier(settings, RymiqModels.Economy);
            Assert.Equal(RymiqModels.Economy, RymiqAccountView.SavedTier(settings));
            Assert.Equal(RymiqModels.Economy, RymiqAccountView.CurrentTier(settings, "claude-sonnet"));
            Assert.Equal(RymiqModels.HighThinking, RymiqAccountView.CurrentTier(settings, RymiqModels.HighThinking));
            RymiqAccountView.RememberTier(settings, RymiqModels.HighThinking);
            Assert.Single(settings.Vendors, v => v.Id == "rymiq");
        }

        [Fact]
        public void ErrorActions_FollowServerFields()
        {
            var quota = new RymiqApiException("Quota used.") { Status = 402, Code = "quota_exceeded", UpgradeUrl = "https://rymiq.test/#ide", FallbackModel = "economy" };
            Assert.True(RymiqAccountView.CanUpgrade(quota));
            Assert.True(RymiqAccountView.CanSwitchToEconomy(quota, RymiqModels.Balanced));
            Assert.False(RymiqAccountView.CanSwitchToEconomy(quota, RymiqModels.Economy));
            Assert.False(RymiqAccountView.NeedsSignIn(quota));
            Assert.True(RymiqAccountView.NeedsSignIn(RymiqApiException.NotSignedIn()));
            Assert.Same(quota, RymiqAccountView.FindApiError(new AggregateException(new InvalidOperationException("x", quota))));
            Assert.Null(RymiqAccountView.SignedOutNotice(new RymiqSignedOutEventArgs { Reason = "signed_out" }));
            Assert.Contains("password or session changed", RymiqAccountView.SignedOutNotice(new RymiqSignedOutEventArgs { Reason = "session_revoked" }));
            Assert.Equal("No inline suggestion: large file", RymiqAccountView.SkipReasonStatus("large file"));
            Assert.StartsWith("Inline suggestions: boom", RymiqAccountView.InlineFailureStatus(new Exception("boom\nmore")));
        }

        [Fact]
        public void RateGate_PassesOncePerInterval()
        {
            var gate = new RateGate(TimeSpan.FromMinutes(1));
            var t0 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
            Assert.True(gate.TryPass(t0));
            Assert.False(gate.TryPass(t0.AddSeconds(30)));
            Assert.True(gate.TryPass(t0.AddSeconds(61)));
            gate.Reset();
            Assert.True(gate.TryPass(t0.AddSeconds(62)));
        }

        [Fact]
        public void InlineSuggestionRules_AnchorClearAndApply()
        {
            var buf = new EditorTabBuffer();
            buf.Lines = new List<string> { "var x = " };
            buf.CursorLine = 0; buf.CursorCol = 8;
            Assert.False(InlineSuggestionRules.CaretLeftAnchor(buf));
            buf.GhostText = "42;"; buf.GhostLine = 0; buf.GhostCol = 8;
            Assert.False(InlineSuggestionRules.CaretLeftAnchor(buf));
            buf.CursorCol = 3;
            Assert.True(InlineSuggestionRules.CaretLeftAnchor(buf));
            Assert.True(InlineSuggestionRules.Clear(buf));
            Assert.Null(buf.GhostText);
            Assert.Equal(-1, buf.GhostLine);
            Assert.False(InlineSuggestionRules.Clear(buf));
            Assert.False(InlineSuggestionRules.TryApply(null, buf, null));
        }
    }
}
