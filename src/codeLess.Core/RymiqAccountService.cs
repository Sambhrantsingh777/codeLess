using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace codeLess.Studio
{
    public enum RymiqAccountState
    {
        SignedOut,
        SigningIn,
        SignedIn,
        Error
    }

    /// <summary>A tier as described by the server's /me (labels and descriptions are server-provided).</summary>
    public sealed class RymiqModelInfo
    {
        public string Id = "";
        public string Label = "";
        public string Description = "";
        public bool Available = true;
    }

    /// <summary>One usage counter from /me ("autocomplete", "economy", ...). <see cref="Limit"/> null = unlimited.</summary>
    public sealed class RymiqUsageMeter
    {
        public string Key = "";
        public long Used;
        public long? Limit;
        /// <summary>"credits" when the counter has no request limit because it draws on the credit pool ("" otherwise).</summary>
        public string Billing = "";
        public bool IsUnlimited { get { return !Limit.HasValue && Billing != "credits"; } }
    }

    /// <summary>Immutable copy of the account state for the UI (safe to keep and read from any thread).</summary>
    public sealed class RymiqAccountSnapshot
    {
        public RymiqAccountState State = RymiqAccountState.SignedOut;
        /// <summary>Last error / status message (sign-in failure, "session expired", ...), empty when none.</summary>
        public string Message = "";
        public string UserId = "";
        public string Email = "";
        public string Name = "";
        public string PlanId = "";
        public string PlanLabel = "";
        /// <summary>The plan whose limits apply right now (e.g. differs from <see cref="PlanId"/> after a lapse); "" when not sent.</summary>
        public string PlanEffectiveId = "";
        /// <summary>/me "suspended": IDE access is suspended for the workspace.</summary>
        public bool Suspended;
        /// <summary>Today's fair-use spend on the unlimited tiers (micro-units) and its cap (0 = no daily cap / not sent).</summary>
        public long DailyFairUseUsedMicros;
        public long DailyFairUseLimitMicros;
        /// <summary>When today's fair-use window resets (ISO, as sent; "" when not sent).</summary>
        public string DailyFairUseResetsAt = "";
        /// <summary>"active" | "grace" | other server-defined values.</summary>
        public string PlanStatus = "";
        public string PeriodStart = "";
        public string PeriodEnd = "";
        public long CreditsUsedMicros;
        public long CreditsIncludedMicros;
        public List<RymiqUsageMeter> Usage = new List<RymiqUsageMeter>();
        /// <summary>Tiers from /me; the three tier ids with fallback labels when /me has not been fetched yet.</summary>
        public List<RymiqModelInfo> Models = new List<RymiqModelInfo>();
        public bool AutocompleteEnabled = true;
        public bool PremiumModels;
        public long MaxInputTokens;
        public long RequestsPerMinute;
        public long ConcurrentStreams;
        public string BillingUrl = "";
        public string DashboardUrl = "";
        /// <summary>Route label of the last AI response (e.g. shown as a tooltip), from the server.</summary>
        public string LastRouteLabel = "";
        /// <summary>Credits remaining after the last AI response (-1 = unknown).</summary>
        public long CreditsRemainingMicros = -1;
        /// <summary>When /me was last fetched (DateTime.MinValue = never).</summary>
        public DateTime MeFetchedUtc = DateTime.MinValue;
        /// <summary>Which secret store holds the session ("macOS Keychain (login keychain)", "File (owner-only)", ...).</summary>
        public string TokenStoreName = "";
        public bool TokenStoreIsHardwareBacked;

        public bool IsSignedIn { get { return State == RymiqAccountState.SignedIn; } }
    }

    /// <summary>Shown while the browser sign-in is pending: approve in the browser (code KQ7M-4HXT if it asks) + "Copy code" / "Copy link".</summary>
    public sealed class RymiqSignInPrompt
    {
        public string RequestId = "";
        public string UserCode = "";
        public string LoginUrl = "";
        public int ExpiresInSeconds;
        public bool BrowserOpened;
    }

    public sealed class RymiqStateChangedEventArgs : EventArgs
    {
        public RymiqAccountState PreviousState;
        public RymiqAccountState State;
        public string Message = "";
        public RymiqAccountSnapshot Snapshot;
    }

    public sealed class RymiqSignedOutEventArgs : EventArgs
    {
        /// <summary>"signed_out" (user action), "session_revoked", "session_expired", ...</summary>
        public string Reason = "";
        public string Message = "";
    }

    /// <summary>
    /// An access token together with the server it belongs to, captured in one snapshot. Requests are built from
    /// <see cref="BaseUrl"/> (never from the account's current base URL) and checked with
    /// <see cref="RymiqAccountService.EnsureGrantCurrent"/> right before sending, so a token is never sent elsewhere.
    /// </summary>
    public sealed class RymiqAccessGrant
    {
        public string Token = "";
        public string BaseUrl = "";
        public string ApiBaseUrl { get { return BaseUrl + "/api/ide"; } }
        public string VendorBaseUrl { get { return BaseUrl + "/api/ide/v1"; } }
    }

    /// <summary>
    /// Rymiq AI account (protocol §1–§2): browser sign-in with PKCE, token refresh with rotation, /me, sign-out.
    /// <para>Thread-safe; every method may be called from any thread and never blocks the caller on the network (all HTTP
    /// runs on worker threads via <see cref="LedgerHttp"/>, so it is listed in Network Activity and blocked by Offline Mode).
    /// Events are raised on worker threads: the UI must marshal (Avalonia: UiPost, WinForms: BeginInvoke).</para>
    /// <para>The session (refresh token, the current access token with its absolute expiry, and the e-mail for display)
    /// is kept in the <see cref="SecureTokenStore"/>, shared by every codeLess process of the user. Refresh tokens
    /// rotate on use and the server revokes a session when a rotated token is presented again, so "read store → decide →
    /// refresh → save" runs under a <see cref="CrossProcessLock"/>: a process adopts a still-valid access token or a
    /// newer refresh token written by another process instead of refreshing with a stale one. Client checks such as
    /// <see cref="IsSignedIn"/> are UX only — the server enforces everything.</para>
    /// Strict C# 5.
    /// </summary>
    public sealed class RymiqAccountService
    {
        public const string SessionKey = "rymiq.session";
        /// <summary>Access tokens are refreshed when fewer than this many seconds remain.</summary>
        public const int RefreshSkewSeconds = 60;

        private static readonly object sharedGate = new object();
        private static RymiqAccountService shared;

        /// <summary>Process-wide instance used by the UIs (lazy; touches neither the network nor the keychain until used).</summary>
        public static RymiqAccountService Shared
        {
            get
            {
                lock (sharedGate)
                {
                    if (shared == null) shared = new RymiqAccountService(RymiqEndpoints.ResolveBaseUrl(null), null);
                    return shared;
                }
            }
        }

        /// <summary>The shared instance if it was created (never creates it).</summary>
        public static RymiqAccountService SharedIfCreated
        {
            get { lock (sharedGate) return shared; }
        }

        private readonly object gate = new object();
        private string baseUrl;
        private SecureTokenStore store;

        private RymiqAccountState state = RymiqAccountState.SignedOut;
        private string message = "";
        private string accessToken;
        private DateTime accessExpiresUtc = DateTime.MinValue;
        private string refreshToken;
        private string sessionId = "";
        private string userId = "";
        private string email = "";
        private string name = "";
        private RymiqAccountSnapshot me; // parsed /me (null = never fetched)
        private string lastRouteLabel = "";
        private long creditsRemaining = -1;
        private Task<RymiqAccessGrant> refreshInFlight;
        private int refreshInFlightGeneration = -1;
        /// <summary>Incremented whenever the session changes identity (sign-in, restore, sign-out, server change):
        /// results of work started for an older session are dropped.</summary>
        private int sessionGeneration;
        /// <summary>Last access token a server rejected (never adopted again from the shared store).</summary>
        private string lastRejectedAccess;
        /// <summary>Serializes writes / deletes of the stored session within this process.</summary>
        private readonly object storeGate = new object();
        private CancellationTokenSource signInCts;
        private RymiqSignInPrompt pendingPrompt;
        private RymiqRealtimeClient realtime;

        /// <summary>Opens the login URL (default: the system browser). Tests replace it.</summary>
        public Action<string> BrowserOpener = RymiqEndpoints.OpenUrlInBrowser;
        /// <summary>Open the login URL automatically when sign-in starts (the prompt also offers "Copy link").</summary>
        public bool OpenBrowserAutomatically = true;
        /// <summary>Lower bound for the poll interval (protocol default 2 s; tests lower it).</summary>
        public int MinPollIntervalMs = 1000;
        /// <summary>/me results younger than this are served from cache by <see cref="GetMeAsync"/>.</summary>
        public int MeCacheSeconds = 60;
        public int HttpTimeoutMs = 20000;
        /// <summary>How long a refresh waits for another codeLess process that is refreshing the same session.</summary>
        public int CrossProcessLockTimeoutMs = CrossProcessLock.DefaultTimeoutMs;
        /// <summary>Test seams.</summary>
        public Func<DateTime> UtcNow = delegate { return DateTime.UtcNow; };
        public Func<int, CancellationToken, Task> DelayAsync = delegate(int ms, CancellationToken ct) { return Task.Delay(ms, ct); };

        /// <summary>State or account data changed (sign-in, sign-out, /me refreshed, error).</summary>
        public event EventHandler<RymiqStateChangedEventArgs> StateChanged;
        /// <summary>/auth/start returned: show the user code and login link.</summary>
        public event EventHandler<RymiqSignInPrompt> SignInPromptReady;
        /// <summary>The session ended (user sign-out, revoked or expired session). Raised after tokens were dropped.</summary>
        public event EventHandler<RymiqSignedOutEventArgs> SignedOut;
        /// <summary>An AI response reported route / credits (see <see cref="RymiqAccountSnapshot.LastRouteLabel"/>).</summary>
        public event EventHandler UsageUpdated;

        /// <param name="baseUrl">Server base ("https://backend-savabot.savatarr.com"); null/invalid = default.</param>
        /// <param name="store">Secret store; null = <see cref="SecureTokenStore.CreateDefault"/> on first use.</param>
        public RymiqAccountService(string baseUrl, SecureTokenStore store)
        {
            this.baseUrl = RymiqEndpoints.NormalizeBaseUrl(baseUrl) ?? RymiqEndpoints.DefaultBaseUrl;
            this.store = store;
        }

        /// <summary>Applies <see cref="IdePersistentSettings.RymiqBaseUrl"/> (and the env override). Call at startup / after settings change.</summary>
        public void Configure(IdePersistentSettings settings)
        {
            BaseUrl = RymiqEndpoints.ResolveBaseUrl(settings);
        }

        /// <summary>Server base URL. Changing it forgets the previous server's session in memory (call <see cref="TryRestoreSession"/> again).</summary>
        public string BaseUrl
        {
            get { lock (gate) return baseUrl; }
            set
            {
                string n = RymiqEndpoints.NormalizeBaseUrl(value) ?? RymiqEndpoints.DefaultBaseUrl;
                bool wasSignedIn;
                lock (gate)
                {
                    if (string.Equals(n, baseUrl, StringComparison.OrdinalIgnoreCase)) return;
                    baseUrl = n;
                    // Tokens belong to the previous server: never send them to the new one. The stored session stays
                    // tagged with its server and is only restored for that server.
                    wasSignedIn = refreshToken != null;
                    accessToken = null;
                    accessExpiresUtc = DateTime.MinValue;
                    refreshToken = null;
                    me = null;
                    sessionGeneration++;
                }
                DisconnectRealtime();
                if (wasSignedIn) SetState(RymiqAccountState.SignedOut, "");
            }
        }

        /// <summary>"https://host/api/ide".</summary>
        public string ApiBaseUrl { get { return BaseUrl + "/api/ide"; } }
        /// <summary>"https://host/api/ide/v1" (the rymiq vendor's OpenAI-compatible base).</summary>
        public string VendorBaseUrl { get { return ApiBaseUrl + "/v1"; } }

        /// <summary>Realtime (WebSocket) autocomplete client bound to this account (lazy, no connection until used).</summary>
        public RymiqRealtimeClient Realtime
        {
            get
            {
                lock (gate)
                {
                    if (realtime == null) realtime = new RymiqRealtimeClient(this);
                    return realtime;
                }
            }
        }

        private void DisconnectRealtime()
        {
            RymiqRealtimeClient r;
            lock (gate) r = realtime;
            if (r != null) { try { r.Disconnect(); } catch { } }
        }

        public SecureTokenStore TokenStore
        {
            get
            {
                lock (gate)
                {
                    if (store == null) store = SecureTokenStore.CreateDefault(null);
                    return store;
                }
            }
        }

        public RymiqAccountState State { get { lock (gate) return state; } }
        /// <summary>UX hint only (has a refresh token); the server is the authority.</summary>
        public bool IsSignedIn { get { lock (gate) return state == RymiqAccountState.SignedIn && refreshToken != null; } }
        public string Email { get { lock (gate) return email; } }
        /// <summary>The prompt of the sign-in in progress (null when none).</summary>
        public RymiqSignInPrompt PendingSignInPrompt { get { lock (gate) return pendingPrompt; } }

        public RymiqAccountSnapshot GetSnapshot()
        {
            lock (gate) return BuildSnapshotLocked();
        }

        private RymiqAccountSnapshot BuildSnapshotLocked()
        {
            RymiqAccountSnapshot s = new RymiqAccountSnapshot();
            RymiqAccountSnapshot m = me;
            if (m != null)
            {
                s.PlanId = m.PlanId; s.PlanLabel = m.PlanLabel; s.PlanStatus = m.PlanStatus;
                s.PlanEffectiveId = m.PlanEffectiveId; s.Suspended = m.Suspended;
                s.DailyFairUseUsedMicros = m.DailyFairUseUsedMicros; s.DailyFairUseLimitMicros = m.DailyFairUseLimitMicros;
                s.DailyFairUseResetsAt = m.DailyFairUseResetsAt;
                s.PeriodStart = m.PeriodStart; s.PeriodEnd = m.PeriodEnd;
                s.CreditsUsedMicros = m.CreditsUsedMicros; s.CreditsIncludedMicros = m.CreditsIncludedMicros;
                foreach (RymiqUsageMeter u in m.Usage) { RymiqUsageMeter c = new RymiqUsageMeter(); c.Key = u.Key; c.Used = u.Used; c.Limit = u.Limit; c.Billing = u.Billing; s.Usage.Add(c); }
                foreach (RymiqModelInfo mi in m.Models) s.Models.Add(CopyModel(mi));
                s.AutocompleteEnabled = m.AutocompleteEnabled; s.PremiumModels = m.PremiumModels;
                s.MaxInputTokens = m.MaxInputTokens; s.RequestsPerMinute = m.RequestsPerMinute; s.ConcurrentStreams = m.ConcurrentStreams;
                s.BillingUrl = m.BillingUrl; s.DashboardUrl = m.DashboardUrl; s.MeFetchedUtc = m.MeFetchedUtc;
            }
            if (s.Models.Count == 0) s.Models = FallbackModels();
            s.State = state;
            s.Message = message ?? "";
            s.UserId = userId ?? "";
            s.Email = email ?? "";
            s.Name = name ?? "";
            s.LastRouteLabel = lastRouteLabel ?? "";
            s.CreditsRemainingMicros = creditsRemaining;
            if (store != null)
            {
                try { s.TokenStoreName = store.BackendName; s.TokenStoreIsHardwareBacked = store.IsHardwareBacked; } catch { }
            }
            return s;
        }

        private static RymiqModelInfo CopyModel(RymiqModelInfo m)
        {
            RymiqModelInfo c = new RymiqModelInfo();
            c.Id = m.Id; c.Label = m.Label; c.Description = m.Description; c.Available = m.Available;
            return c;
        }

        private static List<RymiqModelInfo> FallbackModels()
        {
            List<RymiqModelInfo> list = new List<RymiqModelInfo>();
            foreach (string id in RymiqModels.TierIds)
            {
                RymiqModelInfo m = new RymiqModelInfo();
                m.Id = id;
                m.Label = RymiqModels.FallbackLabel(id);
                list.Add(m);
            }
            return list;
        }

        /// <summary>Tiers for a model picker (from /me, else the three ids with fallback labels).</summary>
        public List<RymiqModelInfo> GetModels()
        {
            return GetSnapshot().Models;
        }

        /// <summary>Server label for a tier, or null when /me is unknown.</summary>
        public string GetModelLabel(string tierId)
        {
            lock (gate)
            {
                if (me == null) return null;
                foreach (RymiqModelInfo m in me.Models)
                    if (string.Equals(m.Id, tierId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(m.Label)) return m.Label;
                return null;
            }
        }

        /// <summary>UX hint: false only when /me says the tier is unavailable on this plan.</summary>
        public bool IsTierAvailable(string tierId)
        {
            lock (gate)
            {
                if (me == null) return true;
                foreach (RymiqModelInfo m in me.Models)
                    if (string.Equals(m.Id, tierId, StringComparison.OrdinalIgnoreCase)) return m.Available;
                return true;
            }
        }

        // ------------------------------------------------------------------ PKCE

        /// <summary>48 random bytes, base64url (64 chars). Generated per sign-in.</summary>
        public static string CreateCodeVerifier()
        {
            byte[] b = new byte[48];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Base64Url(b);
        }

        /// <summary>base64url(sha256(ascii(verifier))) — the S256 challenge.</summary>
        public static string ComputeCodeChallenge(string verifier)
        {
            using (SHA256 sha = SHA256.Create())
                return Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier ?? "")));
        }

        public static string Base64Url(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        // ------------------------------------------------------------------ HTTP

        /// <summary>Unauthenticated call (sign-in / refresh) to the current server.</summary>
        private LedgerHttpResponse SendJson(string method, string path, object body, int timeoutMs)
        {
            return SendJsonTo(ApiBaseUrl, method, path, body, null, timeoutMs);
        }

        /// <summary>Bearer call: the URL comes from the grant's own server, verified right before sending.</summary>
        private LedgerHttpResponse SendJson(string method, string path, object body, RymiqAccessGrant grant, int timeoutMs)
        {
            EnsureGrantCurrent(grant);
            return SendJsonTo(grant.ApiBaseUrl, method, path, body, grant.Token, timeoutMs);
        }

        private LedgerHttpResponse SendJsonTo(string apiBase, string method, string path, object body, string bearer, int timeoutMs)
        {
            LedgerHttpRequest r = new LedgerHttpRequest();
            r.Feature = RymiqEndpoints.NetworkFeature;
            r.Method = method;
            r.Url = apiBase + path;
            r.TimeoutMs = timeoutMs > 0 ? timeoutMs : HttpTimeoutMs;
            r.UserAgent = RymiqEndpoints.ClientHeader;
            r.Accept = "application/json";
            r.Headers["X-Rymiq-Client"] = RymiqEndpoints.ClientHeader;
            if (!string.IsNullOrEmpty(bearer)) r.Headers["Authorization"] = "Bearer " + bearer;
            if (body != null)
            {
                r.Body = Encoding.UTF8.GetBytes(RymiqJson.Serialize(body));
                r.ContentType = "application/json";
            }
            r.AllowCrossHostRedirects = false;
            r.BlockedMessage = RymiqEndpoints.OfflineMessage;
            r.MaxResponseBytes = 4L * 1024 * 1024;
            LedgerHttpResponse res = LedgerHttp.Send(r); // NetworkBlockedException in Offline Mode propagates
            if (res.Status <= 0)
                throw RymiqApiException.Network(NetworkLedger.HostOf(r.Url), res.Error, null);
            return res;
        }

        private Task<LedgerHttpResponse> SendJsonAsync(string method, string path, object body, int timeoutMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.Run(delegate
            {
                ct.ThrowIfCancellationRequested();
                return SendJson(method, path, body, timeoutMs);
            });
        }

        private Task<LedgerHttpResponse> SendJsonAsync(string method, string path, object body, RymiqAccessGrant grant, int timeoutMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.Run(delegate
            {
                ct.ThrowIfCancellationRequested();
                return SendJson(method, path, body, grant, timeoutMs);
            });
        }

        internal static string GetHeader(LedgerHttpResponse res, string name)
        {
            if (res == null || res.Headers == null) return null;
            foreach (KeyValuePair<string, string> kv in res.Headers)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            return null;
        }

        internal static RymiqApiException ErrorFrom(LedgerHttpResponse res)
        {
            return RymiqApiException.FromHttp(res.Status, res.Body, GetHeader(res, "Retry-After"));
        }

        /// <summary>As <see cref="ErrorFrom(LedgerHttpResponse)"/>, keeping an upgrade link only when it points back to <paramref name="baseUrl"/>'s site.</summary>
        internal static RymiqApiException ErrorFrom(LedgerHttpResponse res, string baseUrl)
        {
            return RymiqApiException.FromHttp(res.Status, res.Body, GetHeader(res, "Retry-After"), baseUrl);
        }

        // ------------------------------------------------------------------ Sign-in

        public Task<RymiqAccountSnapshot> BeginSignInAsync(string deviceName, CancellationToken ct)
        {
            return BeginSignInAsync(deviceName, null, ct);
        }

        /// <summary>
        /// Starts the browser sign-in (PKCE), opens the login URL, then polls until approved, denied, expired or cancelled.
        /// <paramref name="onPrompt"/> (and <see cref="SignInPromptReady"/>) fire on a worker thread as soon as the user code
        /// is known. A new call cancels a sign-in that is still pending. Throws <see cref="RymiqApiException"/> (user-facing
        /// message), <see cref="NetworkBlockedException"/> in Offline Mode, or OperationCanceledException.
        /// </summary>
        public async Task<RymiqAccountSnapshot> BeginSignInAsync(string deviceName, Action<RymiqSignInPrompt> onPrompt, CancellationToken ct)
        {
            CancellationTokenSource mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationTokenSource previous;
            lock (gate)
            {
                previous = signInCts;
                signInCts = mine;
                pendingPrompt = null;
            }
            if (previous != null) { try { previous.Cancel(); } catch { } }
            CancellationToken token = mine.Token;
            SetState(RymiqAccountState.SigningIn, "Waiting for sign-in in your browser…");
            try
            {
                string verifier = CreateCodeVerifier();
                string challenge = ComputeCodeChallenge(verifier);
                Dictionary<string, object> client = new Dictionary<string, object>();
                client["name"] = "codeLess";
                client["version"] = RymiqEndpoints.ClientVersion;
                client["platform"] = RymiqEndpoints.ClientPlatform;
                client["device_name"] = string.IsNullOrWhiteSpace(deviceName) ? RymiqEndpoints.DefaultDeviceName() : deviceName.Trim();
                Dictionary<string, object> startBody = new Dictionary<string, object>();
                startBody["code_challenge"] = challenge;
                startBody["code_challenge_method"] = "S256";
                startBody["client"] = client;

                string signInBase = BaseUrl;
                LedgerHttpResponse res = await SendJsonAsync("POST", "/auth/start", startBody, 0, token).ConfigureAwait(false);
                if (!res.IsSuccess) throw ErrorFrom(res, signInBase);
                Dictionary<string, object> start = RymiqJson.Parse(res.Body);
                string requestId = RymiqJson.GetString(start, "request_id");
                string loginUrl = RymiqJson.GetString(start, "login_url");
                if (string.IsNullOrEmpty(requestId) || string.IsNullOrEmpty(loginUrl))
                    throw new RymiqApiException("Rymiq AI returned an unexpected sign-in response. Try again later.");
                if (!RymiqEndpoints.IsTrustedServerUrl(loginUrl, signInBase))
                    throw new RymiqApiException("Rymiq AI returned a sign-in link that is not an https link to the Rymiq AI site; codeLess refused to open it.");
                int pollSeconds = (int)Math.Max(0, Math.Min(60, RymiqJson.GetLong(start, "poll_interval", 2)));
                int expiresIn = (int)Math.Max(30, Math.Min(3600, RymiqJson.GetLong(start, "expires_in", 600)));

                RymiqSignInPrompt prompt = new RymiqSignInPrompt();
                prompt.RequestId = requestId;
                prompt.UserCode = RymiqJson.GetString(start, "user_code");
                prompt.LoginUrl = loginUrl;
                prompt.ExpiresInSeconds = expiresIn;
                if (OpenBrowserAutomatically)
                {
                    Action<string> opener = BrowserOpener;
                    if (opener != null)
                    {
                        try { opener(loginUrl); prompt.BrowserOpened = true; } catch { }
                    }
                }
                lock (gate) { if (signInCts == mine) pendingPrompt = prompt; }
                if (onPrompt != null) { try { onPrompt(prompt); } catch { } }
                EventHandler<RymiqSignInPrompt> ph = SignInPromptReady;
                if (ph != null) { try { ph(this, prompt); } catch { } }

                DateTime deadline = UtcNow().AddSeconds(expiresIn);
                int intervalMs = Math.Max(MinPollIntervalMs, pollSeconds * 1000);
                Dictionary<string, object> pollBody = new Dictionary<string, object>();
                pollBody["request_id"] = requestId;
                pollBody["code_verifier"] = verifier;
                while (true)
                {
                    await DelayAsync(intervalMs, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (UtcNow() > deadline)
                        throw SignInError("expired", "The sign-in request expired. Start sign-in again.");
                    LedgerHttpResponse pr;
                    try
                    {
                        pr = await SendJsonAsync("POST", "/auth/poll", pollBody, 0, token).ConfigureAwait(false);
                    }
                    catch (RymiqApiException nex)
                    {
                        if (nex.Code == "network_error") continue; // transient: keep polling until the request expires
                        throw;
                    }
                    // A sign-in cancelled (or superseded) while the poll was in flight must not complete.
                    token.ThrowIfCancellationRequested();
                    lock (gate) { if (signInCts != mine) throw new OperationCanceledException(token); }
                    if (pr.Status == 200)
                    {
                        ApplyTokenResponse(pr.Body, null, -1, mine);
                        break;
                    }
                    string status = RymiqJson.GetString(RymiqJson.Parse(pr.Body), "status");
                    if (pr.Status == 202 || status == "pending") continue;
                    if (pr.Status == 429 || status == "slow_down")
                    {
                        intervalMs = Math.Min(intervalMs + Math.Max(1000, MinPollIntervalMs), 30000);
                        continue;
                    }
                    if (status == "denied" || pr.Status == 403)
                        throw SignInError("denied", "Sign-in was denied in the browser.");
                    if (status == "expired" || pr.Status == 410)
                        throw SignInError("expired", "The sign-in request expired or was already used. Start sign-in again.");
                    if (status == "invalid_verifier" || pr.Status == 400)
                        throw SignInError("invalid_verifier", "The sign-in request could not be verified. Start sign-in again.");
                    throw ErrorFrom(pr, signInBase);
                }
                lock (gate) { if (signInCts == mine) pendingPrompt = null; }
                SetState(RymiqAccountState.SignedIn, null); // keeps a "could not store the session securely" warning
                try { await RefreshMeAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { /* account details load later; signed in regardless */ }
                return GetSnapshot();
            }
            catch (OperationCanceledException)
            {
                RestoreStateAfterFailedSignIn(mine, "");
                throw;
            }
            catch (Exception ex)
            {
                RestoreStateAfterFailedSignIn(mine, ex.Message);
                throw;
            }
            finally
            {
                lock (gate)
                {
                    if (signInCts == mine) { signInCts = null; pendingPrompt = null; }
                }
                mine.Dispose();
            }
        }

        /// <summary>Cancels a pending sign-in (no-op when none).</summary>
        public void CancelSignIn()
        {
            CancellationTokenSource c;
            lock (gate) c = signInCts;
            if (c != null) { try { c.Cancel(); } catch { } }
        }

        private static RymiqApiException SignInError(string code, string msg)
        {
            RymiqApiException e = new RymiqApiException(msg);
            e.Code = code;
            return e;
        }

        private void RestoreStateAfterFailedSignIn(CancellationTokenSource attempt, string error)
        {
            bool current, hasSession;
            lock (gate)
            {
                current = signInCts == attempt;
                hasSession = refreshToken != null;
            }
            if (!current) return; // a newer sign-in owns the state
            if (hasSession) SetState(RymiqAccountState.SignedIn, error);
            else if (string.IsNullOrEmpty(error)) SetState(RymiqAccountState.SignedOut, "");
            else SetState(RymiqAccountState.Error, error);
        }

        // ------------------------------------------------------------------ Stored session

        private sealed class StoredSession
        {
            public string RefreshToken = "";
            public string AccessToken = "";
            public DateTime AccessExpiresUtc = DateTime.MinValue;
            public string SessionId = "";
            public string UserId = "";
            public string Email = "";
            public string Name = "";
            public string BaseUrl;
        }

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private StoredSession ReadStoredSession()
        {
            string raw = null;
            try { raw = TokenStore.Get(SessionKey); } catch { }
            Dictionary<string, object> d = RymiqJson.Parse(raw);
            if (d == null) return null;
            StoredSession st = new StoredSession();
            st.RefreshToken = RymiqJson.GetString(d, "refresh_token");
            if (string.IsNullOrEmpty(st.RefreshToken)) return null;
            st.AccessToken = RymiqJson.GetString(d, "access_token");
            long exp = RymiqJson.GetLong(d, "access_expires_at", 0);
            if (exp > 0 && !string.IsNullOrEmpty(st.AccessToken))
            {
                try { st.AccessExpiresUtc = UnixEpoch.AddSeconds(exp); } catch { st.AccessExpiresUtc = DateTime.MinValue; }
            }
            st.SessionId = RymiqJson.GetString(d, "session_id");
            st.UserId = RymiqJson.GetString(d, "user_id");
            st.Email = RymiqJson.GetString(d, "email");
            st.Name = RymiqJson.GetString(d, "name");
            st.BaseUrl = RymiqEndpoints.NormalizeBaseUrl(RymiqJson.GetString(d, "base_url"));
            return st;
        }

        /// <summary>True when a stored session may be used with this account's server (untagged legacy entries count).</summary>
        private bool IsForCurrentServer(StoredSession st)
        {
            return st != null && (st.BaseUrl == null || string.Equals(st.BaseUrl, BaseUrl, StringComparison.OrdinalIgnoreCase));
        }

        private static string SerializeSession(string rt, string at, DateTime atExpiresUtc, string sid, string uid, string mail, string nm, string server)
        {
            Dictionary<string, object> persisted = new Dictionary<string, object>();
            persisted["refresh_token"] = rt;
            persisted["access_token"] = at ?? "";
            persisted["access_expires_at"] = atExpiresUtc > UnixEpoch ? (long)(atExpiresUtc - UnixEpoch).TotalSeconds : 0L;
            persisted["session_id"] = sid ?? "";
            persisted["user_id"] = uid ?? "";
            persisted["email"] = mail ?? "";
            persisted["name"] = nm ?? "";
            persisted["base_url"] = server ?? "";
            return RymiqJson.Serialize(persisted);
        }

        private bool IsStaleLocked(string expectedPreviousRefresh, int expectedGeneration, CancellationTokenSource signInAttempt)
        {
            if (signInAttempt != null)
            {
                bool cancelled;
                try { cancelled = signInAttempt.IsCancellationRequested; } catch (ObjectDisposedException) { cancelled = true; }
                return signInCts != signInAttempt || cancelled;
            }
            if (expectedPreviousRefresh != null)
                return refreshToken != expectedPreviousRefresh || sessionGeneration != expectedGeneration;
            return false;
        }

        /// <summary>
        /// Applies a token response: the session is checked (still the same session / sign-in attempt) and saved to the
        /// secure store BEFORE the new access token becomes usable. <paramref name="expectedPreviousRefresh"/> /
        /// <paramref name="expectedGeneration"/>: for refreshes, the rotated token and the session generation it belongs to.
        /// <paramref name="signInAttempt"/>: for sign-in, the attempt that must still be current and not cancelled.
        /// </summary>
        private RymiqAccessGrant ApplyTokenResponse(string body, string expectedPreviousRefresh, int expectedGeneration, CancellationTokenSource signInAttempt)
        {
            Dictionary<string, object> t = RymiqJson.Parse(body);
            string at = RymiqJson.GetString(t, "access_token");
            string rt = RymiqJson.GetString(t, "refresh_token");
            if (string.IsNullOrEmpty(at) || string.IsNullOrEmpty(rt))
                throw new RymiqApiException("Rymiq AI returned an incomplete sign-in token. Sign in again.");
            long expiresIn = Math.Max(30, RymiqJson.GetLong(t, "expires_in", 900));
            DateTime expiresUtc = UtcNow().AddSeconds(expiresIn);
            Dictionary<string, object> user = RymiqJson.GetDict(t, "user");
            string sid = RymiqJson.GetString(t, "session_id");

            lock (storeGate)
            {
                string uid, mail, nm, server;
                bool stale;
                lock (gate)
                {
                    stale = IsStaleLocked(expectedPreviousRefresh, expectedGeneration, signInAttempt);
                    uid = user != null ? RymiqJson.GetString(user, "id") : userId;
                    mail = user != null ? RymiqJson.GetString(user, "email") : email;
                    nm = user != null ? RymiqJson.GetString(user, "name") : name;
                    if (string.IsNullOrEmpty(sid)) sid = sessionId;
                    server = baseUrl;
                }
                if (stale)
                {
                    if (signInAttempt != null) throw new OperationCanceledException();
                    // Signed out / a new session started while refreshing: never overwrite the store. The token we
                    // rotated is dead now, so a stored copy of it (and only that) is removed.
                    StoredSession st = ReadStoredSession();
                    if (st != null && st.RefreshToken == expectedPreviousRefresh)
                    {
                        try { TokenStore.Delete(SessionKey); } catch { }
                    }
                    throw RymiqApiException.NotSignedIn();
                }

                bool saved = false;
                string saveError = "";
                try
                {
                    saved = TokenStore.Set(SessionKey, SerializeSession(rt, at, expiresUtc, sid, uid, mail, nm, server));
                    if (!saved) saveError = TokenStore.LastError;
                }
                catch (Exception ex) { saveError = ex.Message; }

                string storeName = saved ? "" : SafeStoreName();
                RymiqAccessGrant grant = new RymiqAccessGrant();
                lock (gate)
                {
                    if (IsStaleLocked(expectedPreviousRefresh, expectedGeneration, signInAttempt))
                    {
                        stale = true;
                    }
                    else
                    {
                        accessToken = at;
                        accessExpiresUtc = expiresUtc;
                        refreshToken = rt;
                        sessionId = sid ?? "";
                        userId = uid ?? "";
                        email = mail ?? "";
                        name = nm ?? "";
                        if (signInAttempt != null) sessionGeneration++;
                        if (!saved)
                            message = "Signed in, but the session could not be stored securely in " + storeName +
                                      (string.IsNullOrEmpty(saveError) ? "" : " (" + saveError + ")") + "; you will need to sign in again after restarting codeLess.";
                        else if (expectedPreviousRefresh == null) message = "";
                        grant.Token = at;
                        grant.BaseUrl = baseUrl;
                    }
                }
                if (stale)
                {
                    // Ended between the save and now: what we just wrote belongs to this refresh, remove it.
                    if (saved) { try { TokenStore.Delete(SessionKey); } catch { } }
                    if (signInAttempt != null) throw new OperationCanceledException();
                    throw RymiqApiException.NotSignedIn();
                }
                return grant;
            }
        }

        private string SafeStoreName()
        {
            try { return TokenStore.BackendName; } catch { return "the secure store"; }
        }

        // ------------------------------------------------------------------ Session restore

        /// <summary>
        /// Loads a saved session from the secure store (no network). Blocking (may run the keychain tool): call from a
        /// worker thread. Returns true when a session was found (state becomes SignedIn).
        /// </summary>
        public bool TryRestoreSession()
        {
            lock (gate) { if (refreshToken != null) return true; }
            StoredSession st = ReadStoredSession();
            if (st == null) return false;
            if (!IsForCurrentServer(st)) return false; // a session for another server is never sent here
            lock (gate)
            {
                if (refreshToken != null) return true;
                refreshToken = st.RefreshToken;
                sessionId = st.SessionId;
                userId = st.UserId;
                email = st.Email;
                name = st.Name;
                bool accessUsable = !string.IsNullOrEmpty(st.AccessToken) && (st.AccessExpiresUtc - UtcNow()).TotalSeconds > RefreshSkewSeconds;
                accessToken = accessUsable ? st.AccessToken : null;
                accessExpiresUtc = accessUsable ? st.AccessExpiresUtc : DateTime.MinValue;
                sessionGeneration++;
            }
            SetState(RymiqAccountState.SignedIn, "");
            return true;
        }

        /// <summary>
        /// <see cref="TryRestoreSession"/> on a worker thread, then refreshes /me (network errors keep the session; a
        /// revoked/expired session signs out and raises <see cref="SignedOut"/>).
        /// </summary>
        public async Task<bool> RestoreSessionAsync(CancellationToken ct)
        {
            bool found = await Task.Run(delegate { return TryRestoreSession(); }).ConfigureAwait(false);
            if (!found) return false;
            try { await RefreshMeAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { }
            return IsSignedIn;
        }

        // ------------------------------------------------------------------ Tokens

        /// <summary>
        /// A valid access token (refreshed when &lt; 60 s remain, or always when <paramref name="forceRefresh"/>).
        /// Concurrent callers share one refresh. Throws <see cref="RymiqApiException"/> (Code "not_signed_in" when signed
        /// out; session_revoked / session_expired after the session ended), or <see cref="NetworkBlockedException"/>.
        /// Prefer <see cref="GetAccessGrantAsync"/> when the token is sent somewhere (it carries the token's server).
        /// </summary>
        public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            RymiqAccessGrant g = await GetAccessGrantAsync(forceRefresh, ct).ConfigureAwait(false);
            return g.Token;
        }

        /// <summary>As <see cref="GetAccessTokenAsync"/>, plus the server the token belongs to (one snapshot).</summary>
        public async Task<RymiqAccessGrant> GetAccessGrantAsync(bool forceRefresh, CancellationToken ct)
        {
            Task<RymiqAccessGrant> t;
            lock (gate)
            {
                if (refreshToken == null) throw RymiqApiException.NotSignedIn();
                if (!forceRefresh && accessToken != null && (accessExpiresUtc - UtcNow()).TotalSeconds > RefreshSkewSeconds)
                {
                    RymiqAccessGrant g = new RymiqAccessGrant();
                    g.Token = accessToken;
                    g.BaseUrl = baseUrl;
                    return g;
                }
                if (refreshInFlight == null || refreshInFlight.IsCompleted || refreshInFlightGeneration != sessionGeneration)
                {
                    int gen = sessionGeneration;
                    string stale = accessToken;
                    bool force = forceRefresh;
                    refreshInFlight = Task.Run(delegate { return RefreshCore(gen, stale, force); });
                    refreshInFlightGeneration = gen;
                }
                t = refreshInFlight;
            }
            if (!ct.CanBeCanceled) return await t.ConfigureAwait(false);
            TaskCompletionSource<bool> cancelled = new TaskCompletionSource<bool>();
            using (ct.Register(delegate { cancelled.TrySetResult(true); }))
            {
                Task done = await Task.WhenAny(t, cancelled.Task).ConfigureAwait(false);
                if (done != t) throw new OperationCanceledException(ct);
            }
            return await t.ConfigureAwait(false);
        }

        /// <summary>Throws when <paramref name="grant"/>'s token does not belong to the account's current server any more
        /// (the base URL changed or the session ended after the token was taken): the request must not be sent.</summary>
        public void EnsureGrantCurrent(RymiqAccessGrant grant)
        {
            if (grant == null || string.IsNullOrEmpty(grant.Token)) throw RymiqApiException.NotSignedIn();
            lock (gate)
            {
                if (refreshToken == null) throw RymiqApiException.NotSignedIn();
                if (!string.Equals(grant.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    RymiqApiException e = new RymiqApiException("Rymiq AI: the server address changed while the request was being prepared, so it was not sent. Try again.");
                    e.Code = "server_changed";
                    throw e;
                }
            }
        }

        /// <summary>Absolute expiry of <paramref name="token"/> when it is the current access token (DateTime.MinValue otherwise).</summary>
        public DateTime GetAccessTokenExpiryUtc(string token)
        {
            lock (gate) return token != null && token == accessToken ? accessExpiresUtc : DateTime.MinValue;
        }

        /// <summary>Drops <paramref name="rejectedToken"/> if it is still the current access token (after a 401), so the next
        /// <see cref="GetAccessTokenAsync"/> refreshes once even when several requests were rejected together.</summary>
        public void InvalidateAccessToken(string rejectedToken)
        {
            lock (gate)
            {
                if (rejectedToken == null) return;
                lastRejectedAccess = rejectedToken;
                if (accessToken == rejectedToken)
                {
                    accessToken = null;
                    accessExpiresUtc = DateTime.MinValue;
                }
            }
        }

        private static RymiqApiException SessionBusy()
        {
            RymiqApiException e = new RymiqApiException("Rymiq AI: another codeLess window is renewing the session and did not finish in time. Try again in a moment.");
            e.Code = "session_busy";
            return e;
        }

        /// <summary>Refresh-endpoint answers that definitely end the session (JSON error body with one of these codes).</summary>
        private static bool IsDefinitiveRefreshFailure(LedgerHttpResponse res, RymiqApiException ex)
        {
            if (res.Status != 400 && res.Status != 401 && res.Status != 403) return false;
            if (RymiqJson.Parse(res.Body) == null) return false; // proxy / captive portal page, not the server
            string c = ex.Code ?? "";
            return c == "session_revoked" || c == "session_expired" || c == "invalid_token" || c == "invalid_grant";
        }

        /// <summary>
        /// Runs on a worker thread under the cross-process session lock: re-reads the shared store, adopts a still-valid
        /// access token or a newer refresh token written by another codeLess process, and only otherwise rotates the
        /// refresh token on the server. <paramref name="staleAccess"/>: the access token the caller wants replaced.
        /// </summary>
        private RymiqAccessGrant RefreshCore(int gen, string staleAccess, bool force)
        {
            using (CrossProcessLock xl = CrossProcessLock.TryAcquire(TokenStore.LockDirectory, SessionKey, CrossProcessLockTimeoutMs))
            {
                if (xl == null) throw SessionBusy();
                string rt;
                lock (gate)
                {
                    if (sessionGeneration != gen || refreshToken == null) throw RymiqApiException.NotSignedIn();
                    rt = refreshToken;
                }

                StoredSession st = ReadStoredSession();
                if (st != null && IsForCurrentServer(st))
                {
                    lock (gate)
                    {
                        if (sessionGeneration != gen || refreshToken == null) throw RymiqApiException.NotSignedIn();
                        if (st.RefreshToken != refreshToken)
                        {
                            // Another process rotated the token (its copy is the live one; ours was used already).
                            refreshToken = st.RefreshToken;
                            if (!string.IsNullOrEmpty(st.SessionId)) sessionId = st.SessionId;
                            if (!string.IsNullOrEmpty(st.UserId)) userId = st.UserId;
                            if (!string.IsNullOrEmpty(st.Email)) email = st.Email;
                            if (!string.IsNullOrEmpty(st.Name)) name = st.Name;
                        }
                        rt = refreshToken;
                        bool adopt = !string.IsNullOrEmpty(st.AccessToken) &&
                                     (st.AccessExpiresUtc - UtcNow()).TotalSeconds >= RefreshSkewSeconds &&
                                     st.AccessToken != lastRejectedAccess &&
                                     !(force && st.AccessToken == staleAccess);
                        if (adopt)
                        {
                            accessToken = st.AccessToken;
                            accessExpiresUtc = st.AccessExpiresUtc;
                            RymiqAccessGrant g = new RymiqAccessGrant();
                            g.Token = accessToken;
                            g.BaseUrl = baseUrl;
                            return g;
                        }
                    }
                }

                Dictionary<string, object> body = new Dictionary<string, object>();
                body["refresh_token"] = rt;
                string server = BaseUrl;
                LedgerHttpResponse res = SendJson("POST", "/auth/refresh", body, 0); // network errors: transient, tokens kept
                if (res.Status == 200)
                    return ApplyTokenResponse(res.Body, rt, gen, null);

                RymiqApiException ex = ErrorFrom(res, server);
                if (IsDefinitiveRefreshFailure(res, ex))
                {
                    string reason = ex.IsSessionEnded ? ex.Code : "session_expired";
                    string msg = RymiqApiException.BuildUserMessage(401, reason, "", "", "", -1);
                    EndSession(reason, msg, rt);
                    RymiqApiException ended = new RymiqApiException(msg);
                    ended.Status = 401;
                    ended.Code = reason;
                    ended.ServerMessage = ex.ServerMessage;
                    throw ended;
                }
                if (res.Status == 401 || res.Status == 400 || res.Status == 403)
                {
                    // Not a recognizable answer from the service (captive portal, proxy, unknown code): keep the session.
                    throw RymiqApiException.Network(NetworkLedger.HostOf(server), "unexpected answer (HTTP " + res.Status +
                        ") while renewing the session; a proxy or captive portal may be intercepting the connection", null);
                }
                throw ex;
            }
        }

        /// <summary>Called when an AI endpoint answered 401 session_revoked / session_expired.</summary>
        public void HandleSessionEnded(string code, string userMessage)
        {
            string rt;
            lock (gate) rt = refreshToken;
            if (rt == null) return;
            EndSession(string.IsNullOrEmpty(code) ? "session_expired" : code,
                string.IsNullOrEmpty(userMessage) ? RymiqApiException.BuildUserMessage(401, code, "", "", "", -1) : userMessage, rt);
        }

        /// <summary>
        /// Drops all tokens (memory + store) and raises SignedOut. <paramref name="onlyIfRefresh"/>: skip when the session
        /// changed meanwhile. The stored copy is only deleted when it still belongs to the ended session (another process
        /// may already have signed in again).
        /// </summary>
        private void EndSession(string reason, string userMessage, string onlyIfRefresh)
        {
            string endedRefresh, endedSession;
            lock (gate)
            {
                if (onlyIfRefresh != null && refreshToken != onlyIfRefresh) return;
                if (refreshToken == null && state == RymiqAccountState.SignedOut) return;
                endedRefresh = refreshToken;
                endedSession = sessionId;
                sessionGeneration++;
                refreshToken = null;
                accessToken = null;
                accessExpiresUtc = DateTime.MinValue;
                sessionId = "";
                userId = "";
                email = "";
                name = "";
                me = null;
                lastRouteLabel = "";
                creditsRemaining = -1;
            }
            lock (storeGate)
            {
                StoredSession st = ReadStoredSession();
                bool ours = st != null && (st.RefreshToken == endedRefresh ||
                                           (!string.IsNullOrEmpty(endedSession) && st.SessionId == endedSession));
                if (ours) { try { TokenStore.Delete(SessionKey); } catch { } }
            }
            DisconnectRealtime();
            SetState(RymiqAccountState.SignedOut, reason == "signed_out" ? "" : userMessage);
            EventHandler<RymiqSignedOutEventArgs> h = SignedOut;
            if (h != null)
            {
                RymiqSignedOutEventArgs e = new RymiqSignedOutEventArgs();
                e.Reason = reason ?? "";
                e.Message = userMessage ?? "";
                try { h(this, e); } catch { }
            }
        }

        // ------------------------------------------------------------------ Account

        /// <summary>Cached /me (younger than <see cref="MeCacheSeconds"/>) or a fresh fetch.</summary>
        public async Task<RymiqAccountSnapshot> GetMeAsync(CancellationToken ct)
        {
            lock (gate)
            {
                if (me != null && (UtcNow() - me.MeFetchedUtc).TotalSeconds < MeCacheSeconds) return BuildSnapshotLocked();
            }
            return await RefreshMeAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Fetches /me now (plan, usage, tiers). Raises StateChanged.</summary>
        public async Task<RymiqAccountSnapshot> RefreshMeAsync(CancellationToken ct)
        {
            RymiqAccessGrant grant = await GetAccessGrantAsync(false, ct).ConfigureAwait(false);
            LedgerHttpResponse res = await SendJsonAsync("GET", "/me", null, grant, 0, ct).ConfigureAwait(false);
            if (res.Status == 401)
            {
                RymiqApiException ex = ErrorFrom(res, grant.BaseUrl);
                if (ex.IsSessionEnded) { HandleSessionEnded(ex.Code, ex.Message); throw ex; }
                InvalidateAccessToken(grant.Token);
                grant = await GetAccessGrantAsync(false, ct).ConfigureAwait(false);
                res = await SendJsonAsync("GET", "/me", null, grant, 0, ct).ConfigureAwait(false);
                if (res.Status == 401)
                {
                    ex = ErrorFrom(res, grant.BaseUrl);
                    if (ex.IsSessionEnded) HandleSessionEnded(ex.Code, ex.Message);
                    throw ex;
                }
            }
            if (!res.IsSuccess) throw ErrorFrom(res, grant.BaseUrl);
            RymiqAccountSnapshot parsed = ParseMe(res.Body, UtcNow(), grant.BaseUrl);
            lock (gate)
            {
                if (refreshToken == null) throw RymiqApiException.NotSignedIn();
                me = parsed;
                if (!string.IsNullOrEmpty(parsed.Email)) email = parsed.Email;
                if (!string.IsNullOrEmpty(parsed.Name)) name = parsed.Name;
                if (!string.IsNullOrEmpty(parsed.UserId)) userId = parsed.UserId;
            }
            SetState(RymiqAccountState.SignedIn, null);
            return GetSnapshot();
        }

        /// <summary>Parses a /me body (public for tests and for the UI's account page); URLs are checked against the default server.</summary>
        public static RymiqAccountSnapshot ParseMe(string body, DateTime fetchedUtc)
        {
            return ParseMe(body, fetchedUtc, RymiqEndpoints.DefaultBaseUrl);
        }

        /// <summary>Parses a /me body; billing / dashboard links are kept only when they point back to <paramref name="baseUrl"/>'s site.</summary>
        public static RymiqAccountSnapshot ParseMe(string body, DateTime fetchedUtc, string baseUrl)
        {
            RymiqAccountSnapshot s = new RymiqAccountSnapshot();
            s.MeFetchedUtc = fetchedUtc;
            Dictionary<string, object> root = RymiqJson.Parse(body);
            if (root == null) return s;
            Dictionary<string, object> user = RymiqJson.GetDict(root, "user");
            s.UserId = RymiqJson.GetString(user, "id");
            s.Email = RymiqJson.GetString(user, "email");
            s.Name = RymiqJson.GetString(user, "name");
            Dictionary<string, object> plan = RymiqJson.GetDict(root, "plan");
            s.PlanId = RymiqJson.GetString(plan, "id");
            s.PlanLabel = RymiqJson.GetString(plan, "label");
            s.PlanStatus = RymiqJson.GetString(plan, "status");
            s.PlanEffectiveId = RymiqJson.GetString(plan, "effective_id");
            s.Suspended = RymiqJson.GetBool(root, "suspended", false);
            s.PeriodStart = RymiqJson.GetString(plan, "period_start");
            s.PeriodEnd = RymiqJson.GetString(plan, "period_end");
            Dictionary<string, object> usage = RymiqJson.GetDict(root, "usage");
            if (usage != null)
            {
                foreach (KeyValuePair<string, object> kv in usage)
                {
                    Dictionary<string, object> u = kv.Value as Dictionary<string, object>;
                    if (u == null) continue;
                    if (kv.Key == "credits")
                    {
                        s.CreditsUsedMicros = RymiqJson.GetLong(u, "used_micros", 0);
                        s.CreditsIncludedMicros = RymiqJson.GetLong(u, "included_micros", 0);
                        continue;
                    }
                    if (kv.Key == "daily_unlimited")
                    {
                        // Optional: today's fair-use spend on the unlimited tiers ({used_micros, limit_micros, resets_at}).
                        s.DailyFairUseUsedMicros = Math.Max(0, RymiqJson.GetLong(u, "used_micros", 0));
                        s.DailyFairUseLimitMicros = Math.Max(0, RymiqJson.GetLong(u, "limit_micros", 0));
                        s.DailyFairUseResetsAt = RymiqJson.GetString(u, "resets_at");
                        continue;
                    }
                    RymiqUsageMeter m = new RymiqUsageMeter();
                    m.Key = kv.Key;
                    m.Used = RymiqJson.GetLong(u, "used", 0);
                    m.Limit = RymiqJson.GetLong(u, "limit");
                    m.Billing = (RymiqJson.GetString(u, "billing") ?? "").Trim().ToLowerInvariant();
                    s.Usage.Add(m);
                }
            }
            foreach (object o in RymiqJson.GetList(root, "models"))
            {
                Dictionary<string, object> md = o as Dictionary<string, object>;
                if (md == null) continue;
                RymiqModelInfo mi = new RymiqModelInfo();
                mi.Id = RymiqJson.GetString(md, "id");
                if (string.IsNullOrEmpty(mi.Id)) continue;
                mi.Label = RymiqJson.GetString(md, "label");
                if (string.IsNullOrEmpty(mi.Label)) mi.Label = RymiqModels.IsTier(mi.Id) ? RymiqModels.FallbackLabel(mi.Id) : mi.Id;
                mi.Description = RymiqJson.GetString(md, "description");
                mi.Available = RymiqJson.GetBool(md, "available", true);
                s.Models.Add(mi);
            }
            Dictionary<string, object> features = RymiqJson.GetDict(root, "features");
            s.AutocompleteEnabled = RymiqJson.GetBool(features, "autocomplete", true);
            s.PremiumModels = RymiqJson.GetBool(features, "premium_models", false);
            Dictionary<string, object> limits = RymiqJson.GetDict(root, "limits");
            s.MaxInputTokens = RymiqJson.GetLong(limits, "max_input_tokens", 0);
            s.RequestsPerMinute = RymiqJson.GetLong(limits, "requests_per_minute", 0);
            s.ConcurrentStreams = RymiqJson.GetLong(limits, "concurrent_streams", 0);
            if (s.DailyFairUseLimitMicros <= 0 && usage != null && usage.ContainsKey("daily_unlimited"))
                s.DailyFairUseLimitMicros = Math.Max(0, RymiqJson.GetLong(limits, "daily_unlimited_cost_micros", 0));
            Dictionary<string, object> urls = RymiqJson.GetDict(root, "urls");
            string billing = RymiqJson.GetString(urls, "billing");
            string dash = RymiqJson.GetString(urls, "dashboard");
            s.BillingUrl = RymiqEndpoints.IsTrustedServerUrl(billing, baseUrl) ? billing.Trim() : "";
            s.DashboardUrl = RymiqEndpoints.IsTrustedServerUrl(dash, baseUrl) ? dash.Trim() : "";
            return s;
        }

        /// <summary>Records the <c>rymiq</c> object of a chat response / the route label of a completion.</summary>
        public void ReportRouteInfo(string routeLabel, long creditsRemainingMicros)
        {
            lock (gate)
            {
                if (!string.IsNullOrEmpty(routeLabel)) lastRouteLabel = routeLabel;
                if (creditsRemainingMicros >= 0) creditsRemaining = creditsRemainingMicros;
            }
            EventHandler h = UsageUpdated;
            if (h != null) { try { h(this, EventArgs.Empty); } catch { } }
        }

        internal void ReportRouteInfo(Dictionary<string, object> rymiq)
        {
            if (rymiq == null) return;
            ReportRouteInfo(RymiqJson.GetString(rymiq, "route_label"), RymiqJson.GetLong(rymiq, "credits_remaining_micros", -1));
        }

        /// <summary>Revokes the session on the server (best effort) and forgets all tokens locally.</summary>
        public async Task SignOutAsync(CancellationToken ct)
        {
            CancelSignIn();
            RymiqAccessGrant grant = null;
            bool hadSession;
            lock (gate)
            {
                hadSession = refreshToken != null;
                if (accessToken != null && (accessExpiresUtc - UtcNow()).TotalSeconds > 5)
                {
                    grant = new RymiqAccessGrant();
                    grant.Token = accessToken;
                    grant.BaseUrl = baseUrl;
                }
            }
            if (hadSession)
            {
                try
                {
                    if (grant == null) grant = await GetAccessGrantAsync(false, ct).ConfigureAwait(false);
                    await SendJsonAsync("POST", "/auth/logout", new Dictionary<string, object>(), grant, 8000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch { /* offline / network: still forget locally */ }
            }
            EndSession("signed_out", "Signed out of Rymiq AI.", null);
        }

        // ------------------------------------------------------------------ State

        /// <param name="newMessage">null keeps the current message.</param>
        private void SetState(RymiqAccountState newState, string newMessage)
        {
            RymiqStateChangedEventArgs e = new RymiqStateChangedEventArgs();
            lock (gate)
            {
                e.PreviousState = state;
                state = newState;
                if (newMessage != null) message = newMessage;
                e.State = newState;
                e.Message = message ?? "";
                e.Snapshot = BuildSnapshotLocked();
            }
            EventHandler<RymiqStateChangedEventArgs> h = StateChanged;
            if (h != null) { try { h(this, e); } catch { } }
        }
    }
}
