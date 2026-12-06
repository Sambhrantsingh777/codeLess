using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// Rymiq AI client hardening: shared-session refresh across processes, stale refreshes, refresh error classification,
    /// realtime connect / error frames, server URL trust, base URL bound to the token, secret store permissions.
    /// File secret store in temp dirs only (never the real keychain or settings).
    /// </summary>
    public class RymiqHardeningTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        private static async Task<bool> WaitUntil(Func<bool> cond, int ms = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; await Task.Delay(20); }
            return cond();
        }

        private static RymiqCompletionRequest Req(string prefix) =>
            new RymiqCompletionRequest { Prefix = prefix, Suffix = "", Language = "python", Path = "a.py" };

        // ------------------------------------------------------------------ 1. cross-process refresh

        [Fact]
        public async Task SecondProcess_AdoptsValidStoredAccessToken_WithoutRefreshing()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var b = RymiqTestUtil.NewAccount(gw, dir); // "another process": same store, own memory
            Assert.True(b.TryRestoreSession());
            string bOld = await b.GetAccessTokenAsync(false, CancellationToken.None); // restored from the store
            await a.GetAccessTokenAsync(true, CancellationToken.None);               // A rotates; store updated
            int refreshes = gw.RefreshCalls;

            b.InvalidateAccessToken(bOld); // B's token got a 401
            string adopted = await b.GetAccessTokenAsync(false, CancellationToken.None);

            Assert.Equal(refreshes, gw.RefreshCalls); // no second refresh
            Assert.Equal(gw.LastIssuedAccess, adopted);
            Assert.False(gw.SessionRevoked);
        }

        [Fact]
        public async Task SecondProcess_RefreshesWithTheRotatedStoredToken_NeverTheStaleOne()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var b = RymiqTestUtil.NewAccount(gw, dir);
            Assert.True(b.TryRestoreSession());
            await a.GetAccessTokenAsync(true, CancellationToken.None); // rotates: B's in-memory refresh token is now dead

            DateTime later = DateTime.UtcNow.AddHours(2);
            b.UtcNow = () => later; // every token B can see is expired: B must refresh
            string tok = await b.GetAccessTokenAsync(false, CancellationToken.None);

            Assert.False(gw.SessionRevoked); // presenting the rotated token would have revoked the session
            Assert.Equal(gw.LastIssuedAccess, tok);
            Assert.True(b.IsSignedIn);
            // A was rotated past as well; it adopts B's token from the store on its next refresh
            a.UtcNow = () => later;
            await a.GetAccessTokenAsync(false, CancellationToken.None);
            Assert.False(gw.SessionRevoked);
            Assert.True(a.IsSignedIn);
        }

        [Fact]
        public async Task ConcurrentRefreshes_FromTwoProcesses_DoNotRevokeTheSession()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var b = RymiqTestUtil.NewAccount(gw, dir);
            Assert.True(b.TryRestoreSession());
            DateTime later = DateTime.UtcNow.AddHours(2);
            a.UtcNow = () => later;
            b.UtcNow = () => later;
            gw.RefreshDelayMs = 150;

            var tasks = new List<Task<string>>();
            for (int i = 0; i < 4; i++)
            {
                tasks.Add(Task.Run(() => a.GetAccessTokenAsync(false, CancellationToken.None)));
                tasks.Add(Task.Run(() => b.GetAccessTokenAsync(false, CancellationToken.None)));
            }
            await Task.WhenAll(tasks);

            Assert.False(gw.SessionRevoked);
            Assert.True(a.IsSignedIn && b.IsSignedIn);
            Assert.InRange(gw.RefreshCalls, 1, 2); // serialized: one per process at most, never a reuse
        }

        // ------------------------------------------------------------------ 7. stale refresh vs newer session

        [Fact]
        public async Task StaleRefresh_AfterSignOutAndNewSignIn_DoesNotOverwriteOrDeleteTheNewSession()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            gw.RefreshResponder = () =>
            {
                gw.RefreshResponder = null; // one-shot
                entered.TrySetResult(true);
                release.Wait(10000);
                return (200, "{\"access_token\":\"at_stale\",\"refresh_token\":\"rrt_stale\",\"expires_in\":900,\"session_id\":\"sess_old\"}");
            };
            var refresh = Task.Run(() => a.GetAccessTokenAsync(true, CancellationToken.None));
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, Task.Delay(5000)));

            await a.SignOutAsync(CancellationToken.None);
            await a.BeginSignInAsync("again", CancellationToken.None); // new session S2 stored
            string s2 = a.TokenStore.Get(RymiqAccountService.SessionKey);
            Assert.Contains("rrt_", s2);

            release.Set();
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => refresh);
            Assert.Equal("not_signed_in", ex.Code);
            string stored = a.TokenStore.Get(RymiqAccountService.SessionKey);
            Assert.Equal(s2, stored);                 // neither overwritten nor deleted
            Assert.DoesNotContain("rrt_stale", stored);
            Assert.True(a.IsSignedIn);
            Assert.NotEqual("at_stale", await a.GetAccessTokenAsync(false, CancellationToken.None));
        }

        [Fact]
        public async Task SessionEnd_DoesNotDeleteAStoredSessionOfANewerSignIn()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var b = RymiqTestUtil.NewAccount(gw, dir);
            Assert.True(b.TryRestoreSession());
            await a.SignOutAsync(CancellationToken.None);               // revokes S1 on the server
            await a.BeginSignInAsync("again", CancellationToken.None);  // S2 in the shared store
            string s2 = a.TokenStore.Get(RymiqAccountService.SessionKey);

            b.HandleSessionEnded("session_revoked", null); // B learns S1 was revoked
            Assert.False(b.IsSignedIn);
            Assert.Equal(s2, a.TokenStore.Get(RymiqAccountService.SessionKey)); // S2 untouched
        }

        // ------------------------------------------------------------------ 8. refresh error classification

        [Theory]
        [InlineData(401, "<html><body>Hotel Wi-Fi login</body></html>")]
        [InlineData(401, "{\"error\":{\"code\":\"something_new\",\"message\":\"?\"}}")]
        [InlineData(401, "")]
        [InlineData(403, "Forbidden by proxy")]
        public async Task Refresh_UnrecognizedFailure_KeepsSession_AndReportsCantReach(int status, string body)
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            gw.RefreshResponder = () => (status, body);
            bool signedOut = false;
            a.SignedOut += (s, e) => signedOut = true;
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => a.GetAccessTokenAsync(true, CancellationToken.None));
            Assert.Equal("network_error", ex.Code);
            Assert.Contains("reach Rymiq AI", ex.Message);
            Assert.True(a.IsSignedIn);
            Assert.False(signedOut);
            Assert.Contains("rrt_", a.TokenStore.Get(RymiqAccountService.SessionKey));

            gw.RefreshResponder = null; // the network is back: the kept session still refreshes
            string fresh = await a.GetAccessTokenAsync(true, CancellationToken.None);
            Assert.Equal(gw.LastIssuedAccess, fresh);
        }

        [Theory]
        [InlineData(401, "{\"error\":{\"code\":\"session_expired\"}}", "session_expired")]
        [InlineData(401, "{\"error\":{\"code\":\"invalid_token\"}}", "session_expired")]
        [InlineData(400, "{\"error\":\"invalid_grant\"}", "session_expired")]
        [InlineData(401, "{\"error\":{\"code\":\"session_revoked\"}}", "session_revoked")]
        public async Task Refresh_DefinitiveJsonCodes_EndTheSession(int status, string body, string reason)
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            gw.RefreshResponder = () => (status, body);
            RymiqSignedOutEventArgs ended = null;
            a.SignedOut += (s, e) => ended = e;
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => a.GetAccessTokenAsync(true, CancellationToken.None));
            Assert.True(ex.IsSessionEnded);
            Assert.Equal(reason, ex.Code);
            Assert.False(a.IsSignedIn);
            Assert.NotNull(ended);
            Assert.Equal(reason, ended.Reason);
            Assert.Null(a.TokenStore.Get(RymiqAccountService.SessionKey));
        }

        // ------------------------------------------------------------------ 2. connect not tied to the request

        [Fact]
        public async Task CancelledRequest_DoesNotAbortTheSharedConnect()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = a.Realtime;
            gw.WebSocketAcceptDelayMs = 400;
            using (var cts = new CancellationTokenSource(60))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rt.CompleteAsync(Req("x"), cts.Token));

            Assert.True(await WaitUntil(() => rt.IsConnected), "the connect should finish in the background");
            Assert.Equal(0, rt.FailureCount);
            gw.WebSocketAcceptDelayMs = 0;
            Assert.Equal("completion()", await rt.CompleteAsync(Req("y"), CancellationToken.None));
            Assert.Equal("ws", rt.LastTransport);
            Assert.Equal(1, gw.WebSocketConnections);
            Assert.Equal(1, rt.ConnectionsOpened);
            rt.Disconnect();
        }

        // ------------------------------------------------------------------ 9. realtime error frames

        [Fact]
        public async Task WsErrorFrame_SessionRevoked_SignsOutLikeHttps()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            gw.WsErrorCode = "session_revoked";
            RymiqSignedOutEventArgs ended = null;
            a.SignedOut += (s, e) => ended = e;
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => a.Realtime.CompleteAsync(Req("x"), CancellationToken.None));
            Assert.True(ex.IsSessionEnded);
            Assert.False(a.IsSignedIn);
            Assert.NotNull(ended);
            Assert.Equal("session_revoked", ended.Reason);
            Assert.Null(a.TokenStore.Get(RymiqAccountService.SessionKey));
        }

        [Fact]
        public async Task WsErrorFrame_TokenExpired_RefreshesOnce_AndAnswersOverHttps()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = a.Realtime;
            gw.WsErrorCode = "token_expired";
            int refreshes = gw.RefreshCalls;
            gw.CompletionText = "via https";
            Assert.Equal("via https", await rt.CompleteAsync(Req("x"), CancellationToken.None));
            Assert.Equal("https", rt.LastTransport);
            Assert.Equal(refreshes + 1, gw.RefreshCalls);
            Assert.Equal("Bearer " + gw.LastIssuedAccess, gw.RequestsTo("/v1/complete").Single().Header("Authorization"));
            Assert.True(a.IsSignedIn);
            Assert.Equal(0, rt.FailureCount); // closed by the client: no reconnect backoff

            gw.WsErrorCode = null; // the next request reconnects with the fresh token
            gw.CompletionText = "via ws";
            Assert.Equal("via ws", await rt.CompleteAsync(Req("y"), CancellationToken.None));
            Assert.Equal("ws", rt.LastTransport);
            rt.Disconnect();
        }

        // ------------------------------------------------------------------ 12. token bound to its server

        [Fact]
        public async Task Grant_CapturesTheTokensServer_AndIsRejectedAfterTheServerChanged()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var g = await a.GetAccessGrantAsync(false, CancellationToken.None);
            Assert.Equal(gw.BaseUrl, g.BaseUrl);
            Assert.Equal(gw.LastIssuedAccess, g.Token);
            Assert.Equal(gw.BaseUrl + "/api/ide/v1", g.VendorBaseUrl);
            a.EnsureGrantCurrent(g); // still fine

            using var gw2 = new FakeRymiqGateway { PendingPollsBeforeApproval = 0 };
            a.BaseUrl = gw2.BaseUrl;
            Assert.Throws<RymiqApiException>(() => a.EnsureGrantCurrent(g)); // signed out of the old server
            await a.BeginSignInAsync("other", CancellationToken.None);
            var ex = Assert.Throws<RymiqApiException>(() => a.EnsureGrantCurrent(g));
            Assert.Equal("server_changed", ex.Code);
            Assert.Equal("completion()", await a.Realtime.CompleteViaHttpsAsync(Req("x"), CancellationToken.None));
            Assert.All(gw2.Requests, r => Assert.NotEqual("Bearer " + g.Token, r.Header("Authorization")));
        }

        // ------------------------------------------------------------------ 11. server-supplied URLs

        [Fact]
        public void ServerUrls_MustPointBackToTheConfiguredSite()
        {
            const string prod = "https://rymiqai.savatarr.com";
            Assert.True(RymiqEndpoints.IsTrustedServerUrl("https://rymiqai.savatarr.com/ide-login?request=1", prod));
            Assert.True(RymiqEndpoints.IsTrustedServerUrl("https://savatarr.com/#ide", prod));
            Assert.True(RymiqEndpoints.IsTrustedServerUrl("https://billing.savatarr.com/portal", prod));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("http://rymiqai.savatarr.com/ide-login", prod));   // not https
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("https://evil.example/ide-login", prod));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("https://savatarr.com.evil.example/", prod));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("https://notsavatarr.com/", prod));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("https://savatarr.com@evil.example/", prod));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("http://localhost:3000/", prod));                  // loopback only for a loopback base
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("javascript:alert(1)", prod));
            // The default server is the API host; its sign-in and billing pages live on the web app's host.
            Assert.Equal("https://backend-savabot.savatarr.com", RymiqEndpoints.DefaultBaseUrl);
            Assert.True(RymiqEndpoints.IsTrustedServerUrl("https://rymiqai.savatarr.com/ide-login?request=1", RymiqEndpoints.DefaultBaseUrl));
            Assert.True(RymiqEndpoints.IsTrustedServerUrl("https://rymiqai.savatarr.com/#ide", RymiqEndpoints.DefaultBaseUrl));
            Assert.True(RymiqEndpoints.IsTrustedServerUrl("http://localhost:3001/ide-login", "http://127.0.0.1:5050"));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("https://evil.example/", "http://127.0.0.1:5050"));
            Assert.False(RymiqEndpoints.IsTrustedServerUrl("https://example.org/", "https://example.com"));

            var me = RymiqAccountService.ParseMe("{\"urls\":{\"billing\":\"https://savatarr.com/#ide\",\"dashboard\":\"https://evil.example/\"}}", DateTime.UtcNow, prod);
            Assert.Equal("https://savatarr.com/#ide", me.BillingUrl);
            Assert.Equal("", me.DashboardUrl);
            var err = RymiqApiException.FromHttp(402, "{\"error\":{\"code\":\"quota_exceeded\",\"upgrade_url\":\"https://evil.example/pay\"}}", null, prod);
            Assert.Equal("", err.UpgradeUrl);
        }

        // ------------------------------------------------------------------ 14. misc

        [Fact]
        public void ErrorCodes_FairUseIsNotRetried_UnknownCodesShowServerText()
        {
            var fair = RymiqApiException.FromHttp(429, "{\"error\":{\"code\":\"fair_use_limit\",\"message\":\"Daily fair-use limit reached for this tier.\"}}", "60");
            Assert.False(fair.IsRetryable);
            Assert.Contains("Daily fair-use limit reached for this tier.", fair.Message);
            Assert.True(RymiqApiException.FromHttp(429, "{\"error\":{\"code\":\"rate_limited\"}}", "2").IsRetryable);
            var unknown = RymiqApiException.FromHttp(403, "{\"error\":{\"code\":\"brand_new_code\",\"message\":\"Exactly what the server said.\"}}", null);
            Assert.Contains("Exactly what the server said.", unknown.Message);
            Assert.False(RymiqAccountView.CanSwitchToEconomy(RymiqApiException.FromHttp(503, "{\"error\":{\"code\":\"tier_disabled\"}}", null), RymiqModels.Balanced));
            Assert.False(RymiqAccountView.CanSwitchToEconomy(RymiqApiException.FromHttp(403, "{\"error\":{\"code\":\"tier_not_in_plan\"}}", null), RymiqModels.Balanced));
        }

        [Fact]
        public void TextWindows_NeverSplitSurrogatePairs()
        {
            string emoji = "\U0001F600"; // 2 UTF-16 units
            var r = new RymiqCompletionRequest { Prefix = emoji + new string('p', RymiqCompletionRequest.MaxPrefixChars - 1), Suffix = new string('s', RymiqCompletionRequest.MaxSuffixChars - 1) + emoji };
            var body = r.ToBody();
            string p = (string)body["prefix"], s = (string)body["suffix"];
            Assert.False(char.IsLowSurrogate(p[0]));
            Assert.False(char.IsHighSurrogate(s[s.Length - 1]));
            Assert.Equal("ab", RymiqText.SafeHead("ab" + emoji, 3));
            Assert.Equal("b", RymiqText.SafeTail(emoji + "b", 2));

            var buf = new EditorTabBuffer { FilePath = "/w/a.txt", FileName = "a.txt" };
            buf.Lines = new List<string> { emoji + "xyz" + emoji + "ta" + emoji };
            var ctx = InlineCompletionService.BuildContext(buf, 0, 7, null, 6, 3); // both cuts land inside an emoji
            Assert.Equal("xyz" + emoji, ctx.Prefix);
            Assert.Equal("ta", ctx.Suffix);
            Assert.False(ctx.Prefix.Length > 0 && char.IsLowSurrogate(ctx.Prefix[0]));
            Assert.False(ctx.Suffix.Length > 0 && char.IsHighSurrogate(ctx.Suffix[ctx.Suffix.Length - 1]));
        }

        [Fact]
        public void Settings_RymiqBaseUrlDefaultIsEmpty_AndHarnessIsNeutral()
        {
            var s = new IdePersistentSettings();
            Assert.Equal("", s.RymiqBaseUrl);
            Assert.Equal("", s.InlineCompletionExcludePatterns);
            var v = LlmHarnessAndAgentEngine.CreateRymiqVendor(s);
            Assert.Equal(RymiqEndpoints.DefaultBaseUrl + "/api/ide/v1", v.BaseUrl);
            Assert.Equal(LlmHarnessAndAgentEngine.ManagedNeutralHarnessId, v.DefaultHarnessId);
        }
    }

    /// <summary>Server contract additions: fair_use_limit resets / fallback, internal + invalid_request, frame budget, 4403, /me extras.</summary>
    public class RymiqContractTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        private static async Task<bool> WaitUntil(Func<bool> cond, int ms = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; await Task.Delay(20); }
            return cond();
        }

        private static RymiqCompletionRequest Req(string prefix) =>
            new RymiqCompletionRequest { Prefix = prefix, Suffix = "", Language = "python", Path = "a.py" };

        private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

        private static string FairUseBody(DateTime resetsUtc, string fallback) =>
            "{\"error\":{\"code\":\"fair_use_limit\",\"message\":\"Daily fair-use limit reached for this tier.\",\"resets_at\":\"" + Iso(resetsUtc) + "\"" +
            (fallback == null ? "" : ",\"fallback_model\":\"" + fallback + "\"") + "}}";

        [Fact]
        public async Task FairUse_ShowsResetTime_OffersServerTierSwitch_AndIsNeverRetried()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            await a.RefreshMeAsync(CancellationToken.None);
            DateTime resets = DateTime.UtcNow.AddHours(3);
            var ex = RymiqApiException.FromHttp(429, FairUseBody(resets, "balanced"), "10800");
            Assert.True(ex.IsFairUseLimit);
            Assert.False(ex.IsRetryable);
            Assert.NotNull(ex.ResetsAtUtc);
            Assert.True(Math.Abs((ex.ResetsAtUtc.Value - resets).TotalSeconds) < 2);
            Assert.Contains("Daily fair-use limit reached for this tier.", ex.Message);
            Assert.Contains("resets at " + RymiqApiException.FormatLocalTime(ex.ResetsAtUtc.Value), ex.Message);
            Assert.Equal(RymiqModels.Balanced, RymiqAccountView.FallbackTier(ex, RymiqModels.HighThinking));
            Assert.Null(RymiqAccountView.FallbackTier(ex, RymiqModels.Balanced));
            Assert.Equal("Switch to Balanced (srv)", RymiqAccountView.SwitchActionLabel(ex, RymiqModels.HighThinking, a)); // label from /me
            Assert.Null(RymiqAccountView.SwitchActionLabel(RymiqApiException.FromHttp(429, FairUseBody(resets, null), null), RymiqModels.Balanced, a));
            Assert.Contains("paused until " + RymiqApiException.FormatLocalTime(ex.ResetsAtUtc.Value), RymiqAccountView.InlineFailureStatus(ex));
            Assert.Equal(429, RymiqRealtimeClient.StatusForCode("fair_use_limit"));
        }

        [Fact]
        public async Task FairUse_PausesInlineSuggestionsUntilTheReset()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            DateTime resets = DateTime.UtcNow.AddHours(2);
            int calls = 0;
            svc.ProviderOverride = (c, v, ct) => { Interlocked.Increment(ref calls); throw RymiqApiException.FromHttp(429, FairUseBody(resets, null), "7200"); };
            var failed = new TaskCompletionSource<Exception>();
            svc.RequestFailed += e => failed.TrySetResult(e);
            svc.RequestCompletion(Buf("abc ", 4), r => { });
            Assert.Same(failed.Task, await Task.WhenAny(failed.Task, Task.Delay(5000)));
            svc.RequestCompletion(Buf("abcd ", 5), r => { });
            svc.RequestCompletion(Buf("abcde ", 6), r => { });
            DateTime parsed = RymiqApiException.ParseUtc(Iso(resets)).Value;
            Assert.Equal("paused until " + RymiqApiException.FormatLocalTime(parsed) + " (today's fair-use limit reached)", svc.LastSkipReason);
            await Task.Delay(100);
            Assert.Equal(1, calls); // no retries while paused

            svc.ResetCooldown();
            svc.ProviderOverride = (c, v, ct) => throw RymiqApiException.FromHttp(503, "{\"error\":{\"code\":\"tier_disabled\"}}", null);
            failed = new TaskCompletionSource<Exception>();
            svc.RequestCompletion(Buf("xyz ", 4), r => { });
            Assert.Same(failed.Task, await Task.WhenAny(failed.Task, Task.Delay(5000)));
            svc.RequestCompletion(Buf("xyzw ", 5), r => { });
            Assert.Equal(InlineCompletionService.PausedReason, svc.LastSkipReason);
        }

        private static EditorTabBuffer Buf(string text, int col)
        {
            var b = new EditorTabBuffer { FilePath = "/w/src/app.py", FileName = "app.py", RelativePath = "src/app.py", Language = "python" };
            b.Lines = new List<string> { text };
            b.CursorLine = 0;
            b.CursorCol = col;
            return b;
        }

        [Fact]
        public void Internal_IsTransient_InvalidRequest_IsNotRetried()
        {
            var i500 = RymiqApiException.FromHttp(500, "{\"error\":{\"code\":\"internal\",\"message\":\"Something went wrong.\",\"detail\":\"x\"}}", null);
            Assert.True(i500.IsRetryable);
            Assert.Contains("internal error", i500.Message);
            Assert.Equal(500, RymiqRealtimeClient.StatusForCode("internal"));
            Assert.True(RymiqApiException.FromHttp(500, "{\"error\":{\"code\":\"internal\"}}", null).IsRetryable);
            var bad = RymiqApiException.FromHttp(400, "{\"error\":{\"code\":\"invalid_request\",\"message\":\"messages must not be empty\"}}", null);
            Assert.False(bad.IsRetryable);
            Assert.Contains("rejected the request as invalid", bad.Message);
            Assert.Contains("messages must not be empty", bad.Message);
            Assert.False(RymiqApiException.FromHttp(400, "{\"error\":{\"code\":\"invalid_model\"}}", null).IsRetryable);
            Assert.Equal(400, RymiqRealtimeClient.StatusForCode("invalid_request"));
        }

        private async Task<(LlmHarnessAndAgentEngine engine, ByokVendor vendor)> Engine()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, Path.Combine(dir, "store"));
            var engine = new LlmHarnessAndAgentEngine(null);
            engine.RymiqAccount = account;
            return (engine, engine.Vendors.Single(v => v.Id == "rymiq"));
        }

        [Fact]
        public async Task Chat_SseInternalErrorBeforeAnyText_IsRetried()
        {
            var (engine, vendor) = await Engine();
            int n = 0;
            gw.ChatSseErrorResponder = r => Interlocked.Increment(ref n) == 1
                ? "{\"error\":{\"code\":\"internal\",\"message\":\"Something went wrong.\",\"retry_after\":0}}" : null;
            string reply = await engine.CallByokVendorAsync(vendor, "s", "u", 0.1);
            Assert.Equal("Hello from balanced", reply);
            Assert.Equal(2, gw.RequestsTo("/v1/chat/completions").Count());
        }

        [Fact]
        public async Task Chat_400InvalidRequest_IsNotRetried_NorResentWithoutTools()
        {
            var (engine, vendor) = await Engine();
            gw.ChatErrorResponder = r => (400, "{\"error\":{\"code\":\"invalid_request\",\"message\":\"tool definitions are invalid\"}}", null);
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => engine.CallByokVendorAsync(vendor, "s", "u", 0.1));
            Assert.Equal("invalid_request", ex.Code);
            Assert.Single(gw.RequestsTo("/v1/chat/completions"));
        }

        [Fact]
        public void FrameBudget_AllowsTheBurstThenPacesFrames()
        {
            var b = new RymiqRealtimeClient.FrameBudget(20, 3);
            Assert.True(b.TryTake());
            Assert.True(b.TryTake());
            Assert.True(b.TryTake());
            Assert.False(b.TryTake());
            int wait = b.WaitMs();
            Assert.InRange(wait, 1, 60);
        }

        [Fact]
        public async Task Realtime_StaysWithinTheFrameBudget()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = a.Realtime;
            Assert.True(rt.FramesPerSecond <= 20 && rt.FrameBurst <= 40); // the server's limit
            rt.FramesPerSecond = 5;
            rt.FrameBurst = 2;
            for (int i = 0; i < 5; i++)
                Assert.Equal("completion()", await rt.CompleteAsync(Req("x" + i), CancellationToken.None));
            Assert.Equal("ws", rt.LastTransport);
            var times = gw.WsFrameTimes.ToArray();
            Assert.True(times.Length >= 6); // auth + 5 completes
            double spanMs = (times[times.Length - 1] - times[0]).TotalMilliseconds;
            Assert.True(spanMs >= 600, "frames were not paced: " + spanMs + " ms");
            rt.Disconnect();
        }

        [Fact]
        public async Task Ws4403_ChecksTheSessionViaMe_KeepsASuspendedSession()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = a.Realtime;
            Assert.Equal("completion()", await rt.CompleteAsync(Req("x"), CancellationToken.None));
            int meBefore = gw.RequestsTo("/api/ide/me").Count();
            gw.WsCloseForbidden = true;
            Assert.Equal("completion()", await rt.CompleteAsync(Req("y"), CancellationToken.None)); // answered over HTTPS
            Assert.True(await WaitUntil(() => gw.RequestsTo("/api/ide/me").Count() > meBefore), "4403 should re-check the session via /me");
            Assert.True(a.IsSignedIn);
            Assert.True(rt.FailureCount >= 1); // no immediate reconnect loop
        }

        [Fact]
        public async Task Ws4403_OnARevokedSession_EndsItLikeSessionRevoked()
        {
            var a = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = a.Realtime;
            Assert.Equal("completion()", await rt.CompleteAsync(Req("x"), CancellationToken.None));
            RymiqSignedOutEventArgs ended = null;
            a.SignedOut += (s, e) => ended = e;
            gw.WsCloseForbidden = true;
            gw.RevokeSession();
            try { await rt.CompleteAsync(Req("y"), CancellationToken.None); } catch (RymiqApiException) { }
            Assert.True(await WaitUntil(() => !a.IsSignedIn));
            Assert.True(await WaitUntil(() => ended != null));
            Assert.Equal("session_revoked", ended.Reason);
            Assert.Null(a.TokenStore.Get(RymiqAccountService.SessionKey));
        }

        [Fact]
        public void Me_ParsesOptionalFairUseFields_Tolerantly()
        {
            string resets = Iso(DateTime.UtcNow.AddHours(5));
            var s = RymiqAccountService.ParseMe("{\"suspended\":false,\"plan\":{\"id\":\"plan-a\",\"label\":\"Plan A\",\"effective_id\":\"plan-b\"}," +
                "\"usage\":{\"daily_unlimited\":{\"used_micros\":250000,\"limit_micros\":1000000,\"resets_at\":\"" + resets + "\"}}}", DateTime.UtcNow);
            Assert.Equal("plan-b", s.PlanEffectiveId);
            Assert.False(s.Suspended);
            Assert.Equal(250000, s.DailyFairUseUsedMicros);
            Assert.Equal(1000000, s.DailyFairUseLimitMicros);
            Assert.Equal("Today's fair use: 25%", RymiqAccountView.DailyFairUseText(s));
            Assert.DoesNotContain(RymiqAccountView.UsageRows(s), r => r.Key == "daily_unlimited");

            var full = RymiqAccountService.ParseMe("{\"usage\":{\"daily_unlimited\":{\"used_micros\":1200,\"resets_at\":\"" + resets + "\"}},\"limits\":{\"daily_unlimited_cost_micros\":1000}}", DateTime.UtcNow);
            Assert.Equal(1000, full.DailyFairUseLimitMicros);
            Assert.StartsWith("Today's fair use: 100% · resets at ", RymiqAccountView.DailyFairUseText(full));

            var none = RymiqAccountService.ParseMe("{\"suspended\":true,\"plan\":{\"id\":\"plan-a\"},\"usage\":{\"daily_unlimited\":\"oops\"}}", DateTime.UtcNow);
            Assert.True(none.Suspended);
            Assert.Equal("", none.PlanEffectiveId);
            Assert.Equal("", RymiqAccountView.DailyFairUseText(none));
        }
    }

    /// <summary>Secret-file exclusions for inline suggestions (item: never send .env / keys / credentials).</summary>
    public class InlineCompletionExclusionTests
    {
        private static EditorTabBuffer Buf(string path)
        {
            var b = new EditorTabBuffer { FilePath = path, FileName = Path.GetFileName(path) };
            b.Lines = new List<string> { "API_KEY = " };
            b.CursorLine = 0;
            b.CursorCol = b.Lines[0].Length;
            return b;
        }

        private static (InlineCompletionService svc, ByokVendor vendor, IdePersistentSettings settings, Func<int> calls) Service()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            int n = 0;
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            svc.ProviderOverride = (c, v, ct) => { Interlocked.Increment(ref n); return Task.FromResult("x"); };
            return (svc, vendor, settings, () => Volatile.Read(ref n));
        }

        [Theory]
        [InlineData("/w/.env")]
        [InlineData("/w/.env.local")]
        [InlineData("/w/keys/server.pem")]
        [InlineData("/w/tls/private.key")]
        [InlineData("/w/cert.p12")]
        [InlineData("/w/store.pfx")]
        [InlineData("/w/android/release.jks")]
        [InlineData("/w/release.keystore")]
        [InlineData("/home/u/.ssh/config")]
        [InlineData("/w/id_rsa")]
        [InlineData("/w/id_ed25519.pub")]
        [InlineData("/w/id_ecdsa")]
        [InlineData("/w/.npmrc")]
        [InlineData("/w/.pypirc")]
        [InlineData("/w/.netrc")]
        [InlineData("/w/.git-credentials")]
        [InlineData("/w/.aws/credentials")]
        [InlineData("/w/config/credentials.json")]
        [InlineData("/w/secrets.yaml")]
        [InlineData("/w/prod.secrets")]
        [InlineData("/w/secrets/db.yaml")]
        [InlineData(@"C:\w\Secrets\app.config")]
        public void DefaultSecretFiles_AreSkipped(string path)
        {
            var (svc, vendor, _, _) = Service();
            string reason = svc.GetSkipReason(Buf(path), vendor);
            Assert.NotNull(reason);
            Assert.StartsWith("excluded file:", reason);
        }

        [Theory]
        [InlineData("/w/src/app.py")]
        [InlineData("/w/src/Credentials.cs")]
        [InlineData("/w/src/keyboard.py")]
        [InlineData("/w/docs/secrets-howto.md")]
        [InlineData("/w/environment.ts")]
        public void OrdinaryFiles_AreNotSkipped(string path)
        {
            var (svc, vendor, _, _) = Service();
            Assert.Null(svc.GetSkipReason(Buf(path), vendor));
        }

        [Fact]
        public void CodelessOwnSettingsAndSecrets_AreSkipped()
        {
            // explicit settings dir: other tests may point CODELESS_SETTINGS_DIR elsewhere while this runs
            string settingsDir = Path.Combine(Path.GetTempPath(), "codeless-settings-" + Guid.NewGuid().ToString("N"));
            Assert.Equal("codeLess settings or secrets file", InlineCompletionExclusions.GetReason(Path.Combine(settingsDir, "settings.json"), null, settingsDir));
            Assert.NotNull(InlineCompletionExclusions.GetReason(Path.Combine(settingsDir, "User", "keybindings.json"), null, settingsDir));
            Assert.NotNull(InlineCompletionExclusions.GetReason(Path.Combine(settingsDir, "secrets", "rymiq.session.secret"), null, settingsDir));
            Assert.Null(InlineCompletionExclusions.GetReason(Path.Combine(settingsDir, "User", "snippets", "python.json"), null, settingsDir));
            Assert.Null(InlineCompletionExclusions.GetReason("/w/settings.json", null, settingsDir));
        }

        [Fact]
        public void UserPatterns_AreAppended_CommaOrSemicolonSeparated()
        {
            var (svc, vendor, settings, _) = Service();
            Assert.Null(svc.GetSkipReason(Buf("/w/app.secret"), vendor));
            settings.InlineCompletionExcludePatterns = "*.secret; config/prod/** , *.tfvars";
            string r = svc.GetSkipReason(Buf("/w/app.secret"), vendor);
            Assert.Contains("*.secret", r);
            Assert.NotNull(svc.GetSkipReason(Buf("/w/config/prod/db.yaml"), vendor));
            Assert.NotNull(svc.GetSkipReason(Buf("/w/infra/main.tfvars"), vendor));
            Assert.Null(svc.GetSkipReason(Buf("/w/config/dev/db.yaml"), vendor));
            Assert.NotNull(svc.GetSkipReason(Buf("/w/.env"), vendor)); // defaults still apply
        }

        [Fact]
        public async Task ExcludedFile_NeverReachesTheProvider_AndReportsAClearReason()
        {
            var (svc, vendor, _, calls) = Service();
            Assert.Null(svc.RequestCompletion(Buf("/w/.env.production"), r => { }));
            Assert.Contains("secret or credential file", svc.LastSkipReason);
            Assert.Contains(".env.*", svc.LastSkipReason);
            await Task.Delay(100);
            Assert.Equal(0, calls());

            var engine = new LlmHarnessAndAgentEngine(new IdePersistentSettings());
            Assert.Null(await engine.RequestModelGhostCompletionAsync(vendor, Buf("/w/id_rsa")));
        }
    }

    /// <summary>Owner-only file store failures and the Linux Secret Service fallback rule.</summary>
    public class SecureTokenStoreHardeningTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();

        public void Dispose() => RymiqTestUtil.TryDelete(dir);

        [Fact]
        public void FileStore_PermissionFailure_StoresNothing_AndExplains()
        {
            var backend = new FileSecretBackend(dir) { PermissionSetter = (p, m) => false };
            var store = new SecureTokenStore(backend);
            Assert.False(store.Set("rymiq.session", "secret-value"));
            Assert.Contains("owner-only", store.LastError);
            Assert.False(File.Exists(backend.PathFor("rymiq.session")));
            if (Directory.Exists(backend.Directory))
                Assert.DoesNotContain(Directory.GetFiles(backend.Directory), f => f.Contains(".tmp-"));

            // the directory is fine but the file mode cannot be set: still nothing written
            var fileOnly = new FileSecretBackend(dir) { PermissionSetter = (p, m) => m != 384 };
            var store2 = new SecureTokenStore(fileOnly);
            Assert.False(store2.Set("rymiq.session", "secret-value"));
            Assert.False(File.Exists(fileOnly.PathFor("rymiq.session")));
            Assert.Empty(Directory.GetFiles(fileOnly.Directory).Where(f => !f.EndsWith(".lock")));
        }

        [Fact]
        public async Task SignIn_WithAStoreThatCannotProtectTheSession_ReportsIt()
        {
            using var gw = new FakeRymiqGateway { PendingPollsBeforeApproval = 0 };
            var backend = new FileSecretBackend(dir) { PermissionSetter = (p, m) => m != 384 };
            var account = new RymiqAccountService(gw.BaseUrl, new SecureTokenStore(backend)) { BrowserOpener = _ => { }, MinPollIntervalMs = 5 };
            var snap = await account.BeginSignInAsync("d", CancellationToken.None);
            Assert.True(account.IsSignedIn); // usable for this run
            Assert.Contains("could not be stored securely", snap.Message);
            Assert.False(File.Exists(backend.PathFor(RymiqAccountService.SessionKey)));
        }

        [Fact]
        public void SecretTool_OnlyAMissingServiceFallsBackToTheFileStore()
        {
            Assert.True(LinuxSecretToolBackend.IsServiceUnavailable(1, "Cannot autolaunch D-Bus without X11 $DISPLAY"));
            Assert.True(LinuxSecretToolBackend.IsServiceUnavailable(1, "GDBus.Error:org.freedesktop.DBus.Error.ServiceUnknown: The name org.freedesktop.secrets was not provided by any .service files"));
            Assert.False(LinuxSecretToolBackend.IsServiceUnavailable(1, "secret-tool: Prompt dismissed"));
            Assert.False(LinuxSecretToolBackend.IsServiceUnavailable(-1, ""));
            if (OperatingSystem.IsWindows()) return; // the fake tool below is a shell script

            string transient = FakeSecretTool("transient", "echo 'secret-tool: Prompt dismissed' >&2; exit 1");
            var fallback = new FileSecretBackend(Path.Combine(dir, "fb1"));
            var b1 = new LinuxSecretToolBackend(transient, "codeLess.Test", fallback);
            var s1 = new SecureTokenStore(b1, Path.Combine(dir, "locks"));
            Assert.False(s1.Set("k", "v"));                 // fails this write...
            Assert.Contains("refused", s1.LastError);
            Assert.False(File.Exists(fallback.PathFor("k"))); // ...without moving secrets to a plain file
            Assert.Equal("Secret Service (libsecret)", b1.Name);

            string missing = FakeSecretTool("missing", "echo 'Cannot autolaunch D-Bus without X11 $DISPLAY' >&2; exit 1");
            var fallback2 = new FileSecretBackend(Path.Combine(dir, "fb2"));
            var b2 = new LinuxSecretToolBackend(missing, "codeLess.Test", fallback2);
            var s2 = new SecureTokenStore(b2, Path.Combine(dir, "locks"));
            Assert.True(s2.Set("k", "v"));
            Assert.True(File.Exists(fallback2.PathFor("k")));
            Assert.Equal(fallback2.Name, b2.Name);
        }

        /// <summary>A secret-tool stand-in: the availability probe succeeds ("not found"), "store" runs <paramref name="storeScript"/>.</summary>
        private string FakeSecretTool(string name, string storeScript)
        {
            string path = Path.Combine(dir, name + ".sh");
            File.WriteAllText(path, "#!/bin/sh\ncat >/dev/null\ncase \"$1\" in\n  lookup) exit 1 ;;\n  store) " + storeScript + " ;;\n  *) exit 0 ;;\nesac\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }
}
