using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace codeLess.Studio
{
    /// <summary>One usage counter row of the account panel (label from the server's tier list when it names a tier).</summary>
    public sealed class RymiqUsageRow
    {
        public string Key = "";
        public string Label = "";
        /// <summary>"120 / 200", "1,800 · unlimited" or "40 requests · uses credits".</summary>
        public string Text = "";
        /// <summary>0..1 for limited counters, -1 for unlimited ones.</summary>
        public double Fraction = -1;
        public bool IsUnlimited;
    }

    /// <summary>A tier as offered by a model picker: id + server label / description / availability.</summary>
    public sealed class RymiqTierChoice
    {
        public string Id = "";
        public string Label = "";
        public string Description = "";
        public bool Available = true;
        /// <summary>"Upgrade" for tiers the server marked unavailable on this plan ("" otherwise).</summary>
        public string Hint = "";

        /// <summary>"High Thinking" or "High Thinking — Upgrade".</summary>
        public string DisplayText
        {
            get { return string.IsNullOrEmpty(Hint) ? Label : Label + " — " + Hint; }
        }

        public override string ToString()
        {
            return DisplayText;
        }
    }

    /// <summary>
    /// Presentation helpers for the Rymiq AI account UI shared by both workbenches (status bar item, account panel, model
    /// pickers, notifications). Everything shown comes from the server's account snapshot: the client only formats it
    /// (no plans, prices, quotas or routing here). Strict C# 5.
    /// </summary>
    public static class RymiqAccountView
    {
        public const string SignInButtonText = "Sign in to Rymiq AI";
        public const string ByokAlternativeText = "Or use your own API keys or local Ollama — free, forever (BYOK)";
        public const string UpgradeHint = "Upgrade";
        public const string CopyCodeButtonText = "Copy code";
        /// <summary>Progress line under the code while the IDE waits for the browser.</summary>
        public const string WaitingForBrowserText = "Waiting for you to approve in the browser…";

        /// <summary>Status bar text: "Rymiq · &lt;Plan label&gt;" when signed in, "Sign in" (only when Rymiq is the active provider) or null (hidden).</summary>
        public static string StatusBarText(RymiqAccountSnapshot s, bool activeProviderIsRymiq)
        {
            if (s == null) return activeProviderIsRymiq ? "Sign in" : null;
            if (s.State == RymiqAccountState.SignedIn)
            {
                string plan = (s.PlanLabel ?? "").Trim();
                return plan.Length > 0 ? "Rymiq · " + plan : "Rymiq";
            }
            if (s.State == RymiqAccountState.SigningIn) return activeProviderIsRymiq ? "Rymiq · Signing in…" : null;
            return activeProviderIsRymiq ? "Sign in" : null;
        }

        /// <summary>Tooltip of the status bar item: plan, credits used / included, last routed model (all server values).</summary>
        public static string StatusBarTooltip(RymiqAccountSnapshot s)
        {
            if (s == null || s.State != RymiqAccountState.SignedIn)
                return "Rymiq AI: signed out — click to sign in (or use your own API keys)";
            List<string> lines = new List<string>();
            string who = !string.IsNullOrEmpty(s.Email) ? s.Email : s.Name;
            string plan = string.IsNullOrEmpty(s.PlanLabel) ? "" : " — " + s.PlanLabel;
            lines.Add("Rymiq AI" + plan + (string.IsNullOrEmpty(who) ? "" : " (" + who + ")"));
            string credits = CreditsText(s);
            if (credits.Length > 0) lines.Add("Credits: " + credits);
            if (!string.IsNullOrEmpty(s.LastRouteLabel)) lines.Add("Last model: " + s.LastRouteLabel);
            lines.Add("Click to manage your Rymiq AI account");
            return string.Join("\n", lines.ToArray());
        }

        /// <summary>"$1.23 of $9.99 used" (server values; "" when the server reported no included credits).</summary>
        public static string CreditsText(RymiqAccountSnapshot s)
        {
            if (s == null || (s.CreditsIncludedMicros <= 0 && s.CreditsUsedMicros <= 0)) return "";
            if (s.CreditsIncludedMicros <= 0) return FormatMicros(s.CreditsUsedMicros) + " used";
            return FormatMicros(s.CreditsUsedMicros) + " of " + FormatMicros(s.CreditsIncludedMicros) + " used";
        }

        /// <summary>Used / included credits in 0..1, or -1 when the server reported no included credits.</summary>
        public static double CreditsFraction(RymiqAccountSnapshot s)
        {
            if (s == null || s.CreditsIncludedMicros <= 0) return -1;
            double f = (double)s.CreditsUsedMicros / s.CreditsIncludedMicros;
            return f < 0 ? 0 : (f > 1 ? 1 : f);
        }

        /// <summary>Credit micro-units (millionths of a US dollar) as "$1.23".</summary>
        public static string FormatMicros(long micros)
        {
            decimal dollars = micros / 1000000m;
            if (dollars > 0 && dollars < 0.01m) return "<$0.01";
            return "$" + dollars.ToString("#,0.00", CultureInfo.InvariantCulture);
        }

        public static string FormatCount(long n)
        {
            return n.ToString("#,0", CultureInfo.InvariantCulture);
        }

        /// <summary>"Today's fair use: 21%" when the server reported a daily fair-use cap ("" otherwise).</summary>
        public static string DailyFairUseText(RymiqAccountSnapshot s)
        {
            if (s == null || s.DailyFairUseLimitMicros <= 0) return "";
            double pct = 100.0 * s.DailyFairUseUsedMicros / s.DailyFairUseLimitMicros;
            int p = (int)Math.Round(Math.Max(0, Math.Min(100, pct)), MidpointRounding.AwayFromZero);
            string text = "Today's fair use: " + p.ToString(CultureInfo.InvariantCulture) + "%";
            DateTime? resets = RymiqApiException.ParseUtc(s.DailyFairUseResetsAt);
            if (p >= 100 && resets.HasValue) text += " · resets at " + RymiqApiException.FormatLocalTime(resets.Value);
            return text;
        }

        /// <summary>Usage counters (credits excluded) with labels from the server's tier list where the key names a tier.</summary>
        public static List<RymiqUsageRow> UsageRows(RymiqAccountSnapshot s)
        {
            List<RymiqUsageRow> rows = new List<RymiqUsageRow>();
            if (s == null || s.Usage == null) return rows;
            foreach (RymiqUsageMeter u in s.Usage)
            {
                if (u == null || string.IsNullOrEmpty(u.Key)) continue;
                // A tier this plan doesn't include (the server marks it unavailable) has nothing to count.
                RymiqModelInfo tier = FindModel(u.Key, s.Models);
                if (tier != null && !tier.Available && u.Used == 0) continue;
                RymiqUsageRow r = new RymiqUsageRow();
                r.Key = u.Key;
                r.Label = UsageLabel(u.Key, s.Models);
                r.IsUnlimited = u.IsUnlimited;
                if (u.Billing == "credits" && !u.Limit.HasValue)
                {
                    r.Text = FormatCount(u.Used) + (u.Used == 1 ? " request" : " requests") + " · uses credits";
                    r.Fraction = -1;
                }
                else if (u.IsUnlimited)
                {
                    r.Text = FormatCount(u.Used) + " · unlimited";
                    r.Fraction = -1;
                }
                else
                {
                    long limit = u.Limit.Value;
                    r.Text = FormatCount(u.Used) + " / " + FormatCount(limit);
                    r.Fraction = limit <= 0 ? 1 : Math.Max(0, Math.Min(1, (double)u.Used / limit));
                }
                rows.Add(r);
            }
            return rows;
        }

        private static RymiqModelInfo FindModel(string key, List<RymiqModelInfo> models)
        {
            if (models == null) return null;
            string asTier = (key ?? "").Trim().ToLowerInvariant().Replace('_', '-');
            foreach (RymiqModelInfo m in models)
                if (m != null && string.Equals(m.Id, asTier, StringComparison.OrdinalIgnoreCase)) return m;
            return null;
        }

        /// <summary>"high_thinking" -> the server's "High Thinking" label; other keys are title-cased ("autocomplete" -> "Autocomplete").</summary>
        public static string UsageLabel(string key, List<RymiqModelInfo> models)
        {
            string k = (key ?? "").Trim();
            string asTier = k.ToLowerInvariant().Replace('_', '-');
            if (models != null)
            {
                foreach (RymiqModelInfo m in models)
                    if (m != null && string.Equals(m.Id, asTier, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(m.Label)) return m.Label;
            }
            if (RymiqModels.IsTier(asTier)) return RymiqModels.FallbackLabel(asTier);
            string[] parts = k.Replace('-', '_').Split(new char[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
                parts[i] = parts[i].Length == 0 ? parts[i] : char.ToUpperInvariant(parts[i][0]) + parts[i].Substring(1);
            return string.Join(" ", parts);
        }

        /// <summary>"Current period ends Dec 31, 2026" ("" when unknown). Unparseable server values are shown as sent.</summary>
        public static string PeriodEndText(RymiqAccountSnapshot s)
        {
            if (s == null || string.IsNullOrWhiteSpace(s.PeriodEnd)) return "";
            DateTime dt;
            string v = s.PeriodEnd.Trim();
            if (DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                v = dt.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
            return "Current period ends " + v;
        }

        /// <summary>Plan status worth showing next to the badge ("grace" -> "Grace period"); "" for active, empty, or a
        /// status that just repeats the plan's own id / label.</summary>
        public static string PlanStatusText(RymiqAccountSnapshot s)
        {
            if (s == null) return "";
            string st = (s.PlanStatus ?? "").Trim().ToLowerInvariant();
            if (st.Length == 0 || st == "active") return "";
            if (st == (s.PlanId ?? "").Trim().ToLowerInvariant() || st == (s.PlanLabel ?? "").Trim().ToLowerInvariant()) return "";
            if (st == "grace") return "Grace period";
            return char.ToUpperInvariant(st[0]) + st.Substring(1);
        }

        /// <summary>Who is signed in: "dev@example.com" (falls back to the name).</summary>
        public static string AccountTitle(RymiqAccountSnapshot s)
        {
            if (s == null) return "";
            if (!string.IsNullOrEmpty(s.Email)) return s.Email;
            return s.Name ?? "";
        }

        /// <summary>"Session stored in macOS Keychain (login keychain) (not hardware-backed)" ("" when the store was not used yet).</summary>
        public static string TokenStoreText(RymiqAccountSnapshot s)
        {
            if (s == null || string.IsNullOrEmpty(s.TokenStoreName)) return "";
            return "Session stored in " + s.TokenStoreName + (s.TokenStoreIsHardwareBacked ? "" : " (not hardware-backed)");
        }

        /// <summary>"Last request routed to &lt;model label&gt;" (server label) or "".</summary>
        public static string LastRouteText(RymiqAccountSnapshot s)
        {
            if (s == null || string.IsNullOrEmpty(s.LastRouteLabel)) return "";
            return "Last request routed to " + s.LastRouteLabel;
        }

        /// <summary>The user code formatted for display (upper case, trimmed).</summary>
        public static string FormatUserCode(string code)
        {
            return (code ?? "").Trim().ToUpperInvariant();
        }

        /// <summary>Label above the user code in the sign-in panels. On the computer that started the sign-in the browser
        /// approves with one click; it asks for the code only when opened elsewhere (another network).</summary>
        public const string EnterCodeLabel = "Approve the sign-in in your browser. If it asks for a code, enter:";

        /// <summary>"Approve in your browser · code KQ7M-4HXT" ("" without a code).</summary>
        public static string EnterCodeText(string code)
        {
            string c = FormatUserCode(code);
            return c.Length == 0 ? "" : "Approve in your browser · code " + c;
        }

        /// <summary>Notification text for a session that ended without the user signing out (null for a normal sign-out).</summary>
        public static string SignedOutNotice(RymiqSignedOutEventArgs e)
        {
            if (e == null || e.Reason == "signed_out" || string.IsNullOrEmpty(e.Reason)) return null;
            if (!string.IsNullOrEmpty(e.Message)) return e.Message;
            return e.Reason == "session_revoked"
                ? RymiqApiException.SessionRevokedMessage
                : "Rymiq AI: your session has expired. Sign in to Rymiq AI again.";
        }

        /// <summary>Tiers for a model picker: the server's labels / descriptions / availability (fallback labels before /me).</summary>
        public static List<RymiqTierChoice> TierChoices(RymiqAccountService account)
        {
            List<RymiqModelInfo> models = account != null ? account.GetModels() : null;
            List<RymiqTierChoice> list = new List<RymiqTierChoice>();
            foreach (string id in RymiqModels.TierIds)
            {
                RymiqTierChoice c = new RymiqTierChoice();
                c.Id = id;
                c.Label = RymiqModels.FallbackLabel(id);
                if (models != null)
                {
                    foreach (RymiqModelInfo m in models)
                    {
                        if (m == null || !string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrEmpty(m.Label)) c.Label = m.Label;
                        c.Description = m.Description ?? "";
                        c.Available = m.Available;
                        break;
                    }
                }
                c.Hint = c.Available ? "" : UpgradeHint;
                list.Add(c);
            }
            return list;
        }

        public static int IndexOfTier(List<RymiqTierChoice> choices, string tierId)
        {
            if (choices == null) return -1;
            string t = RymiqModels.NormalizeTier(tierId);
            for (int i = 0; i < choices.Count; i++)
                if (choices[i].Id == t) return i;
            return -1;
        }

        /// <summary>The Rymiq API error inside <paramref name="ex"/> (aggregate / inner exceptions included), or null.</summary>
        public static RymiqApiException FindApiError(Exception ex)
        {
            int guard = 0;
            while (ex != null && guard++ < 8)
            {
                RymiqApiException r = ex as RymiqApiException;
                if (r != null) return r;
                AggregateException agg = ex as AggregateException;
                if (agg != null && agg.InnerExceptions.Count > 0) { ex = agg.InnerExceptions[0]; continue; }
                ex = ex.InnerException;
            }
            return null;
        }

        /// <summary>"Upgrade" action available (the server sent a validated upgrade URL).</summary>
        public static bool CanUpgrade(RymiqApiException e)
        {
            return e != null && RymiqEndpoints.IsSafeLoginUrl(e.UpgradeUrl);
        }

        /// <summary>"Switch to Economy" offered: the server suggested the economy tier and it is not already selected.</summary>
        public static bool CanSwitchToEconomy(RymiqApiException e, string currentTier)
        {
            return string.Equals(FallbackTier(e, currentTier), RymiqModels.Economy, StringComparison.Ordinal);
        }

        /// <summary>The tier the server suggested in <c>fallback_model</c> (any tier), or null when none / already selected.
        /// Never inferred from the error code: no fallback_model, no switch action.</summary>
        public static string FallbackTier(RymiqApiException e, string currentTier)
        {
            if (e == null || string.IsNullOrEmpty(e.FallbackModel)) return null;
            string t = (e.FallbackModel ?? "").Trim().ToLowerInvariant();
            if (!RymiqModels.IsTier(t)) return null;
            return RymiqModels.NormalizeTier(currentTier) == t ? null : t;
        }

        /// <summary>"Switch to &lt;tier label from /me&gt;" for <see cref="FallbackTier"/> (null when there is no fallback).</summary>
        public static string SwitchActionLabel(RymiqApiException e, string currentTier, RymiqAccountService account)
        {
            string t = FallbackTier(e, currentTier);
            return t == null ? null : "Switch to " + RymiqModels.GetDisplayLabel(t, account);
        }

        /// <summary>The request needs a (new) sign-in: signed out, or the session was revoked / expired.</summary>
        public static bool NeedsSignIn(RymiqApiException e)
        {
            return e != null && (e.Code == "not_signed_in" || e.IsSessionEnded);
        }

        /// <summary>Subtle status-bar text for a failed inline suggestion request.</summary>
        public static string InlineFailureStatus(Exception ex)
        {
            RymiqApiException rex = FindApiError(ex);
            if (rex != null && rex.IsFairUseLimit)
                return "Inline suggestions paused" + (rex.ResetsAtUtc.HasValue ? " until " + RymiqApiException.FormatLocalTime(rex.ResetsAtUtc.Value) : "") +
                       ": today's Rymiq AI fair-use limit is reached";
            string m = ex == null ? "request failed" : (ex.Message ?? "request failed");
            m = m.Replace("\r", " ").Replace("\n", " ").Trim();
            if (m.Length > 140) m = m.Substring(0, 137) + "...";
            return "Inline suggestions: " + m;
        }

        /// <summary>
        /// Persists the chosen tier the way other model choices are persisted: the "rymiq" entry of
        /// <see cref="IdePersistentSettings.Vendors"/> (restored by the engine on start). Ignores non-tier ids.
        /// </summary>
        public static void RememberTier(IdePersistentSettings settings, string tierId)
        {
            if (settings == null || !RymiqModels.IsTier(tierId)) return;
            if (settings.Vendors == null) settings.Vendors = new List<SavedVendorEntry>();
            SavedVendorEntry entry = null;
            foreach (SavedVendorEntry v in settings.Vendors)
            {
                if (v != null && string.Equals(v.Id, RymiqEndpoints.VendorId, StringComparison.OrdinalIgnoreCase)) { entry = v; break; }
            }
            if (entry == null)
            {
                entry = new SavedVendorEntry();
                entry.Id = RymiqEndpoints.VendorId;
                entry.ApiKey = "";
                settings.Vendors.Add(entry);
            }
            entry.SelectedModel = tierId;
        }

        /// <summary>The persisted tier (null when none was chosen yet).</summary>
        public static string SavedTier(IdePersistentSettings settings)
        {
            if (settings == null || settings.Vendors == null) return null;
            foreach (SavedVendorEntry v in settings.Vendors)
            {
                if (v != null && string.Equals(v.Id, RymiqEndpoints.VendorId, StringComparison.OrdinalIgnoreCase) && RymiqModels.IsTier(v.SelectedModel))
                    return v.SelectedModel;
            }
            return null;
        }

        /// <summary>Tier used for Rymiq AI: the active model when it is a tier, else the persisted one, else Balanced.</summary>
        public static string CurrentTier(IdePersistentSettings settings, string activeModel)
        {
            if (RymiqModels.IsTier(activeModel)) return activeModel;
            string saved = SavedTier(settings);
            return saved ?? RymiqModels.Balanced;
        }

        /// <summary>Text for a skipped explicit trigger (Alt+\): "No inline suggestion: signed out of Rymiq AI".</summary>
        public static string SkipReasonStatus(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return "";
            return "No inline suggestion: " + reason;
        }
    }

    /// <summary>Lets an action through at most once per interval (e.g. inline-suggestion failures: once a minute). Thread-safe.</summary>
    public sealed class RateGate
    {
        private readonly TimeSpan interval;
        private long lastTicks = long.MinValue;

        public RateGate(TimeSpan interval)
        {
            this.interval = interval;
        }

        /// <summary>True (and the gate closes for the interval) when the previous pass was at least one interval ago.</summary>
        public bool TryPass(DateTime utcNow)
        {
            long now = utcNow.Ticks;
            while (true)
            {
                long last = Interlocked.Read(ref lastTicks);
                if (last != long.MinValue && now - last < interval.Ticks) return false;
                if (Interlocked.CompareExchange(ref lastTicks, now, last) == last) return true;
            }
        }

        public void Reset()
        {
            Interlocked.Exchange(ref lastTicks, long.MinValue);
        }
    }

    /// <summary>
    /// Inline suggestion display state shared by both editors: where the visible ghost is anchored, so caret movement
    /// that is not caused by an edit (click, arrows) hides it like VS Code. Strict C# 5.
    /// </summary>
    public static class InlineSuggestionRules
    {
        /// <summary>True when the caret moved away from the ghost's anchor (the suggestion must be hidden).</summary>
        public static bool CaretLeftAnchor(EditorTabBuffer buf)
        {
            if (buf == null || string.IsNullOrEmpty(buf.GhostText)) return false;
            if (buf.HasSelection() || buf.HasMultiCursors) return true;
            return buf.CursorLine != buf.GhostLine || buf.CursorCol != buf.GhostCol;
        }

        /// <summary>Shows <paramref name="r"/> on its buffer when it is still valid (UI thread). Returns true when shown.</summary>
        public static bool TryApply(InlineCompletionResult r, EditorTabBuffer current, InlineCompletionService service)
        {
            if (r == null || string.IsNullOrEmpty(r.Text) || !r.IsStillValidFor(current, service)) return false;
            current.GhostText = r.Text;
            current.GhostLine = r.Line;
            current.GhostCol = r.Col;
            return true;
        }

        /// <summary>Hides the ghost of <paramref name="buf"/> (true when one was visible).</summary>
        public static bool Clear(EditorTabBuffer buf)
        {
            if (buf == null || buf.GhostText == null) return false;
            buf.GhostText = null;
            buf.GhostLine = -1;
            buf.GhostCol = -1;
            return true;
        }
    }
}
