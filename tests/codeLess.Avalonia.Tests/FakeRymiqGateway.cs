using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace codeLess.Avalonia.Tests
{
    /// <summary>One request seen by <see cref="FakeRymiqGateway"/>.</summary>
    internal sealed class RecordedRymiqRequest
    {
        public string Method = "";
        public string Path = "";
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Body = "";
        public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    /// <summary>
    /// In-process Rymiq AI gateway on 127.0.0.1 (protocol docs/RYMIQ_AI_PROTOCOL.md): auth start/poll/refresh/logout with
    /// PKCE verification, refresh rotation + reuse detection, /me, SSE chat, /v1/complete and the /v1/ws WebSocket.
    /// </summary>
    internal sealed class FakeRymiqGateway : IDisposable
    {
        private HttpListener listener;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly object gate = new object();
        private readonly JavaScriptSerializer ser = new JavaScriptSerializer();
        public int Port { get; private set; }

        // auth state
        private readonly Dictionary<string, (string challenge, int polls, bool consumed, string device)> authRequests = new();
        private readonly HashSet<string> validAccess = new();
        private string currentRefresh;
        private readonly HashSet<string> rotatedRefresh = new();
        private int tokenCounter;
        public bool SessionRevoked;

        // knobs
        public int PendingPollsBeforeApproval = 1;
        public string LoginUrlOverride;
        public bool DenySignIn;
        public int AccessExpiresIn = 900;
        public int RefreshDelayMs;
        public bool DisableWebSocket;
        public string CompletionText = "completion()";
        /// <summary>When set and the request asks to stream, a completion_partial frame with this text precedes the completion.</summary>
        public string PartialCompletionText;
        /// <summary>Delay between the partial and the final frame (ms).</summary>
        public int PartialToFinalDelayMs = 150;
        /// <summary>Body of the last WebSocket "complete" frame.</summary>
        public volatile Dictionary<string, object> LastCompleteBody;
        public Func<RecordedRymiqRequest, (int status, string body, string retryAfter)?> ChatErrorResponder;
        public bool RejectWebSocketAuth;
        /// <summary>Delay before the WebSocket handshake is accepted (slow connect).</summary>
        public int WebSocketAcceptDelayMs;
        /// <summary>When set, "complete" frames are answered with this error code instead of a completion.</summary>
        public string WsErrorCode;
        /// <summary>When set, /auth/refresh answers with this (status, body) instead of rotating.</summary>
        public Func<(int status, string body)?> RefreshResponder;
        /// <summary>When it returns JSON, the chat stream sends that as its first (error) chunk and ends.</summary>
        public Func<RecordedRymiqRequest, string> ChatSseErrorResponder;
        /// <summary>"complete" frames close the socket with 4403 (revoked or suspended: the server's per-frame re-check).</summary>
        public bool WsCloseForbidden;
        /// <summary>Times (UTC) at which WebSocket frames arrived, for frame-rate checks.</summary>
        public readonly ConcurrentQueue<DateTime> WsFrameTimes = new();
        private int sessionCounter;
        private string currentSessionId = "sess_0";

        // observations
        public readonly ConcurrentQueue<RecordedRymiqRequest> Requests = new();
        public int RefreshCalls;
        public int PollCalls;
        public int WebSocketConnections;
        public int WebSocketCompletes;
        public volatile bool LastChallengeVerified;
        public string LastDeviceName;
        public string LastIssuedAccess;

        public FakeRymiqGateway()
        {
            // A free port is probed, released, then bound by HttpListener; another test can take it in between on a
            // busy CI machine ("Address already in use"), so retry with a fresh port.
            for (int attempt = 0; ; attempt++)
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                Port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                var l = new HttpListener();
                l.Prefixes.Add("http://127.0.0.1:" + Port + "/");
                try { l.Start(); listener = l; break; }
                catch (HttpListenerException) when (attempt < 20) { try { l.Close(); } catch { } }
            }
            Task.Run(Loop);
        }

        public string BaseUrl => "http://127.0.0.1:" + Port;
        /// <summary>The fake "website" (loopback, so it passes the client's server-URL check for a loopback base).</summary>
        public string WebUrl => "http://localhost:" + Port;

        public IEnumerable<RecordedRymiqRequest> RequestsTo(string pathSuffix) => Requests.Where(r => r.Path.EndsWith(pathSuffix, StringComparison.Ordinal));

        /// <summary>Server-side expiry of every access token issued so far (the client still thinks they are valid).</summary>
        public void InvalidateAllAccessTokens() { lock (gate) validAccess.Clear(); }

        public void RevokeSession() { lock (gate) { SessionRevoked = true; validAccess.Clear(); } }

        private async Task Loop()
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { return; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private Dictionary<string, object> TokenResponse(bool newSession = false)
        {
            if (newSession) currentSessionId = "sess_" + Interlocked.Increment(ref sessionCounter);
            int n = Interlocked.Increment(ref tokenCounter);
            string at = "at_" + n + "_" + Guid.NewGuid().ToString("N");
            string rt = "rrt_" + n + "_" + Guid.NewGuid().ToString("N");
            lock (gate)
            {
                validAccess.Add(at);
                if (currentRefresh != null) rotatedRefresh.Add(currentRefresh);
                currentRefresh = rt;
                LastIssuedAccess = at;
            }
            return new Dictionary<string, object>
            {
                ["token_type"] = "Bearer", ["access_token"] = at, ["expires_in"] = AccessExpiresIn,
                ["refresh_token"] = rt, ["refresh_expires_in"] = 86400, ["session_id"] = currentSessionId,
                ["user"] = new Dictionary<string, object> { ["id"] = "u1", ["email"] = "dev@example.com", ["name"] = "Dev" }
            };
        }

        private bool Authorized(RecordedRymiqRequest r, out string token)
        {
            token = null;
            string h = r.Header("Authorization") ?? "";
            if (!h.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
            token = h.Substring(7);
            lock (gate) return validAccess.Contains(token);
        }

        // Neutral fake values only (no real plan names, prices or limits).
        public string MeJson(bool autocomplete = true) => new JavaScriptSerializer().Serialize(new Dictionary<string, object>
        {
            ["user"] = new Dictionary<string, object> { ["id"] = "u1", ["email"] = "dev@example.com", ["name"] = "Dev" },
            ["plan"] = new Dictionary<string, object> { ["id"] = "plan-a", ["label"] = "Plan A", ["period_start"] = "2026-12-01", ["period_end"] = "2026-12-31", ["status"] = "active" },
            ["usage"] = new Dictionary<string, object>
            {
                ["credits"] = new Dictionary<string, object> { ["used_micros"] = 1230000, ["included_micros"] = 9990000 },
                ["autocomplete"] = new Dictionary<string, object> { ["used"] = 1800, ["limit"] = null },
                ["economy"] = new Dictionary<string, object> { ["used"] = 120, ["limit"] = 200 },
                ["balanced"] = new Dictionary<string, object> { ["used"] = 40, ["billing"] = "credits" },
                ["high_thinking"] = new Dictionary<string, object> { ["used"] = 0, ["billing"] = "credits" },
            },
            ["models"] = new object[]
            {
                new Dictionary<string, object> { ["id"] = "economy", ["label"] = "Economy (srv)", ["description"] = "d1", ["available"] = true },
                new Dictionary<string, object> { ["id"] = "balanced", ["label"] = "Balanced (srv)", ["description"] = "d2", ["available"] = true },
                new Dictionary<string, object> { ["id"] = "high-thinking", ["label"] = "High Thinking (srv)", ["description"] = "d3", ["available"] = false },
            },
            ["features"] = new Dictionary<string, object> { ["autocomplete"] = autocomplete, ["premium_models"] = false },
            ["limits"] = new Dictionary<string, object> { ["max_input_tokens"] = 1234, ["requests_per_minute"] = 12, ["concurrent_streams"] = 2 },
            ["urls"] = new Dictionary<string, object> { ["billing"] = WebUrl + "/#ide", ["dashboard"] = "https://evil.example/" },
        });

        private async Task Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var rec = new RecordedRymiqRequest { Method = req.HttpMethod, Path = req.Url.AbsolutePath };
            foreach (string k in req.Headers.AllKeys) rec.Headers[k] = req.Headers[k];
            try
            {
                if (req.Url.AbsolutePath == "/api/ide/v1/ws")
                {
                    Requests.Enqueue(rec);
                    if (DisableWebSocket || !req.IsWebSocketRequest) { await Reply(ctx, 404, "{\"error\":{\"code\":\"not_found\"}}"); return; }
                    await HandleWebSocket(ctx);
                    return;
                }
                using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) rec.Body = await sr.ReadToEndAsync();
                Requests.Enqueue(rec);
                var body = string.IsNullOrEmpty(rec.Body) ? new Dictionary<string, object>() : (ser.DeserializeObject(rec.Body) as Dictionary<string, object> ?? new Dictionary<string, object>());
                string token;
                switch (rec.Path)
                {
                    case "/api/ide/auth/start":
                    {
                        string id = "req_" + Guid.NewGuid().ToString("N");
                        var client = body.TryGetValue("client", out var c) ? c as Dictionary<string, object> : null;
                        string device = client != null && client.TryGetValue("device_name", out var d) ? Convert.ToString(d) : "";
                        LastDeviceName = device;
                        lock (gate) authRequests[id] = (Convert.ToString(body["code_challenge"]), 0, false, device);
                        await ReplyJson(ctx, 200, new Dictionary<string, object>
                        {
                            ["request_id"] = id, ["user_code"] = "KQ7M-4HXT",
                            ["login_url"] = LoginUrlOverride ?? (WebUrl + "/ide-login?request=" + id),
                            ["poll_interval"] = 0, ["expires_in"] = 600
                        });
                        return;
                    }
                    case "/api/ide/auth/poll":
                    {
                        Interlocked.Increment(ref PollCalls);
                        string id = Convert.ToString(body["request_id"]);
                        string verifier = Convert.ToString(body["code_verifier"]);
                        (string challenge, int polls, bool consumed, string device) st;
                        lock (gate)
                        {
                            if (!authRequests.TryGetValue(id, out st)) { st = default; }
                        }
                        if (st.challenge == null) { await Reply(ctx, 410, "{\"status\":\"expired\"}"); return; }
                        if (st.consumed) { await Reply(ctx, 410, "{\"status\":\"expired\"}"); return; }
                        string expected = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                        if (expected != st.challenge) { await Reply(ctx, 400, "{\"status\":\"invalid_verifier\"}"); return; }
                        LastChallengeVerified = true;
                        if (DenySignIn) { await Reply(ctx, 403, "{\"status\":\"denied\"}"); return; }
                        if (st.polls < PendingPollsBeforeApproval)
                        {
                            lock (gate) authRequests[id] = (st.challenge, st.polls + 1, false, st.device);
                            await Reply(ctx, 202, "{\"status\":\"pending\"}");
                            return;
                        }
                        lock (gate) authRequests[id] = (st.challenge, st.polls, true, st.device);
                        lock (gate) { SessionRevoked = false; }
                        await ReplyJson(ctx, 200, TokenResponse(newSession: true));
                        return;
                    }
                    case "/api/ide/auth/refresh":
                    {
                        Interlocked.Increment(ref RefreshCalls);
                        if (RefreshDelayMs > 0) await Task.Delay(RefreshDelayMs);
                        var forced = RefreshResponder?.Invoke();
                        if (forced.HasValue) { await Reply(ctx, forced.Value.status, forced.Value.body, forced.Value.body.StartsWith("{") ? "application/json" : "text/html"); return; }
                        string rt = body.TryGetValue("refresh_token", out var r) ? Convert.ToString(r) : "";
                        bool reuse, ok;
                        lock (gate)
                        {
                            reuse = rotatedRefresh.Contains(rt);
                            if (reuse) { SessionRevoked = true; validAccess.Clear(); }
                            ok = !SessionRevoked && rt == currentRefresh;
                        }
                        if (!ok) { await Reply(ctx, 401, "{\"error\":{\"code\":\"session_revoked\",\"message\":\"Session revoked.\"}}"); return; }
                        await ReplyJson(ctx, 200, TokenResponse());
                        return;
                    }
                    case "/api/ide/auth/logout":
                        if (!Authorized(rec, out token)) { await Reply(ctx, 401, "{\"error\":{\"code\":\"invalid_token\"}}"); return; }
                        RevokeSession();
                        await Reply(ctx, 200, "{\"ok\":true}");
                        return;
                    case "/api/ide/me":
                        if (!Authorized(rec, out token)) { await Reply(ctx, 401, SessionRevoked ? "{\"error\":{\"code\":\"session_revoked\"}}" : "{\"error\":{\"code\":\"token_expired\"}}"); return; }
                        await Reply(ctx, 200, MeJson());
                        return;
                    case "/api/ide/v1/complete":
                        if (!Authorized(rec, out token)) { await Reply(ctx, 401, "{\"error\":{\"code\":\"token_expired\"}}"); return; }
                        await ReplyJson(ctx, 200, new Dictionary<string, object> { ["completion"] = CompletionText, ["route_label"] = "Https Route" });
                        return;
                    case "/api/ide/v1/chat/completions":
                    {
                        if (!Authorized(rec, out token)) { await Reply(ctx, 401, SessionRevoked ? "{\"error\":{\"code\":\"session_revoked\"}}" : "{\"error\":{\"code\":\"invalid_token\",\"message\":\"expired\"}}"); return; }
                        var err = ChatErrorResponder?.Invoke(rec);
                        if (err.HasValue)
                        {
                            if (!string.IsNullOrEmpty(err.Value.retryAfter)) ctx.Response.AddHeader("Retry-After", err.Value.retryAfter);
                            await Reply(ctx, err.Value.status, err.Value.body);
                            return;
                        }
                        string sseErr = ChatSseErrorResponder?.Invoke(rec);
                        if (!string.IsNullOrEmpty(sseErr)) { await Reply(ctx, 200, "data: " + sseErr + "\n\ndata: [DONE]\n\n", "text/event-stream"); return; }
                        string model = body.TryGetValue("model", out var m) ? Convert.ToString(m) : "";
                        var sb = new StringBuilder();
                        foreach (var piece in new[] { "Hello ", "from " + model })
                            sb.Append("data: ").Append(ser.Serialize(new Dictionary<string, object> { ["object"] = "chat.completion.chunk", ["model"] = model, ["choices"] = new object[] { new Dictionary<string, object> { ["index"] = 0, ["delta"] = new Dictionary<string, object> { ["content"] = piece }, ["finish_reason"] = null } } })).Append("\n\n");
                        sb.Append("data: ").Append(ser.Serialize(new Dictionary<string, object>
                        {
                            ["choices"] = new object[] { new Dictionary<string, object> { ["index"] = 0, ["delta"] = new Dictionary<string, object>(), ["finish_reason"] = "stop" } },
                            ["rymiq"] = new Dictionary<string, object> { ["route"] = "x", ["route_label"] = "Test Route", ["credits_used_micros"] = 10, ["credits_remaining_micros"] = 999 }
                        })).Append("\n\n");
                        sb.Append("data: [DONE]\n\n");
                        await Reply(ctx, 200, sb.ToString(), "text/event-stream");
                        return;
                    }
                }
                await Reply(ctx, 404, "{\"error\":{\"code\":\"not_found\"}}");
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { }
            }
        }

        private async Task HandleWebSocket(HttpListenerContext ctx)
        {
            Interlocked.Increment(ref WebSocketConnections);
            if (WebSocketAcceptDelayMs > 0) await Task.Delay(WebSocketAcceptDelayMs);
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            var ws = wsCtx.WebSocket;
            var buf = new byte[65536];
            var sendLock = new SemaphoreSlim(1, 1);
            async Task Send(object o)
            {
                byte[] b = Encoding.UTF8.GetBytes(ser.Serialize(o));
                await sendLock.WaitAsync();
                try { await ws.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, CancellationToken.None); }
                finally { sendLock.Release(); }
            }
            bool authed = false;
            try
            {
                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); return; }
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);
                    WsFrameTimes.Enqueue(DateTime.UtcNow);
                    var f = ser.DeserializeObject(Encoding.UTF8.GetString(ms.ToArray())) as Dictionary<string, object>;
                    string type = f != null && f.TryGetValue("type", out var t) ? Convert.ToString(t) : "";
                    if (type == "auth")
                    {
                        string tok = Convert.ToString(f["token"]);
                        bool ok;
                        lock (gate) ok = validAccess.Contains(tok) && !RejectWebSocketAuth;
                        if (!ok) { await ws.CloseAsync((WebSocketCloseStatus)4401, "auth failed", CancellationToken.None); return; }
                        authed = true;
                        await Send(new Dictionary<string, object> { ["type"] = "ready", ["session_id"] = "sess_1", ["expires_in"] = 890 });
                    }
                    else if (!authed)
                    {
                        await ws.CloseAsync((WebSocketCloseStatus)4401, "auth required", CancellationToken.None);
                        return;
                    }
                    else if (type == "ping") await Send(new Dictionary<string, object> { ["type"] = "pong" });
                    else if (type == "complete")
                    {
                        Interlocked.Increment(ref WebSocketCompletes);
                        if (WsCloseForbidden) { await ws.CloseAsync((WebSocketCloseStatus)4403, "revoked", CancellationToken.None); return; }
                        string id = Convert.ToString(f["id"]);
                        var b = f["body"] as Dictionary<string, object>;
                        string prefix = b != null ? Convert.ToString(b["prefix"]) : "";
                        string errCode = WsErrorCode;
                        LastCompleteBody = b;
                        bool stream = b != null && b.TryGetValue("stream", out var sv) && sv is bool sb && sb;
                        string partialText = PartialCompletionText;
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(5);
                            if (stream && !string.IsNullOrEmpty(partialText) && string.IsNullOrEmpty(errCode))
                            {
                                await Send(new Dictionary<string, object> { ["type"] = "completion_partial", ["id"] = id, ["completion"] = partialText });
                                await Task.Delay(PartialToFinalDelayMs);
                            }
                            if (!string.IsNullOrEmpty(errCode))
                                await Send(new Dictionary<string, object> { ["type"] = "error", ["id"] = id, ["error"] = new Dictionary<string, object> { ["code"] = errCode, ["message"] = "ws " + errCode } });
                            else
                                await Send(new Dictionary<string, object> { ["type"] = "completion", ["id"] = id, ["completion"] = CompletionText, ["route_label"] = "Ws Route" });
                        });
                    }
                }
            }
            catch { }
            finally { try { ws.Dispose(); } catch { } }
        }

        private Task ReplyJson(HttpListenerContext ctx, int status, object o) => Reply(ctx, status, ser.Serialize(o));

        private static async Task Reply(HttpListenerContext ctx, int status, string body, string contentType = "application/json")
        {
            byte[] b = Encoding.UTF8.GetBytes(body ?? "");
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = b.Length;
            await ctx.Response.OutputStream.WriteAsync(b, 0, b.Length);
            ctx.Response.Close();
        }

        public void Dispose()
        {
            cts.Cancel();
            try { listener.Stop(); listener.Close(); } catch { }
        }
    }

    internal static class RymiqTestUtil
    {
        public static string NewTempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "codeless-rymiq-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        public static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        public static codeLess.Studio.RymiqAccountService NewAccount(FakeRymiqGateway gw, string dir)
        {
            var a = new codeLess.Studio.RymiqAccountService(gw.BaseUrl, codeLess.Studio.SecureTokenStore.CreateFileStore(dir));
            a.BrowserOpener = _ => { };
            a.MinPollIntervalMs = 5;
            return a;
        }

        public static async Task<codeLess.Studio.RymiqAccountService> SignedInAccount(FakeRymiqGateway gw, string dir)
        {
            var a = NewAccount(gw, dir);
            gw.PendingPollsBeforeApproval = 0;
            await a.BeginSignInAsync("Test Device", CancellationToken.None);
            return a;
        }
    }
}
