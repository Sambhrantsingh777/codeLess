using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace codeLess.Studio
{
    /// <summary>What the model sees for one inline completion (snapshot taken on the UI thread).</summary>
    public sealed class InlineCompletionContext
    {
        // BuildContext runs on the UI thread on every keystroke, and most of those requests are cancelled by the next key.
        // It therefore only snapshots line references (strings are immutable, so the snapshot is safe to read later from
        // any thread); the 16 KB prefix/suffix strings are joined on first use, after the debounce, off the UI thread.
        private string prefix, suffix;
        internal string[] PrefixLines;   // whole lines above the caret, top-down (each followed by '\n')
        internal string PrefixHead = ""; // current line up to the caret (tail-trimmed)
        internal int PrefixLength;
        internal string SuffixTail = ""; // current line after the caret (head-trimmed)
        internal string[] SuffixLines;   // whole lines below the caret (each preceded by '\n')

        /// <summary>Text before the caret (window cut on a line boundary).</summary>
        public string Prefix
        {
            get
            {
                string v = prefix;
                if (v != null) return v;
                if (PrefixLines == null) return PrefixHead ?? "";
                StringBuilder sb = new StringBuilder(PrefixLength + 1);
                foreach (string l in PrefixLines) sb.Append(l).Append('\n');
                sb.Append(PrefixHead);
                v = sb.ToString();
                prefix = v;
                return v;
            }
            set { prefix = value ?? ""; PrefixLines = null; PrefixHead = prefix; PrefixLength = prefix.Length; }
        }

        /// <summary>Text after the caret (window cut on a line boundary).</summary>
        public string Suffix
        {
            get
            {
                string v = suffix;
                if (v != null) return v;
                if (SuffixLines == null) return SuffixTail ?? "";
                int n = SuffixTail.Length;
                foreach (string l in SuffixLines) n += l.Length + 1;
                StringBuilder sb = new StringBuilder(n);
                sb.Append(SuffixTail);
                foreach (string l in SuffixLines) sb.Append('\n').Append(l);
                v = sb.ToString();
                suffix = v;
                return v;
            }
            set { suffix = value ?? ""; SuffixLines = null; SuffixTail = suffix; }
        }

        /// <summary>The last <paramref name="n"/> chars of <see cref="Prefix"/> without joining the whole window.</summary>
        internal string PrefixTailChars(int n)
        {
            if (prefix != null || PrefixLines == null) { string p = Prefix; return p.Length > n ? p.Substring(p.Length - n) : p; }
            if (PrefixHead.Length >= n) return PrefixHead.Substring(PrefixHead.Length - n);
            StringBuilder sb = new StringBuilder(n + 1);
            sb.Append(PrefixHead);
            for (int i = PrefixLines.Length - 1; i >= 0 && sb.Length < n; i--) sb.Insert(0, '\n').Insert(0, PrefixLines[i]);
            return sb.Length > n ? sb.ToString(sb.Length - n, n) : sb.ToString();
        }

        /// <summary>The first <paramref name="n"/> chars of <see cref="Suffix"/> without joining the whole window.</summary>
        internal string SuffixHeadChars(int n)
        {
            if (suffix != null || SuffixLines == null) { string s = Suffix; return s.Length > n ? s.Substring(0, n) : s; }
            if (SuffixTail.Length >= n) return SuffixTail.Substring(0, n);
            StringBuilder sb = new StringBuilder(n + 1);
            sb.Append(SuffixTail);
            for (int i = 0; i < SuffixLines.Length && sb.Length < n; i++) sb.Append('\n').Append(SuffixLines[i]);
            return sb.Length > n ? sb.ToString(0, n) : sb.ToString();
        }
        public string Language = "";
        /// <summary>Workspace-relative path with '/' separators.</summary>
        public string RelativePath = "";
        public string FilePath = "";
        public int Line;
        public int Col;
        /// <summary>Current line before / after the caret.</summary>
        public string LinePrefix = "";
        public string LineSuffix = "";
        /// <summary>"typing" (as-you-type) or "invoked" (the user asked: Alt+\\ / ⌥\\). Sent to Rymiq AI as <c>intent</c>.</summary>
        public string Intent = "typing";
    }

    /// <summary>A suggestion to show as ghost text at (<see cref="Line"/>, <see cref="Col"/>) of <see cref="Buffer"/>.</summary>
    public sealed class InlineCompletionResult
    {
        public EditorTabBuffer Buffer;
        public string Text = "";
        public int Line;
        public int Col;
        /// <summary>Request generation: show only while it equals <see cref="InlineCompletionService.Generation"/>.</summary>
        public int Generation;
        /// <summary>"cache", "type-through", "rymiq", "rymiq-partial" (first line, the rest follows), "byok" or "test".</summary>
        public string Source = "";

        /// <summary>True when the caret is still where the suggestion was computed (check on the UI thread before showing).</summary>
        public bool IsStillValidFor(EditorTabBuffer buf, InlineCompletionService service)
        {
            return buf != null && ReferenceEquals(buf, Buffer) && buf.CursorLine == Line && buf.CursorCol == Col &&
                   (service == null || service.Generation == Generation) && !buf.HasSelection();
        }
    }

    /// <summary>
    /// Inline (ghost text) completions shared by both UIs. Call <see cref="RequestCompletion"/> on the UI thread after every
    /// edit / caret move: it snapshots the context, cancels the previous request, and either returns an instant result
    /// (cache hit, or the user "typed through" the shown suggestion) or schedules a debounced provider request whose result
    /// is delivered to the callback ON A WORKER THREAD (marshal it; then check <see cref="InlineCompletionResult.IsStillValidFor"/>).
    /// Providers: Rymiq AI (signed in) via the realtime WebSocket with HTTPS fallback; any other configured provider via a
    /// fill-in-the-middle chat prompt (model <see cref="IdePersistentSettings.AutocompleteModel"/>); Ollama works offline.
    /// Strict C# 5.
    /// </summary>
    public sealed class InlineCompletionService : IDisposable
    {
        public const int MaxPrefixChars = 12000;
        public const int MaxSuffixChars = 4000;
        public const int ByokPrefixChars = 6000;
        public const int ByokSuffixChars = 2000;
        public const int DefaultRymiqDebounceMs = 75;
        /// <summary>Adaptive debounce bounds (Rymiq AI, automatic setting): wait a little longer than the user's typing rhythm.</summary>
        public const int MinAdaptiveDebounceMs = 50, MaxAdaptiveDebounceMs = 150;
        public const int DefaultByokDebounceMs = 260;
        public const int MaxLines = 12;

        private readonly LlmHarnessAndAgentEngine engine;
        private readonly IdePersistentSettings settings;
        private readonly object gate = new object();
        private readonly CompletionCache cache = new CompletionCache(64);
        private CancellationTokenSource current;
        private int generation;
        private ShownSuggestion lastShown;
        private DateTime cooldownUntilUtc = DateTime.MinValue;
        private string cooldownReason = PausedReason;
        public const string PausedReason = "paused after a provider error";
        private string lastSkipReason = "";
        private bool disposed;
        // Per-keystroke caches (UI thread): document length per edit version, exclusion verdict per path + setting.
        private WeakReference lengthBuf;
        private int lengthVersion = -1;
        private int lengthLineCount = -1;
        private long lengthValue;
        private string exclusionPath;
        private string exclusionPatterns;
        private string exclusionReason;

        /// <summary>The provider selected in the UI (chat model picker). Required; null result = nothing configured.</summary>
        public Func<ByokVendor> ActiveVendorProvider;
        /// <summary>Workspace root used to compute the relative path sent with the request (optional).</summary>
        public Func<string> WorkspaceRootProvider;
        /// <summary>Test seam replacing the network provider: (context, vendor, token) -> raw completion.</summary>
        public Func<InlineCompletionContext, ByokVendor, CancellationToken, Task<string>> ProviderOverride;
        /// <summary>&gt;= 0 overrides the debounce (tests); otherwise the setting / automatic value.</summary>
        public int DebounceMsOverride = -1;
        public Func<int, CancellationToken, Task> DelayAsync = delegate(int ms, CancellationToken ct) { return Task.Delay(ms, ct); };
        /// <summary>Test seam with streaming: (context, vendor, onPartial, token) -> raw completion. Wins over <see cref="ProviderOverride"/>.</summary>
        public Func<InlineCompletionContext, ByokVendor, Action<string>, CancellationToken, Task<string>> StreamingProviderOverride;
        /// <summary>Set by the UI around an explicit request (Alt+\\): sent as intent "invoked" (longer answer allowed).</summary>
        public bool ExplicitInvoke;
        /// <summary>Called when a request will go to Rymiq AI soon (opens the realtime socket during the debounce). Optional.</summary>
        public Action PrewarmProvider;

        // Typing rhythm (UI thread): exponential average of the gap between edits, for the adaptive debounce.
        private int lastRequestTick;
        private double typingGapEmaMs = -1;
        private bool justCompletedShown;

        /// <summary>A provider request failed (worker thread). Quota / plan errors also pause requests for a while.</summary>
        public event Action<Exception> RequestFailed;

        public InlineCompletionService(LlmHarnessAndAgentEngine engine, IdePersistentSettings settings)
        {
            this.engine = engine;
            this.settings = settings;
        }

        /// <summary>Current request generation (incremented by every request / cancel).</summary>
        public int Generation { get { return Thread.VolatileRead(ref generation); } }
        /// <summary>Why the last request was skipped ("" when it was not).</summary>
        public string LastSkipReason { get { lock (gate) return lastSkipReason; } }
        /// <summary>Provider requests actually started (diagnostics / tests).</summary>
        public int ProviderRequestCount { get { return Thread.VolatileRead(ref providerRequests); } }
        private int providerRequests;

        /// <summary>Cancels the pending request (Escape, focus loss, buffer switch) and forgets the shown suggestion.</summary>
        public void Cancel()
        {
            CancellationTokenSource old;
            lock (gate)
            {
                Interlocked.Increment(ref generation);
                old = current;
                current = null;
                lastShown = null;
            }
            if (old != null) { try { old.Cancel(); } catch { } }
        }

        public void ClearCache()
        {
            cache.Clear();
        }

        public void Dispose()
        {
            disposed = true;
            Cancel();
        }

        /// <summary>
        /// The provider autocomplete actually uses. Like Copilot in VS Code it does not follow the chat's provider picker:
        /// signed in to Rymiq AI, suggestions come from Rymiq AI, unless a BYOK autocomplete model is set
        /// (<see cref="IdePersistentSettings.AutocompleteModel"/>) and the active provider can serve it. Otherwise the active
        /// provider. Before this, a chat provider without a key (e.g. Anthropic with no key) silently blocked every suggestion
        /// even while signed in.
        /// </summary>
        public ByokVendor ResolveVendor(ByokVendor active)
        {
            if (VendorReadiness.IsRymiq(active)) return active;
            bool byokChosen = settings != null && !string.IsNullOrWhiteSpace(settings.AutocompleteModel);
            if (byokChosen && IsByokReady(active)) return active;
            RymiqAccountService a = Account;
            if (a == null || !a.IsSignedIn || engine == null || engine.Vendors == null) return active;
            foreach (ByokVendor v in engine.Vendors)
                if (VendorReadiness.IsRymiq(v)) return v;
            return active;
        }

        private bool IsByokReady(ByokVendor v)
        {
            if (v == null) return false;
            if (v.Id == "ollama") return (engine != null && engine.LocalOllamaDetected) || !string.IsNullOrWhiteSpace(v.ApiKey);
            return VendorReadiness.HasUsableApiKey(v);
        }

        /// <summary>Debounce for <paramref name="vendor"/>: override, then the setting, then 120 ms (Rymiq AI) / 260 ms (BYOK).</summary>
        public int GetDebounceMs(ByokVendor vendor)
        {
            if (DebounceMsOverride >= 0) return DebounceMsOverride;
            if (settings != null && settings.InlineCompletionDebounceMs > 0) return settings.InlineCompletionDebounceMs;
            return VendorReadiness.IsRymiq(vendor) ? DefaultRymiqDebounceMs : DefaultByokDebounceMs;
        }

        /// <summary>
        /// The debounce actually used for this request. A fixed value (test override or the user's setting) wins; BYOK keeps
        /// its default. Rymiq AI (automatic): 0 ms at natural pauses (new line, right after a suggestion was accepted, after a
        /// block opener / assignment), otherwise a little longer than the user's typing rhythm (50-150 ms), so suggestions
        /// come as soon as the user pauses without a request per keystroke while they type fast.
        /// </summary>
        public int GetAdaptiveDebounceMs(ByokVendor vendor, InlineCompletionContext ctx)
        {
            int fixedMs = GetDebounceMs(vendor);
            if (DebounceMsOverride >= 0 || (settings != null && settings.InlineCompletionDebounceMs > 0)) return fixedMs;
            if (!VendorReadiness.IsRymiq(vendor)) return fixedMs;
            if (ExplicitInvoke) return 0;
            bool accepted;
            lock (gate) { accepted = justCompletedShown; justCompletedShown = false; }
            if (accepted || IsNaturalPause(ctx)) return 0;
            double ema;
            lock (gate) ema = typingGapEmaMs;
            if (ema <= 0) return fixedMs;
            return (int)Math.Max(MinAdaptiveDebounceMs, Math.Min(MaxAdaptiveDebounceMs, ema * 1.1));
        }

        /// <summary>Caret right after a new line / indentation, a block opener or an assignment: the user is about to wait.</summary>
        public static bool IsNaturalPause(InlineCompletionContext ctx)
        {
            if (ctx == null) return false;
            string lp = ctx.LinePrefix ?? "";
            string t = lp.TrimEnd(' ', '\t');
            if (t.Length == 0) return lp.Length > 0 || (ctx.Line > 0 && (ctx.LineSuffix ?? "").Trim().Length == 0);
            char last = t[t.Length - 1];
            if (last == '{' || last == '(' || last == '[' || last == ':') return true;
            if (lp.Length > t.Length && (last == '=' || t.EndsWith("=>", StringComparison.Ordinal) || t.EndsWith("->", StringComparison.Ordinal) || last == ',')) return true;
            return false;
        }

        /// <summary>Opens the Rymiq AI realtime socket while the debounce runs (no-op with a test provider or when connected).</summary>
        private void Prewarm()
        {
            try
            {
                Action warm = PrewarmProvider;
                if (warm != null) { warm(); return; }
                if (ProviderOverride != null || StreamingProviderOverride != null || engine == null) return;
                RymiqAccountService a = engine.RymiqAccount;
                if (a != null && a.IsSignedIn && a.Realtime != null) a.Realtime.Prewarm();
            }
            catch { }
        }

        private void NoteTypingRhythm()
        {
            int now = Environment.TickCount;
            lock (gate)
            {
                int gap = unchecked(now - lastRequestTick);
                lastRequestTick = now;
                if (gap <= 0 || gap > 1500) return; // a pause, not rhythm
                typingGapEmaMs = typingGapEmaMs <= 0 ? gap : typingGapEmaMs * 0.7 + gap * 0.3;
            }
        }

        private RymiqAccountService Account
        {
            get { return engine != null ? engine.RymiqAccount : RymiqAccountService.Shared; }
        }

        /// <summary>
        /// UI thread. Returns an instant result to show now, or null (a request was scheduled — result via
        /// <paramref name="onResult"/> on a worker thread — or it was skipped: see <see cref="LastSkipReason"/>).
        /// </summary>
        public InlineCompletionResult RequestCompletion(EditorTabBuffer buf, Action<InlineCompletionResult> onResult)
        {
            CancellationTokenSource cts = new CancellationTokenSource();
            CancellationTokenSource old;
            int gen;
            lock (gate)
            {
                gen = Interlocked.Increment(ref generation);
                old = current;
                current = cts;
            }
            // The previous request is cancelled below on every path except type-through: a streaming request whose first
            // line is being typed must live on, its final answer extends what type-through continues from.

            NoteTypingRhythm();
            bool invoked = ExplicitInvoke;
            ByokVendor vendor = null;
            try { Func<ByokVendor> f = ActiveVendorProvider; if (f != null) vendor = f(); } catch { }
            vendor = ResolveVendor(vendor);
            string reason = disposed ? "disposed" : GetSkipReason(buf, vendor);
            bool paused = false;
            if (reason == null && DateTime.UtcNow < CooldownUntilUtc) { lock (gate) reason = cooldownReason; paused = true; }
            if (reason != null)
            {
                CancelQuietly(old);
                lock (gate) { lastSkipReason = reason; if (!paused) lastShown = null; }
                return null;
            }

            bool rymiq = VendorReadiness.IsRymiq(vendor);
            InlineCompletionContext ctx = BuildContext(buf, buf.CursorLine, buf.CursorCol, RelativePathFor(buf),
                rymiq ? MaxPrefixChars : ByokPrefixChars, rymiq ? MaxSuffixChars : ByokSuffixChars);
            ctx.Intent = invoked ? "invoked" : "typing";
            if (rymiq) Prewarm();

            string remainder = TryContinueShown(ctx);
            if (remainder != null)
            {
                lock (gate) { lastSkipReason = ""; if (ReferenceEquals(current, cts)) current = old; } // keep a streaming request alive
                InlineCompletionResult instant = MakeResult(buf, ctx, remainder, gen, "type-through");
                RememberShown(ctx, remainder);
                return instant;
            }

            CancelQuietly(old);
            string key = CacheKey(ctx, vendor);
            string cached;
            if (cache.TryGet(key, out cached))
            {
                lock (gate) lastSkipReason = string.IsNullOrEmpty(cached) ? "cached: no suggestion" : "";
                if (string.IsNullOrEmpty(cached)) { lock (gate) lastShown = null; return null; }
                RememberShown(ctx, cached);
                return MakeResult(buf, ctx, cached, gen, "cache");
            }

            lock (gate) { lastSkipReason = ""; lastShown = null; }
            int debounce = GetAdaptiveDebounceMs(vendor, ctx);
            LastDebounceMs = debounce;
            CancellationToken token = cts.Token;
            Task.Run(async delegate
            {
                try
                {
                    if (debounce > 0) await DelayAsync(debounce, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || gen != Generation) return;
                    Interlocked.Increment(ref providerRequests);
                    string partialShown = null;
                    // Rymiq AI may send the first line of a multi-line suggestion early: show it now, the rest replaces it.
                    Action<string> onPartial = delegate(string rawPartial)
                    {
                        if (token.IsCancellationRequested || gen != Generation) return;
                        string p = PostProcess(rawPartial, ctx);
                        if (string.IsNullOrEmpty(p)) return;
                        partialShown = p;
                        RememberShown(ctx, p);
                        if (onResult != null) onResult(MakeResult(buf, ctx, p, gen, "rymiq-partial"));
                    };
                    string raw = await CallProviderAsync(ctx, vendor, onPartial, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested && partialShown == null) return;
                    string text = PostProcess(raw, ctx);
                    cache.Put(key, text ?? "");
                    if (string.IsNullOrEmpty(text)) return;
                    if (gen != Generation)
                    {
                        // The user kept typing through the early first line: upgrade what type-through continues from.
                        if (partialShown != null && text.StartsWith(partialShown, StringComparison.Ordinal)) UpgradeShown(ctx, partialShown, text);
                        return;
                    }
                    RememberShown(ctx, text);
                    if (onResult != null)
                        onResult(MakeResult(buf, ctx, text, gen, ProviderOverride != null || StreamingProviderOverride != null ? "test" : (rymiq ? "rymiq" : "byok")));
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    NoteFailure(ex);
                }
            });
            return null;
        }

        private static void CancelQuietly(CancellationTokenSource c)
        {
            if (c == null) return;
            try { c.Cancel(); } catch { }
        }

        private DateTime CooldownUntilUtc
        {
            get { lock (gate) return cooldownUntilUtc; }
            set { lock (gate) cooldownUntilUtc = value; }
        }

        private void NoteFailure(Exception ex)
        {
            RymiqApiException rex = ex as RymiqApiException;
            if (rex != null)
            {
                lock (gate) cooldownReason = PausedReason;
                if (rex.Status == 402 || rex.Status == 403 || rex.Code == "not_signed_in" || rex.IsSessionEnded)
                    CooldownUntilUtc = DateTime.UtcNow.AddMinutes(5);
                else if (rex.IsFairUseLimit)
                {
                    // Daily cap: pause until it resets (resets_at, else Retry-After, else 15 min) - one status message, no retries.
                    DateTime until = rex.ResetsAtUtc.HasValue ? rex.ResetsAtUtc.Value
                        : DateTime.UtcNow.AddMilliseconds(rex.RetryAfterMs > 0 ? rex.RetryAfterMs : 15 * 60 * 1000);
                    if (until > DateTime.UtcNow.AddHours(25)) until = DateTime.UtcNow.AddHours(25);
                    lock (gate) cooldownReason = "paused until " + RymiqApiException.FormatLocalTime(until) + " (today's fair-use limit reached)";
                    CooldownUntilUtc = until;
                }
                else if (rex.Status == 429)
                    CooldownUntilUtc = DateTime.UtcNow.AddMilliseconds(rex.RetryAfterMs > 0 ? rex.RetryAfterMs : 10000);
                else if (rex.Status == 503)
                    CooldownUntilUtc = DateTime.UtcNow.AddMinutes(1);
            }
            Action<Exception> h = RequestFailed;
            if (h != null) { try { h(ex); } catch { } }
        }

        /// <summary>Clears a provider-error pause (e.g. after signing in again).</summary>
        public void ResetCooldown()
        {
            CooldownUntilUtc = DateTime.MinValue;
            lock (gate) cooldownReason = PausedReason;
        }

        /// <summary>Debounce chosen for the last scheduled provider request (diagnostics / tests).</summary>
        public int LastDebounceMs { get; private set; }

        private Task<string> CallProviderAsync(InlineCompletionContext ctx, ByokVendor vendor, Action<string> onPartial, CancellationToken ct)
        {
            Func<InlineCompletionContext, ByokVendor, Action<string>, CancellationToken, Task<string>> so = StreamingProviderOverride;
            if (so != null) return so(ctx, vendor, onPartial, ct);
            Func<InlineCompletionContext, ByokVendor, CancellationToken, Task<string>> o = ProviderOverride;
            if (o != null) return o(ctx, vendor, ct);
            if (engine == null) return Task.FromResult("");
            string model = settings != null ? settings.AutocompleteModel : "";
            return engine.RequestInlineCompletionRawAsync(vendor, ctx, VendorReadiness.IsRymiq(vendor) ? null : model, onPartial, ct);
        }

        private static InlineCompletionResult MakeResult(EditorTabBuffer buf, InlineCompletionContext ctx, string text, int gen, string source)
        {
            InlineCompletionResult r = new InlineCompletionResult();
            r.Buffer = buf;
            r.Text = text;
            r.Line = ctx.Line;
            r.Col = ctx.Col;
            r.Generation = gen;
            r.Source = source;
            return r;
        }

        private string RelativePathFor(EditorTabBuffer buf)
        {
            string root = null;
            try { Func<string> f = WorkspaceRootProvider; if (f != null) root = f(); } catch { }
            string full = buf.FilePath ?? "";
            if (!string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(full))
            {
                try
                {
                    string r = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                    string f2 = Path.GetFullPath(full);
                    if (f2.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return f2.Substring(r.Length).Replace('\\', '/');
                }
                catch { }
            }
            return null;
        }

        // ------------------------------------------------------------------ Skip rules

        /// <summary>Why no completion should be requested for <paramref name="buf"/> (null = go ahead).</summary>
        public string GetSkipReason(EditorTabBuffer buf, ByokVendor vendor)
        {
            if (settings != null && !settings.EnableInlineGhostText) return "inline suggestions are disabled";
            if (buf == null || buf.Lines == null || buf.Lines.Count == 0) return "no editor";
            string excluded = ExclusionReason(buf);
            if (excluded != null) return excluded;
            if (buf.IsReadOnly || buf.IsReadOnlyDiffPreview) return "read-only editor";
            if (buf.IsLargeFileViewer || buf.IsLargeFile) return "large file";
            if (settings != null && CachedTextLength(buf) > LargeFilePolicy.ThresholdBytes(settings)) return "large file";
            if (buf.HasSelection()) return "selection active";
            if (buf.HasMultiCursors) return "multiple cursors";
            int line = buf.CursorLine, col = buf.CursorCol;
            if (line < 0 || line >= buf.Lines.Count) return "caret out of range";
            string text = buf.Lines[line] ?? "";
            if (col < 0 || col > text.Length) return "caret out of range";
            if (col < text.Length && IsIdentifierChar(text[col])) return "caret inside a word";
            if (IsWhitespaceOnlyBefore(buf, line, col)) return "nothing typed yet";
            if (vendor == null) return "no AI provider selected";
            if (VendorReadiness.IsRymiq(vendor))
            {
                RymiqAccountService a = Account;
                if (a == null || !a.IsSignedIn) return "signed out of Rymiq AI";
                RymiqAccountSnapshot snap = a.GetSnapshot();
                if (snap.MeFetchedUtc != DateTime.MinValue && !snap.AutocompleteEnabled) return "autocomplete is not included in the Rymiq AI plan";
            }
            else if (vendor.Id == "ollama")
            {
                if ((engine == null || !engine.LocalOllamaDetected) && string.IsNullOrWhiteSpace(vendor.ApiKey) && ProviderOverride == null)
                    return "local Ollama not detected";
            }
            else if (!VendorReadiness.HasUsableApiKey(vendor))
            {
                return "AI provider not configured";
            }
            if (NetworkLedger.OfflineMode && !NetworkLedger.IsLoopback(LlmHarnessAndAgentEngine.GetVendorEndpoint(vendor)))
                return "Offline Mode (cloud provider)";
            return null;
        }

        /// <summary>Secret-file / user exclusion for the buffer's file (cached per path and setting value).</summary>
        private string ExclusionReason(EditorTabBuffer buf)
        {
            string path = !string.IsNullOrEmpty(buf.FilePath) ? buf.FilePath : (buf.FileName ?? "");
            string patterns = settings != null ? (settings.InlineCompletionExcludePatterns ?? "") : "";
            lock (gate)
            {
                if (exclusionPath != null && string.Equals(exclusionPath, path, StringComparison.Ordinal) &&
                    string.Equals(exclusionPatterns, patterns, StringComparison.Ordinal))
                    return exclusionReason;
            }
            string reason = InlineCompletionExclusions.GetReason(path, patterns);
            if (reason != null) reason = "excluded file: " + reason;
            lock (gate)
            {
                exclusionPath = path;
                exclusionPatterns = patterns;
                exclusionReason = reason;
            }
            return reason;
        }

        /// <summary>Document length, recomputed only when the buffer's edit version / line count changed (not per keystroke).</summary>
        private long CachedTextLength(EditorTabBuffer buf)
        {
            int version = buf.EditVersion;
            int count = buf.Lines.Count;
            lock (gate)
            {
                if (lengthBuf != null && ReferenceEquals(lengthBuf.Target, buf) && lengthVersion == version && lengthLineCount == count)
                    return lengthValue;
            }
            long len = buf.TextLength;
            lock (gate)
            {
                lengthBuf = new WeakReference(buf);
                lengthVersion = version;
                lengthLineCount = count;
                lengthValue = len;
            }
            return len;
        }

        public static bool IsIdentifierChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_' || c == '$';
        }

        private static bool IsWhitespaceOnlyBefore(EditorTabBuffer buf, int line, int col)
        {
            string cur = buf.Lines[line] ?? "";
            for (int i = Math.Min(col, cur.Length) - 1; i >= 0; i--)
                if (!char.IsWhiteSpace(cur[i])) return false;
            for (int l = line - 1; l >= 0; l--)
            {
                string t = buf.Lines[l] ?? "";
                for (int i = 0; i < t.Length; i++)
                    if (!char.IsWhiteSpace(t[i])) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ Context

        public static InlineCompletionContext BuildContext(EditorTabBuffer buf, int line, int col, string relativePath)
        {
            return BuildContext(buf, line, col, relativePath, MaxPrefixChars, MaxSuffixChars);
        }

        /// <summary>Prefix (≤ <paramref name="maxPrefix"/>) / suffix (≤ <paramref name="maxSuffix"/>) windows cut on line boundaries.</summary>
        public static InlineCompletionContext BuildContext(EditorTabBuffer buf, int line, int col, string relativePath, int maxPrefix, int maxSuffix)
        {
            InlineCompletionContext ctx = new InlineCompletionContext();
            if (buf == null || buf.Lines == null || buf.Lines.Count == 0) return ctx;
            line = Math.Max(0, Math.Min(line, buf.Lines.Count - 1));
            string cur = buf.Lines[line] ?? "";
            col = Math.Max(0, Math.Min(col, cur.Length));
            ctx.Line = line;
            ctx.Col = col;
            ctx.LinePrefix = cur.Substring(0, col);
            ctx.LineSuffix = cur.Substring(col);

            // Prefix: whole lines going up while they fit (references only; joined lazily, see InlineCompletionContext).
            string head = RymiqText.SafeTail(ctx.LinePrefix, maxPrefix); // never split a surrogate pair
            int used = head.Length;
            int top = line;
            for (int l = line - 1; l >= 0; l--)
            {
                int len = (buf.Lines[l] ?? "").Length;
                if (used + len + 1 > maxPrefix) break;
                used += len + 1;
                top = l;
            }
            string[] above = new string[line - top];
            for (int l = top; l < line; l++) above[l - top] = buf.Lines[l] ?? "";
            ctx.PrefixLines = above;
            ctx.PrefixHead = head;
            ctx.PrefixLength = used;

            // Suffix: rest of the line, then whole lines going down while they fit.
            string tail = RymiqText.SafeHead(ctx.LineSuffix, maxSuffix);
            int usedS = tail.Length;
            int bottom = line;
            for (int l = line + 1; l < buf.Lines.Count; l++)
            {
                int len = (buf.Lines[l] ?? "").Length;
                if (usedS + len + 1 > maxSuffix) break;
                usedS += len + 1;
                bottom = l;
            }
            string[] below = new string[bottom - line];
            for (int l = line + 1; l <= bottom; l++) below[l - line - 1] = buf.Lines[l] ?? "";
            ctx.SuffixLines = below;
            ctx.SuffixTail = tail;

            string lang = buf.Language;
            if (string.IsNullOrEmpty(lang))
            {
                try { lang = Path.GetExtension(buf.FileName ?? buf.FilePath ?? "").TrimStart('.').ToLowerInvariant(); } catch { lang = ""; }
            }
            ctx.Language = lang ?? "";
            ctx.FilePath = buf.FilePath ?? "";
            string rel = relativePath;
            if (string.IsNullOrEmpty(rel)) rel = !string.IsNullOrEmpty(buf.RelativePath) ? buf.RelativePath : (buf.FileName ?? "");
            ctx.RelativePath = (rel ?? "").Replace('\\', '/');
            return ctx;
        }

        // ------------------------------------------------------------------ Type-through + cache

        private sealed class ShownSuggestion
        {
            public string Path;
            public int Line;
            public string LinePrefix;
            public string Text;
        }

        private void RememberShown(InlineCompletionContext ctx, string text)
        {
            ShownSuggestion s = new ShownSuggestion();
            s.Path = ctx.FilePath + "|" + ctx.RelativePath;
            s.Line = ctx.Line;
            s.LinePrefix = ctx.LinePrefix;
            s.Text = text;
            lock (gate) lastShown = s;
        }

        private static int CountNewlines(string t)
        {
            int n = 0;
            for (int i = 0; i < t.Length; i++) if (t[i] == '\n') n++;
            return n;
        }

        /// <summary>
        /// The full suggestion arrived after its early first line was shown: if type-through still follows that first line
        /// (possibly re-anchored after the user typed part of it), continue from the full suggestion instead.
        /// </summary>
        private void UpgradeShown(InlineCompletionContext ctx, string partial, string full)
        {
            string path = ctx.FilePath + "|" + ctx.RelativePath;
            lock (gate)
            {
                ShownSuggestion s = lastShown;
                if (s == null || s.Line != ctx.Line || s.Path != path) return;
                string anchor = ctx.LinePrefix ?? "";
                if (s.LinePrefix == null || !s.LinePrefix.StartsWith(anchor, StringComparison.Ordinal)) return;
                string typed = s.LinePrefix.Substring(anchor.Length);
                if (typed + s.Text != partial || !full.StartsWith(typed, StringComparison.Ordinal)) return;
                ShownSuggestion u = new ShownSuggestion();
                u.Path = s.Path; u.Line = s.Line; u.LinePrefix = s.LinePrefix; u.Text = full.Substring(typed.Length);
                lastShown = u;
            }
        }

        private string TryContinueShown(InlineCompletionContext ctx)
        {
            ShownSuggestion s;
            lock (gate) s = lastShown;
            if (s == null || s.Path != ctx.FilePath + "|" + ctx.RelativePath) return null;
            if (s.Line != ctx.Line)
            {
                // A multi-line suggestion was accepted whole (the caret is now at its end): ask for the next one at once.
                if (s.Text.IndexOf('\n') >= 0 && ctx.Line == s.Line + CountNewlines(s.Text))
                {
                    string want = s.LinePrefix + s.Text;
                    if (ctx.PrefixTailChars(want.Length) == want) { lock (gate) justCompletedShown = true; }
                }
                return null;
            }
            if (ctx.LinePrefix.Length <= s.LinePrefix.Length || !ctx.LinePrefix.StartsWith(s.LinePrefix, StringComparison.Ordinal)) return null;
            string typed = ctx.LinePrefix.Substring(s.LinePrefix.Length);
            string rest = TypeThrough(s.Text, typed);
            if (rest != null && rest.Length == 0) { lock (gate) justCompletedShown = true; } // accepted / typed it all: ask again at once
            if (string.IsNullOrEmpty(rest)) return null;
            rest = TrimSuffixOverlap(rest, ctx);
            return string.IsNullOrEmpty(rest) || rest.Trim().Length == 0 ? null : rest;
        }

        /// <summary>
        /// "Typing through" a suggestion: the remainder of <paramref name="ghost"/> after the user typed
        /// <paramref name="typed"/>, "" when it was typed completely, or null when the typed text diverged.
        /// </summary>
        public static string TypeThrough(string ghost, string typed)
        {
            if (string.IsNullOrEmpty(ghost)) return null;
            if (string.IsNullOrEmpty(typed)) return ghost;
            if (!ghost.StartsWith(typed, StringComparison.Ordinal)) return null;
            return ghost.Substring(typed.Length);
        }

        private static string CacheKey(InlineCompletionContext ctx, ByokVendor vendor)
        {
            string prefixTail = ctx.PrefixTailChars(1500);
            string suffixHead = ctx.SuffixHeadChars(500);
            string v = vendor == null ? "" : (vendor.Id ?? "") + ":" + (vendor.SelectedModel ?? "");
            return v + "|" + ctx.FilePath + "|" + ctx.RelativePath + "|" + Fnv64(prefixTail).ToString("x16") + "|" + Fnv64(suffixHead).ToString("x16") + "|" + ctx.PrefixLength;
        }

        private static ulong Fnv64(string s)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 1099511628211UL;
            }
            return h;
        }

        private sealed class CompletionCache
        {
            private readonly int capacity;
            private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, string>>> map = new Dictionary<string, LinkedListNode<KeyValuePair<string, string>>>();
            private readonly LinkedList<KeyValuePair<string, string>> order = new LinkedList<KeyValuePair<string, string>>();
            private readonly object gate = new object();

            public CompletionCache(int capacity) { this.capacity = Math.Max(1, capacity); }

            public bool TryGet(string key, out string value)
            {
                lock (gate)
                {
                    LinkedListNode<KeyValuePair<string, string>> n;
                    if (map.TryGetValue(key, out n))
                    {
                        order.Remove(n);
                        order.AddFirst(n);
                        value = n.Value.Value;
                        return true;
                    }
                    value = null;
                    return false;
                }
            }

            public void Put(string key, string value)
            {
                lock (gate)
                {
                    LinkedListNode<KeyValuePair<string, string>> n;
                    if (map.TryGetValue(key, out n)) { order.Remove(n); map.Remove(key); }
                    n = order.AddFirst(new KeyValuePair<string, string>(key, value));
                    map[key] = n;
                    while (map.Count > capacity)
                    {
                        LinkedListNode<KeyValuePair<string, string>> last = order.Last;
                        order.RemoveLast();
                        map.Remove(last.Value.Key);
                    }
                }
            }

            public void Clear()
            {
                lock (gate) { map.Clear(); order.Clear(); }
            }
        }

        // ------------------------------------------------------------------ Post-processing

        /// <summary>
        /// Cleans a raw model completion: strips markdown fences and an echo of the current line, caps it at 12 lines,
        /// trims trailing whitespace, removes text that duplicates what already follows the caret (incl. auto-closed
        /// brackets), and returns "" when nothing new remains.
        /// </summary>
        public static string PostProcess(string raw, InlineCompletionContext ctx)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            if (ctx == null) ctx = new InlineCompletionContext();
            string t = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            t = StripFences(t);
            t = t.Replace("<CURSOR>", "");

            string lp = ctx.LinePrefix ?? "";
            string lpTrim = lp.TrimStart();
            if (lpTrim.Length >= 3)
            {
                if (t.StartsWith(lp, StringComparison.Ordinal)) t = t.Substring(lp.Length);
                else if (t.StartsWith(lpTrim, StringComparison.Ordinal)) t = t.Substring(lpTrim.Length);
            }

            string[] lines = t.Split('\n');
            int n = Math.Min(lines.Length, MaxLines);
            StringBuilder sb = new StringBuilder(t.Length);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(lines[i].TrimEnd(' ', '\t'));
            }
            t = sb.ToString().TrimEnd('\n', ' ', '\t');

            t = TrimSuffixOverlap(t, ctx);
            if (t.Trim().Length == 0) return "";
            string suffix = ctx.Suffix ?? "";
            if (suffix.StartsWith(t, StringComparison.Ordinal)) return "";
            return t;
        }

        private static string StripFences(string t)
        {
            string s = t.Trim('\n');
            if (!s.StartsWith("```", StringComparison.Ordinal))
            {
                // A fence after some prose: keep only the fenced code.
                int f = s.IndexOf("\n```", StringComparison.Ordinal);
                if (f < 0) return t;
                s = s.Substring(f + 1);
            }
            int nl = s.IndexOf('\n');
            if (nl < 0) return s.Trim('`');
            string body = s.Substring(nl + 1);
            int end = body.LastIndexOf("```", StringComparison.Ordinal);
            if (end >= 0) body = body.Substring(0, end);
            return body.TrimEnd('\n');
        }

        private const string Closers = ")]}>\"'`;,";

        /// <summary>Removes the end of <paramref name="t"/> that repeats what already follows the caret.</summary>
        public static string TrimSuffixOverlap(string t, InlineCompletionContext ctx)
        {
            if (string.IsNullOrEmpty(t) || ctx == null) return t ?? "";
            string suffix = ctx.Suffix ?? "";
            string rest = ctx.LineSuffix ?? "";
            int nl = suffix.IndexOf('\n');
            string afterLines = nl >= 0 ? suffix.Substring(nl + 1) : "";

            // 1) Trailing completion lines that equal the next lines of the file.
            if (t.IndexOf('\n') >= 0 && afterLines.Length > 0)
            {
                string[] comp = t.Split('\n');
                string[] suf = afterLines.Split('\n');
                int maxK = Math.Min(comp.Length - 1, Math.Min(suf.Length, MaxLines));
                for (int k = maxK; k >= 1; k--)
                {
                    bool match = true, anyText = false;
                    for (int i = 0; i < k; i++)
                    {
                        string a = comp[comp.Length - k + i].Trim();
                        string b = suf[i].Trim();
                        if (a != b) { match = false; break; }
                        if (a.Length > 0) anyText = true;
                    }
                    if (match && anyText)
                    {
                        t = string.Join("\n", comp, 0, comp.Length - k).TrimEnd(' ', '\t', '\n');
                        break;
                    }
                }
            }

            // 2) The rest of the current line (e.g. an auto-closed ")" or "\");").
            string restTrim = rest.TrimEnd();
            if (restTrim.Length > 0 && t.Length > 0)
            {
                if (IsAllClosers(restTrim))
                {
                    for (int k = Math.Min(t.Length, restTrim.Length); k >= 1; k--)
                    {
                        string piece = restTrim.Substring(0, k);
                        if (t.EndsWith(piece, StringComparison.Ordinal) && IsExcess(t, piece))
                        {
                            t = t.Substring(0, t.Length - k);
                            break;
                        }
                    }
                }
                else if (t.EndsWith(restTrim, StringComparison.Ordinal))
                {
                    t = t.Substring(0, t.Length - restTrim.Length);
                }
            }
            return t;
        }

        private static bool IsAllClosers(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (Closers.IndexOf(s[i]) < 0 && !char.IsWhiteSpace(s[i])) return false;
            return true;
        }

        /// <summary>True when every character of <paramref name="piece"/> is unmatched within <paramref name="t"/>.</summary>
        private static bool IsExcess(string t, string piece)
        {
            for (int i = 0; i < piece.Length; i++)
            {
                char c = piece[i];
                int need = 0;
                for (int j = 0; j < piece.Length; j++) if (piece[j] == c) need++;
                if (c == ';' || c == ',') continue; // separators are duplicates by definition
                if (c == '"' || c == '\'' || c == '`')
                {
                    int count = 0;
                    for (int j = 0; j < t.Length; j++) if (t[j] == c) count++;
                    if (count % 2 == 0) return false;
                    continue;
                }
                char open = c == ')' ? '(' : c == ']' ? '[' : c == '}' ? '{' : '<';
                int opens = 0, closes = 0;
                for (int j = 0; j < t.Length; j++)
                {
                    if (t[j] == open) opens++;
                    else if (t[j] == c) closes++;
                }
                if (closes - opens < need) return false;
            }
            return true;
        }
    }
}
