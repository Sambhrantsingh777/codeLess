using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace codeLess.Studio
{
    /// <summary>Body of a fill-in-the-middle request (protocol §3.2). Prefix / suffix are cut to the protocol limits.</summary>
    public sealed class RymiqCompletionRequest
    {
        public const int MaxPrefixChars = 12000;
        public const int MaxSuffixChars = 4000;
        public string Prefix = "";
        public string Suffix = "";
        public string Language = "";
        /// <summary>Workspace-relative path ("src/app.py").</summary>
        public string Path = "";
        /// <summary>0 = let the server size the answer (64 tokens for a line, 128 for a block, 256 when invoked).</summary>
        public int MaxTokens = 0;
        /// <summary>"typing" (default) or "invoked" (the user asked for a suggestion).</summary>
        public string Intent = "";
        /// <summary>WebSocket only: the server may send the first line of a multi-line answer early (completion_partial).</summary>
        public bool Stream;

        public Dictionary<string, object> ToBody()
        {
            string p = Prefix ?? "";
            string s = Suffix ?? "";
            p = RymiqText.SafeTail(p, MaxPrefixChars);   // never split a surrogate pair at the cut
            s = RymiqText.SafeHead(s, MaxSuffixChars);
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["prefix"] = p;
            d["suffix"] = s;
            d["language"] = Language ?? "";
            d["path"] = Path ?? "";
            if (MaxTokens > 0) d["max_tokens"] = Math.Max(16, Math.Min(MaxTokens, 512));
            if (!string.IsNullOrEmpty(Intent)) d["intent"] = Intent;
            if (Stream) d["stream"] = true;
            return d;
        }
    }

    /// <summary>
    /// Low-latency Rymiq AI autocomplete over <c>GET /api/ide/v1/ws</c> (protocol §3.3) with HTTPS <c>/v1/complete</c>
    /// fallback. One multiplexed connection per account: auth frame (never a token in the URL), re-auth before the token
    /// expires, ping every 30 s while in use, closed after 5 idle minutes, at most 4 requests in flight, lazy reconnect with
    /// exponential backoff (HTTPS is used meanwhile). Connecting runs on the client's own timeout, never on a request's
    /// token (a superseded keystroke must not abort the shared connect). A connection that drops within 30 s counts as a
    /// failure (backoff); the failure count resets only after a connection stayed up 30 s. Turning Offline Mode on closes
    /// the socket. Every frame is counted in one Network Activity entry per connection; Offline Mode blocks the
    /// connection. Thread-safe; all methods are asynchronous. Strict C# 5.
    /// </summary>
    public sealed class RymiqRealtimeClient : IDisposable
    {
        public const string RealtimeFeature = "Rymiq AI (realtime)";
        private const int MaxFrameBytes = 1024 * 1024;

        private readonly RymiqAccountService account;
        private readonly object gate = new object();
        private Task<Connection> connectTask;
        private readonly Action<bool> offlineHandler;
        private bool offlineSubscribed;
        private SemaphoreSlim inFlight;
        private Connection conn;
        private int failures;
        private DateTime nextConnectAllowedUtc = DateTime.MinValue;
        private long idCounter;
        private string lastRouteLabel = "";
        private string lastTransport = "";
        private bool disposed;

        /// <summary>Use the WebSocket (false = HTTPS only).</summary>
        public bool UseWebSocket = true;
        public int MaxInFlight = 4;
        public int PingIntervalMs = 30000;
        public int AuthTimeoutMs = 5000;
        /// <summary>Upper bound for connect + authenticate (client-owned; independent of any request's cancellation).</summary>
        public int ConnectTimeoutMs = 10000;
        /// <summary>A connection must stay up this long before the failure count resets; closing sooner counts as a failure.</summary>
        public int StableConnectionMs = 30000;
        public int RequestTimeoutMs = 8000;
        /// <summary>The connection is closed after this long without a request.</summary>
        public int IdleCloseMs = 300000;
        public int MaxBackoffMs = 60000;
        /// <summary>Client-side frame budget per connection (server: 20/s sustained, bursts of 40, else close 4429).
        /// Kept below the server's limit; covers pings, auth, completions, chats and cancels.</summary>
        public double FramesPerSecond = 16;
        public int FrameBurst = 32;

        public RymiqRealtimeClient(RymiqAccountService account)
        {
            if (account == null) throw new ArgumentNullException("account");
            this.account = account;
            // Subscribed only while a connection is open (see SetOfflineSubscription), so idle clients hold no static handler.
            offlineHandler = delegate(bool offline) { if (offline) Disconnect(); };
        }

        /// <summary>Consecutive connection failures counted for the reconnect backoff (diagnostics / tests).</summary>
        public int FailureCount { get { lock (gate) return failures; } }
        /// <summary>When the next WebSocket connect may be attempted (UTC; DateTime.MinValue = now).</summary>
        public DateTime NextConnectAllowedUtc { get { lock (gate) return nextConnectAllowedUtc; } }

        private void SetOfflineSubscription(bool on)
        {
            lock (gate)
            {
                if (on == offlineSubscribed) return;
                offlineSubscribed = on;
                if (on) NetworkLedger.OfflineModeChanged += offlineHandler;
                else NetworkLedger.OfflineModeChanged -= offlineHandler;
            }
        }

        /// <summary>Route label of the last completion (server-provided).</summary>
        public string LastRouteLabel { get { lock (gate) return lastRouteLabel; } }
        /// <summary>"ws" or "https": how the last completion was served.</summary>
        public string LastTransport { get { lock (gate) return lastTransport; } }
        public bool IsConnected { get { lock (gate) return conn != null && !conn.Closed && conn.IsReady; } }
        /// <summary>Number of WebSocket connections opened so far (diagnostics / tests).</summary>
        public int ConnectionsOpened { get { return Thread.VolatileRead(ref connectionsOpened); } }
        private int connectionsOpened;

        private sealed class Connection
        {
            public ClientWebSocket Socket;
            public NetworkRequestScope Ledger;
            public CancellationTokenSource Cts = new CancellationTokenSource();
            public readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
            /// <summary>Early-first-line callbacks of streaming requests, by request id.</summary>
            public readonly ConcurrentDictionary<string, Action<string>> Partials = new ConcurrentDictionary<string, Action<string>>();
            public readonly ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, object>>> Pending =
                new ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, object>>>();
            public TaskCompletionSource<Dictionary<string, object>> Ready = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            public string Token;
            /// <summary>The token the server last confirmed with "ready".</summary>
            public string ReadyToken;
            public FrameBudget Budget;
            public string BaseUrl = "";
            public DateTime ConnectedUtc = DateTime.UtcNow;
            public bool StableNoted;
            public volatile bool Closed;
            public volatile bool IsReady;
            public int CloseCode;
            public DateTime ReauthAtUtc = DateTime.MaxValue;
            public DateTime LastRequestUtc = DateTime.UtcNow;
            public int Closing;
        }

        /// <summary>Token bucket (thread-safe through the connection's send lock).</summary>
        public sealed class FrameBudget
        {
            private readonly double ratePerMs;
            private readonly double capacity;
            private double tokens;
            private DateTime last;

            public FrameBudget(double perSecond, int burst)
            {
                ratePerMs = Math.Max(0.001, perSecond) / 1000.0;
                capacity = Math.Max(1, burst);
                tokens = capacity;
                last = DateTime.UtcNow;
            }

            private void Refill()
            {
                DateTime now = DateTime.UtcNow;
                double ms = (now - last).TotalMilliseconds;
                if (ms > 0) { tokens = Math.Min(capacity, tokens + ms * ratePerMs); last = now; }
            }

            /// <summary>Takes one frame now (true) or returns false without waiting.</summary>
            public bool TryTake()
            {
                Refill();
                if (tokens < 1) return false;
                tokens -= 1;
                return true;
            }

            /// <summary>Milliseconds until one frame is available (0 = now).</summary>
            public int WaitMs()
            {
                Refill();
                return tokens >= 1 ? 0 : (int)Math.Ceiling((1 - tokens) / ratePerMs);
            }
        }

        private sealed class RealtimeUnavailableException : Exception
        {
            public RealtimeUnavailableException(string message, Exception inner) : base(message, inner) { }
        }

        // ------------------------------------------------------------------ Public API

        /// <summary>
        /// The completion to insert ("" = no suggestion). WebSocket first, HTTPS fallback when the socket is unavailable.
        /// Throws <see cref="RymiqApiException"/> (quota / plan / signed out ...), <see cref="NetworkBlockedException"/> in
        /// Offline Mode, OperationCanceledException, or TimeoutException.
        /// </summary>
        public Task<string> CompleteAsync(RymiqCompletionRequest request, CancellationToken ct)
        {
            return CompleteAsync(request, null, ct);
        }

        /// <summary>
        /// As <see cref="CompleteAsync(RymiqCompletionRequest, CancellationToken)"/>; over the WebSocket with
        /// <paramref name="onPartial"/> set, asks the server to stream and calls it (receive thread) with the first line of a
        /// multi-line answer before the final completion arrives.
        /// </summary>
        public async Task<string> CompleteAsync(RymiqCompletionRequest request, Action<string> onPartial, CancellationToken ct)
        {
            if (request == null) throw new ArgumentNullException("request");
            if (!account.IsSignedIn) throw RymiqApiException.NotSignedIn();
            ct.ThrowIfCancellationRequested();
            if (UseWebSocket && !disposed)
            {
                try
                {
                    return await CompleteViaWebSocketAsync(request, onPartial, ct).ConfigureAwait(false);
                }
                catch (RealtimeUnavailableException)
                {
                    // fall through to HTTPS
                }
            }
            return await CompleteViaHttpsAsync(request, ct).ConfigureAwait(false);
        }

        /// <summary>POST /api/ide/v1/complete (refreshes the token once on 401 invalid_token / token_expired).</summary>
        public async Task<string> CompleteViaHttpsAsync(RymiqCompletionRequest request, CancellationToken ct)
        {
            if (request == null) throw new ArgumentNullException("request");
            byte[] body = Encoding.UTF8.GetBytes(RymiqJson.Serialize(request.ToBody()));
            RymiqAccessGrant grant = await account.GetAccessGrantAsync(false, ct).ConfigureAwait(false);
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                RymiqAccessGrant g = grant;
                string tok = g.Token;
                LedgerHttpResponse res = await Task.Run(delegate { return PostComplete(body, g); }).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (res.IsSuccess)
                {
                    Dictionary<string, object> d = RymiqJson.Parse(res.Body);
                    string route = RymiqJson.GetString(d, "route_label");
                    lock (gate) { lastTransport = "https"; if (!string.IsNullOrEmpty(route)) lastRouteLabel = route; }
                    if (!string.IsNullOrEmpty(route)) account.ReportRouteInfo(route, -1);
                    return RymiqJson.GetString(d, "completion");
                }
                RymiqApiException ex = RymiqAccountService.ErrorFrom(res, g.BaseUrl);
                if (ex.IsSessionEnded) { account.HandleSessionEnded(ex.Code, ex.Message); throw ex; }
                if (ex.IsTokenRejected && attempt == 0)
                {
                    account.InvalidateAccessToken(tok);
                    grant = await account.GetAccessGrantAsync(false, ct).ConfigureAwait(false);
                    continue;
                }
                throw ex;
            }
        }

        private LedgerHttpResponse PostComplete(byte[] body, RymiqAccessGrant grant)
        {
            account.EnsureGrantCurrent(grant); // the token only ever goes to its own server
            string token = grant.Token;
            LedgerHttpRequest r = new LedgerHttpRequest();
            r.Feature = RymiqEndpoints.NetworkFeature;
            r.Method = "POST";
            r.Url = grant.VendorBaseUrl + "/complete";
            r.Body = body;
            r.ContentType = "application/json";
            r.Accept = "application/json";
            r.UserAgent = RymiqEndpoints.ClientHeader;
            r.Headers["X-Rymiq-Client"] = RymiqEndpoints.ClientHeader;
            r.Headers["Authorization"] = "Bearer " + token;
            r.TimeoutMs = RequestTimeoutMs;
            r.AllowCrossHostRedirects = false;
            r.BlockedMessage = RymiqEndpoints.OfflineMessage;
            r.MaxResponseBytes = 1024 * 1024;
            LedgerHttpResponse res = LedgerHttp.Send(r);
            if (res.Status <= 0) throw RymiqApiException.Network(NetworkLedger.HostOf(r.Url), res.Error, null);
            return res;
        }

        /// <summary>Closes the WebSocket (it reconnects on the next request).</summary>
        public void Disconnect()
        {
            Connection c;
            lock (gate) { c = conn; conn = null; }
            if (c != null) CloseConnection(c, 1000, "Closed by client");
        }

        public void Dispose()
        {
            disposed = true;
            Disconnect();
            SetOfflineSubscription(false);
        }

        // ------------------------------------------------------------------ WebSocket

        /// <summary>Opens the realtime socket in the background if it is not open (the first suggestion then skips connect + auth).</summary>
        public void Prewarm()
        {
            if (!UseWebSocket || disposed || !account.IsSignedIn || NetworkLedger.OfflineMode) return;
            lock (gate)
            {
                if (conn != null && !conn.Closed && conn.IsReady) return;
                if (connectTask != null && !connectTask.IsCompleted) return;
                if (DateTime.UtcNow < nextConnectAllowedUtc) return;
            }
            Task t = Task.Run(async delegate
            {
                Connection c = await EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);
                c.LastRequestUtc = DateTime.UtcNow; // counts as use: the idle timer starts now
            });
            t.ContinueWith(delegate(Task x) { Exception ignored = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private async Task<string> CompleteViaWebSocketAsync(RymiqCompletionRequest request, Action<string> onPartial, CancellationToken ct)
        {
            Connection c = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            SemaphoreSlim slots;
            lock (gate)
            {
                if (inFlight == null) inFlight = new SemaphoreSlim(Math.Max(1, MaxInFlight), Math.Max(1, MaxInFlight));
                slots = inFlight;
            }
            await slots.WaitAsync(ct).ConfigureAwait(false);
            string id = "c" + Interlocked.Increment(ref idCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
            TaskCompletionSource<Dictionary<string, object>> tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            c.Pending[id] = tcs;
            if (onPartial != null) c.Partials[id] = onPartial;
            try
            {
                c.LastRequestUtc = DateTime.UtcNow;
                Dictionary<string, object> frame = new Dictionary<string, object>();
                frame["type"] = "complete";
                frame["id"] = id;
                Dictionary<string, object> body = request.ToBody();
                if (onPartial != null) body["stream"] = true;
                frame["body"] = body;
                try
                {
                    await SendFrameAsync(c, frame).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CloseConnection(c, 0, "Send failed");
                    throw new RealtimeUnavailableException("send failed", ex);
                }
                using (ct.Register(delegate { if (tcs.TrySetCanceled()) SendCancel(c, id); }))
                {
                    Task timeout = Task.Delay(Math.Max(100, RequestTimeoutMs));
                    Task done = await Task.WhenAny(tcs.Task, timeout).ConfigureAwait(false);
                    if (done != tcs.Task)
                    {
                        SendCancel(c, id);
                        throw new TimeoutException("Rymiq AI did not answer the completion request in time.");
                    }
                }
                Dictionary<string, object> reply;
                try
                {
                    reply = await tcs.Task.ConfigureAwait(false);
                }
                catch (RymiqApiException rex)
                {
                    if (rex.IsSessionEnded)
                    {
                        // Same as the HTTPS path: the session is over, drop the tokens and ask for a new sign-in.
                        account.HandleSessionEnded(rex.Code, rex.Message);
                        throw;
                    }
                    if (rex.IsTokenRejected)
                    {
                        // The socket's token was rejected: forget it, close this connection (it reconnects with a fresh
                        // token next time) and answer this request over HTTPS, which refreshes once and retries once.
                        account.InvalidateAccessToken(c.Token);
                        lock (gate) { if (conn == c) conn = null; }
                        CloseConnection(c, 1000, "Token rejected");
                        throw new RealtimeUnavailableException("token rejected", rex);
                    }
                    throw;
                }
                string route = RymiqJson.GetString(reply, "route_label");
                lock (gate) { lastTransport = "ws"; if (!string.IsNullOrEmpty(route)) lastRouteLabel = route; }
                if (!string.IsNullOrEmpty(route)) account.ReportRouteInfo(route, -1);
                return RymiqJson.GetString(reply, "completion");
            }
            catch (TaskCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                throw;
            }
            finally
            {
                TaskCompletionSource<Dictionary<string, object>> removed;
                c.Pending.TryRemove(id, out removed);
                Action<string> removedPartial;
                c.Partials.TryRemove(id, out removedPartial);
                slots.Release();
            }
        }

        private void SendCancel(Connection c, string id)
        {
            if (c.Closed) return;
            Dictionary<string, object> f = new Dictionary<string, object>();
            f["type"] = "cancel";
            f["id"] = id;
            // Optional frame: dropped when the frame budget is used up (the server's late answer is simply ignored).
            Task t = SendFrameAsync(c, f, true);
            t.ContinueWith(delegate(Task x) { Exception ignored = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private static string ToWebSocketUrl(string httpUrl)
        {
            if (httpUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + httpUrl.Substring(8);
            if (httpUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + httpUrl.Substring(7);
            return httpUrl;
        }

        private void NoteFailure(int closeCode)
        {
            lock (gate)
            {
                failures++;
                int delay = (int)Math.Min(MaxBackoffMs, 1000.0 * Math.Pow(2, Math.Min(10, failures - 1)));
                if (closeCode == 4403) delay = Math.Max(delay, 300000);
                nextConnectAllowedUtc = DateTime.UtcNow.AddMilliseconds(delay);
            }
        }

        /// <summary>
        /// The ready connection, connecting if needed. The connect itself is shared and runs on a client-owned timeout
        /// (<see cref="ConnectTimeoutMs"/>): <paramref name="ct"/> only stops THIS caller from waiting for it.
        /// </summary>
        private async Task<Connection> EnsureConnectedAsync(CancellationToken ct)
        {
            Task<Connection> t;
            lock (gate)
            {
                if (conn != null && !conn.Closed && conn.IsReady) return conn;
                if (connectTask == null || connectTask.IsCompleted)
                {
                    if (DateTime.UtcNow < nextConnectAllowedUtc)
                        throw new RealtimeUnavailableException("reconnect backoff", null);
                    connectTask = Task.Run(delegate { return ConnectCoreAsync(); });
                    connectTask.ContinueWith(delegate(Task<Connection> x) { Exception ignored = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }
                t = connectTask;
            }
            if (ct.CanBeCanceled)
            {
                TaskCompletionSource<bool> cancelled = new TaskCompletionSource<bool>();
                using (ct.Register(delegate { cancelled.TrySetResult(true); }))
                {
                    Task done = await Task.WhenAny(t, cancelled.Task).ConfigureAwait(false);
                    if (done != t) throw new OperationCanceledException(ct); // the connect keeps going for the next request
                }
            }
            return await t.ConfigureAwait(false);
        }

        private async Task<Connection> ConnectCoreAsync()
        {
            Connection c = null;
            using (CancellationTokenSource connectCts = new CancellationTokenSource(Math.Max(1000, ConnectTimeoutMs)))
            {
                CancellationToken own = connectCts.Token;
                RymiqAccessGrant grant;
                try
                {
                    grant = await account.GetAccessGrantAsync(false, own).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    NoteFailure(0);
                    throw new RealtimeUnavailableException("token refresh timed out", null);
                }
                string url = ToWebSocketUrl(grant.VendorBaseUrl + "/ws");
                c = new Connection();
                c.Token = grant.Token;
                c.BaseUrl = grant.BaseUrl;
                account.EnsureGrantCurrent(grant);
                // Offline Mode: NetworkBlockedException propagates (no HTTPS fallback either).
                c.Ledger = NetworkLedger.Begin(RealtimeFeature, "GET", url, RymiqEndpoints.OfflineMessage);
                c.Ledger.Note = "WebSocket";
                try
                {
                    c.Socket = new ClientWebSocket();
                    c.Socket.Options.SetRequestHeader("X-Rymiq-Client", RymiqEndpoints.ClientHeader);
                    await c.Socket.ConnectAsync(new Uri(url), own).ConfigureAwait(false);
                    Interlocked.Increment(ref connectionsOpened);
                    c.ConnectedUtc = DateTime.UtcNow;
                    Connection started = c;
                    Task receive = Task.Run(delegate { return ReceiveLoopAsync(started); });
                    Dictionary<string, object> auth = new Dictionary<string, object>();
                    auth["type"] = "auth";
                    auth["token"] = grant.Token;
                    await SendFrameAsync(c, auth).ConfigureAwait(false);
                    Task done = await Task.WhenAny(c.Ready.Task, Task.Delay(Math.Max(500, AuthTimeoutMs), own)).ConfigureAwait(false);
                    if (done != c.Ready.Task || c.Ready.Task.Status != TaskStatus.RanToCompletion)
                    {
                        int code = c.CloseCode;
                        if (code == 4401) account.InvalidateAccessToken(grant.Token);
                        throw new RealtimeUnavailableException("WebSocket authentication failed" + (code > 0 ? " (close " + code + ")" : ""), null);
                    }
                    c.IsReady = true;
                    lock (gate)
                    {
                        if (disposed) throw new RealtimeUnavailableException("client disposed", null);
                        conn = c;
                        // failures are NOT reset here: only after the connection stayed up StableConnectionMs.
                        nextConnectAllowedUtc = DateTime.MinValue;
                    }
                    SetOfflineSubscription(true);
                    if (NetworkLedger.OfflineMode) { Disconnect(); throw new RealtimeUnavailableException("Offline Mode", null); }
                    Connection maintained = c;
                    Task maintenance = Task.Run(delegate { return MaintenanceLoopAsync(maintained); });
                    return c;
                }
                catch (OperationCanceledException)
                {
                    CloseConnection(c, 0, "Connect timed out");
                    NoteFailure(0);
                    throw new RealtimeUnavailableException("connect timed out", null);
                }
                catch (RealtimeUnavailableException)
                {
                    int code = c.CloseCode;
                    CloseConnection(c, 0, "Unavailable");
                    NoteFailure(code);
                    throw;
                }
                catch (Exception ex)
                {
                    CloseConnection(c, 0, "Connect failed");
                    NoteFailure(0);
                    throw new RealtimeUnavailableException("connect failed: " + ex.Message, ex);
                }
            }
        }

        private Task SendFrameAsync(Connection c, Dictionary<string, object> frame)
        {
            return SendFrameAsync(c, frame, false);
        }

        /// <summary>Sends one frame within the connection's frame budget: waits for budget, or drops an optional frame.</summary>
        private async Task SendFrameAsync(Connection c, Dictionary<string, object> frame, bool optional)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(RymiqJson.Serialize(frame));
            await c.SendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (c.Closed) throw new IOException("WebSocket closed");
                if (c.Budget == null) c.Budget = new FrameBudget(FramesPerSecond, FrameBurst);
                while (!c.Budget.TryTake())
                {
                    if (optional) return;
                    await Task.Delay(Math.Max(1, Math.Min(c.Budget.WaitMs(), 2000)), c.Cts.Token).ConfigureAwait(false);
                    if (c.Closed) throw new IOException("WebSocket closed");
                }
                await c.Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, c.Cts.Token).ConfigureAwait(false);
                c.Ledger.AddSent(bytes.Length);
            }
            finally
            {
                c.SendLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(Connection c)
        {
            byte[] buf = new byte[16384];
            MemoryStream message = new MemoryStream();
            int closeCode = 0;
            try
            {
                while (!c.Closed)
                {
                    WebSocketReceiveResult r = await c.Socket.ReceiveAsync(new ArraySegment<byte>(buf), c.Cts.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        closeCode = r.CloseStatus.HasValue ? (int)r.CloseStatus.Value : 1000;
                        break;
                    }
                    c.Ledger.AddReceived(r.Count);
                    if (message.Length + r.Count > MaxFrameBytes) { closeCode = 1009; break; }
                    message.Write(buf, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    string text = Encoding.UTF8.GetString(message.ToArray());
                    message.SetLength(0);
                    HandleFrame(c, text);
                }
            }
            catch
            {
                // socket aborted / network failure
            }
            if (closeCode == 0)
            {
                try { if (c.Socket.CloseStatus.HasValue) closeCode = (int)c.Socket.CloseStatus.Value; } catch { }
            }
            bool closedByClient = c.Closed; // Disconnect / idle close / token rejected: not a failure
            c.CloseCode = closeCode;
            // 4401 = expired token, or a re-auth for another user (the shared session switched accounts): only a token the
            // server had accepted is treated as expired.
            if (closeCode == 4401 && (c.ReadyToken == null || c.ReadyToken == c.Token)) account.InvalidateAccessToken(c.Token);
            if (closeCode == 4403 && !closedByClient) CheckSessionAfterForbidden();
            if (!closedByClient && c.IsReady)
            {
                double upMs = (DateTime.UtcNow - c.ConnectedUtc).TotalMilliseconds;
                if (upMs >= StableConnectionMs) MarkStable(c);
                // Any unexpected close soon after connecting (1006, 1011, 4408, 4413, ...) backs off, as do the server's
                // "go away" codes at any time; otherwise every request would reconnect in a loop.
                if (upMs < StableConnectionMs || closeCode == 4403 || closeCode == 4429 || closeCode == 4500) NoteFailure(closeCode);
            }
            CloseConnection(c, closeCode, closeCode > 0 ? "Closed (" + closeCode + ")" : "Connection lost");
        }

        private void HandleFrame(Connection c, string text)
        {
            Dictionary<string, object> f = RymiqJson.Parse(text);
            if (f == null) return;
            string type = RymiqJson.GetString(f, "type");
            string id = RymiqJson.GetString(f, "id");
            if (type == "ready")
            {
                long expiresIn = RymiqJson.GetLong(f, "expires_in", 600);
                DateTime at = DateTime.UtcNow.AddSeconds(Math.Max(10, expiresIn - 45));
                DateTime tokenExp = account.GetAccessTokenExpiryUtc(c.Token);
                if (tokenExp != DateTime.MinValue && tokenExp.AddSeconds(-45) > at) at = tokenExp.AddSeconds(-45);
                c.ReauthAtUtc = at;
                c.ReadyToken = c.Token;
                c.Ready.TrySetResult(f);
                return;
            }
            if (type == "pong") return;
            TaskCompletionSource<Dictionary<string, object>> tcs;
            if (string.IsNullOrEmpty(id) || !c.Pending.TryGetValue(id, out tcs)) return;
            if (type == "completion_partial")
            {
                Action<string> partial;
                if (!tcs.Task.IsCompleted && c.Partials.TryRemove(id, out partial))
                {
                    string first = RymiqJson.GetString(f, "completion");
                    if (!string.IsNullOrEmpty(first)) { try { partial(first); } catch { } }
                }
                return;
            }
            if (type == "completion")
            {
                tcs.TrySetResult(f);
            }
            else if (type == "error")
            {
                Dictionary<string, object> err = RymiqJson.GetDict(f, "error") ?? new Dictionary<string, object>();
                string code = RymiqJson.GetString(err, "code");
                Dictionary<string, object> wrapped = new Dictionary<string, object>();
                wrapped["error"] = err;
                // Same parsing as HTTP errors (message, upgrade_url checked against the server, fallback_model, resets_at).
                RymiqApiException ex = RymiqApiException.FromHttp(StatusForCode(code), RymiqJson.Serialize(wrapped),
                    RymiqJson.GetString(err, "retry_after"), c.BaseUrl);
                tcs.TrySetException(ex);
            }
        }

        /// <summary>
        /// 4403 means "revoked or suspended". /me tells which: a revoked session answers 401 session_revoked there and
        /// <see cref="RymiqAccountService.RefreshMeAsync"/> then ends it exactly like the HTTPS path; a suspension keeps
        /// the session (the account panel shows it).
        /// </summary>
        private void CheckSessionAfterForbidden()
        {
            if (!account.IsSignedIn) return;
            Task t = Task.Run(delegate { return account.RefreshMeAsync(CancellationToken.None); });
            t.ContinueWith(delegate(Task x) { Exception ignored = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private void MarkStable(Connection c)
        {
            lock (gate)
            {
                if (c.StableNoted) return;
                c.StableNoted = true;
                failures = 0;
            }
        }

        /// <summary>HTTP status equivalent of a WebSocket error code (protocol §4).</summary>
        public static int StatusForCode(string code)
        {
            switch (code ?? "")
            {
                case "invalid_token":
                case "token_expired":
                case "session_revoked":
                case "session_expired": return 401;
                case "quota_exceeded": return 402;
                case "tier_not_in_plan":
                case "account_suspended": return 403;
                case "prompt_too_large": return 413;
                case "rate_limited":
                case "fair_use_limit":
                case "too_many_streams": return 429;
                case "upstream_error": return 502;
                case "internal":
                case "server_error": return 500;
                case "tier_disabled":
                case "gateway_disabled":
                case "not_configured": return 503;
                default: return 400;
            }
        }

        private async Task MaintenanceLoopAsync(Connection c)
        {
            try
            {
                while (!c.Closed)
                {
                    DateTime now = DateTime.UtcNow;
                    double untilReauth = (c.ReauthAtUtc - now).TotalMilliseconds;
                    double untilStable = c.StableNoted ? double.MaxValue : StableConnectionMs - (now - c.ConnectedUtc).TotalMilliseconds;
                    int wait = (int)Math.Max(50, Math.Min(PingIntervalMs, Math.Min(untilReauth, untilStable)));
                    await Task.Delay(wait, c.Cts.Token).ConfigureAwait(false);
                    if (c.Closed) break;
                    if (!c.StableNoted && (DateTime.UtcNow - c.ConnectedUtc).TotalMilliseconds >= StableConnectionMs) MarkStable(c);
                    if ((DateTime.UtcNow - c.LastRequestUtc).TotalMilliseconds > IdleCloseMs && c.Pending.IsEmpty)
                    {
                        lock (gate) { if (conn == c) conn = null; }
                        CloseConnection(c, 1000, "Idle");
                        break;
                    }
                    Dictionary<string, object> f = new Dictionary<string, object>();
                    f["type"] = "ping";
                    if (DateTime.UtcNow >= c.ReauthAtUtc)
                    {
                        // Re-auth only when the access token itself nears expiry: GetAccessGrantAsync refreshes inside the
                        // account's skew window, otherwise it returns the same token and we just wait until it gets close.
                        RymiqAccessGrant g = await account.GetAccessGrantAsync(false, CancellationToken.None).ConfigureAwait(false);
                        if (c.Closed) break;
                        if (!string.Equals(g.BaseUrl, c.BaseUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            CloseConnection(c, 1000, "Server changed");
                            break;
                        }
                        if (g.Token != c.Token)
                        {
                            c.Token = g.Token;
                            c.ReauthAtUtc = DateTime.MaxValue; // until the new "ready"
                            f["type"] = "auth";
                            f["token"] = g.Token;
                        }
                        else
                        {
                            DateTime exp = account.GetAccessTokenExpiryUtc(g.Token);
                            DateTime next = exp == DateTime.MinValue ? DateTime.UtcNow.AddSeconds(30) : exp.AddSeconds(-45);
                            c.ReauthAtUtc = next > DateTime.UtcNow.AddSeconds(5) ? next : DateTime.UtcNow.AddSeconds(5);
                        }
                    }
                    await SendFrameAsync(c, f).ConfigureAwait(false);
                }
            }
            catch
            {
                if (!c.Closed) CloseConnection(c, 0, "Maintenance failed");
            }
        }

        private void CloseConnection(Connection c, int code, string note)
        {
            if (c == null || Interlocked.Exchange(ref c.Closing, 1) == 1) return;
            c.Closed = true;
            bool noLive;
            lock (gate) { if (conn == c) conn = null; noLive = conn == null; }
            if (noLive) SetOfflineSubscription(false);
            RealtimeUnavailableException gone = new RealtimeUnavailableException("WebSocket closed" + (code > 0 ? " (" + code + ")" : ""), null);
            c.Ready.TrySetException(gone);
            foreach (KeyValuePair<string, TaskCompletionSource<Dictionary<string, object>>> kv in c.Pending)
                kv.Value.TrySetException(gone);
            ClientWebSocket s = c.Socket;
            if (s != null)
            {
                try
                {
                    if (s.State == WebSocketState.Open)
                    {
                        Task closing = s.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                        closing.ContinueWith(delegate(Task x) { Exception ignored = x.Exception; try { s.Dispose(); } catch { } });
                    }
                    else
                    {
                        s.Abort();
                        s.Dispose();
                    }
                }
                catch { }
            }
            try { c.Cts.Cancel(); } catch { }
            if (c.Ledger != null)
            {
                if (c.Socket != null && c.IsReady) c.Ledger.Complete(101, "WebSocket · " + note);
                else c.Ledger.Fail(new IOException(note));
            }
        }
    }
}
