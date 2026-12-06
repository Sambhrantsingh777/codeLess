using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>Rymiq AI account service, PKCE, token store (no real network, no real keychain).</summary>
    public class RymiqAccountTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        [Fact]
        public void Pkce_MatchesRfc7636Example_AndVerifierIsUrlSafe()
        {
            Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
                RymiqAccountService.ComputeCodeChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
            string v1 = RymiqAccountService.CreateCodeVerifier();
            string v2 = RymiqAccountService.CreateCodeVerifier();
            Assert.Equal(64, v1.Length); // 48 bytes base64url
            Assert.NotEqual(v1, v2);
            Assert.Matches("^[A-Za-z0-9_-]+$", v1);
        }

        [Fact]
        public async Task SignIn_FullFlow_ShowsCode_OpensBrowser_PersistsSessionWithAccessExpiry()
        {
            var account = RymiqTestUtil.NewAccount(gw, dir);
            string opened = null;
            account.BrowserOpener = u => opened = u;
            RymiqSignInPrompt prompt = null;
            RymiqSignInPrompt evtPrompt = null;
            account.SignInPromptReady += (s, p) => evtPrompt = p;
            var states = new List<RymiqAccountState>();
            account.StateChanged += (s, e) => { lock (states) states.Add(e.State); };
            gw.PendingPollsBeforeApproval = 2;

            var snap = await account.BeginSignInAsync("Sam's Mac", p => prompt = p, CancellationToken.None);

            Assert.NotNull(prompt);
            Assert.Same(prompt, evtPrompt);
            Assert.Equal("KQ7M-4HXT", prompt.UserCode);
            Assert.StartsWith(gw.WebUrl + "/ide-login?request=", prompt.LoginUrl);
            Assert.Equal(prompt.LoginUrl, opened);
            Assert.True(prompt.BrowserOpened);
            Assert.True(gw.LastChallengeVerified);
            Assert.Equal("Sam's Mac", gw.LastDeviceName);
            Assert.True(gw.PollCalls >= 3);
            Assert.True(account.IsSignedIn);
            Assert.Equal(RymiqAccountState.SignedIn, snap.State);
            Assert.Equal("dev@example.com", snap.Email);
            Assert.Equal("Plan A", snap.PlanLabel);
            Assert.Equal(9990000, snap.CreditsIncludedMicros);
            // labels come from the server's /me, not from client tables
            Assert.Equal("High Thinking (srv)", account.GetModelLabel("high-thinking"));
            Assert.False(account.IsTierAvailable("high-thinking"));
            Assert.Equal(gw.WebUrl + "/#ide", snap.BillingUrl);
            Assert.Equal("", snap.DashboardUrl); // a URL to another site is dropped
            var auto = snap.Usage.First(u => u.Key == "autocomplete");
            Assert.True(auto.IsUnlimited);
            Assert.Equal(200, snap.Usage.First(u => u.Key == "economy").Limit);
            lock (states) Assert.Contains(RymiqAccountState.SigningIn, states);

            // The shared session holds the refresh token plus the access token and its absolute expiry (so other
            // codeLess processes can adopt it instead of rotating the refresh token); the file is encoded, not plain.
            var store = (FileSecretBackend)account.TokenStore.Backend;
            string file = store.PathFor(RymiqAccountService.SessionKey);
            Assert.True(File.Exists(file));
            string saved = account.TokenStore.Get(RymiqAccountService.SessionKey);
            Assert.Contains("rrt_", saved);
            Assert.Contains(gw.LastIssuedAccess, saved);
            Assert.Contains("\"access_expires_at\"", saved);
            Assert.DoesNotContain("at_", File.ReadAllText(file));

            // A fresh service restores the session from the store without network.
            var restored = RymiqTestUtil.NewAccount(gw, dir);
            Assert.True(restored.TryRestoreSession());
            Assert.True(restored.IsSignedIn);
            Assert.Equal("dev@example.com", restored.Email);
        }

        [Fact]
        public async Task SignIn_UnsafeLoginUrl_IsRefusedAndNotOpened()
        {
            var account = RymiqTestUtil.NewAccount(gw, dir);
            bool opened = false;
            account.BrowserOpener = u => opened = true;
            gw.LoginUrlOverride = "http://evil.example/ide-login";
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => account.BeginSignInAsync("d", CancellationToken.None));
            Assert.Contains("https", ex.Message);
            Assert.False(opened);
            Assert.Equal(RymiqAccountState.Error, account.State);
            Assert.False(account.IsSignedIn);
        }

        [Fact]
        public async Task SignIn_Denied_ReportsClearError()
        {
            var account = RymiqTestUtil.NewAccount(gw, dir);
            gw.DenySignIn = true;
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => account.BeginSignInAsync("d", CancellationToken.None));
            Assert.Equal("denied", ex.Code);
            Assert.Contains("denied", ex.Message);
            Assert.Equal(RymiqAccountState.Error, account.State);
        }

        [Fact]
        public async Task SignIn_Cancellation_ReturnsToSignedOut()
        {
            var account = RymiqTestUtil.NewAccount(gw, dir);
            gw.PendingPollsBeforeApproval = 100000;
            using var cts = new CancellationTokenSource();
            account.SignInPromptReady += (s, p) => cts.CancelAfter(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => account.BeginSignInAsync("d", cts.Token));
            Assert.Equal(RymiqAccountState.SignedOut, account.State);
            Assert.Null(account.PendingSignInPrompt);
        }

        [Fact]
        public async Task Refresh_IsSingleFlight_UnderConcurrency_AndRotates()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            string before = account.TokenStore.Get(RymiqAccountService.SessionKey);
            DateTime now = DateTime.UtcNow;
            account.UtcNow = () => now.AddHours(1); // access token expired
            gw.RefreshDelayMs = 150;
            int refreshesBefore = gw.RefreshCalls;
            var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() => account.GetAccessTokenAsync(false, CancellationToken.None))).ToArray();
            string[] tokens = await Task.WhenAll(tasks);
            Assert.Equal(1, gw.RefreshCalls - refreshesBefore);
            Assert.Single(tokens.Distinct());
            Assert.Equal(gw.LastIssuedAccess, tokens[0]);
            string after = account.TokenStore.Get(RymiqAccountService.SessionKey);
            Assert.NotEqual(before, after); // rotated refresh token persisted
        }

        [Fact]
        public async Task RefreshTokenReuse_RevokesSession_AndSignsOut()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            // second process restored the same (soon to be rotated) refresh token
            var other = RymiqTestUtil.NewAccount(gw, Path.Combine(dir, "other"));
            ((FileSecretBackend)other.TokenStore.Backend).Write(RymiqAccountService.SessionKey, account.TokenStore.Get(RymiqAccountService.SessionKey));
            Assert.True(other.TryRestoreSession());

            await account.GetAccessTokenAsync(true, CancellationToken.None); // rotates
            // The copy does not share the store (or its lock), so it cannot see the rotation; once its restored access
            // token has expired it presents the rotated refresh token.
            other.UtcNow = () => DateTime.UtcNow.AddHours(1);

            RymiqSignedOutEventArgs signedOut = null;
            other.SignedOut += (s, e) => signedOut = e;
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => other.GetAccessTokenAsync(false, CancellationToken.None));
            Assert.True(ex.IsSessionEnded);
            Assert.Equal("session_revoked", ex.Code);
            Assert.Contains("Sign in", ex.Message);
            Assert.Equal(RymiqAccountState.SignedOut, other.State);
            Assert.NotNull(signedOut);
            Assert.Equal("session_revoked", signedOut.Reason);
            Assert.Null(other.TokenStore.Get(RymiqAccountService.SessionKey));

            // theft detection revoked the whole session: the legitimate client is signed out on its next refresh too
            await Assert.ThrowsAsync<RymiqApiException>(() => account.GetAccessTokenAsync(true, CancellationToken.None));
            Assert.False(account.IsSignedIn);
        }

        [Fact]
        public async Task Me_IsCached_AndRefreshMeRefetches()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            int meCalls = gw.RequestsTo("/api/ide/me").Count();
            await account.GetMeAsync(CancellationToken.None);
            Assert.Equal(meCalls, gw.RequestsTo("/api/ide/me").Count());
            await account.RefreshMeAsync(CancellationToken.None);
            Assert.Equal(meCalls + 1, gw.RequestsTo("/api/ide/me").Count());
            Assert.All(gw.Requests, r => Assert.StartsWith("codeLess/", r.Header("X-Rymiq-Client") ?? "codeLess/ws"));
        }

        [Fact]
        public async Task Me_WithServerExpiredToken_RefreshesOnceAndRetries()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            gw.InvalidateAllAccessTokens();
            int refreshes = gw.RefreshCalls;
            var snap = await account.RefreshMeAsync(CancellationToken.None);
            Assert.Equal("Plan A", snap.PlanLabel);
            Assert.Equal(refreshes + 1, gw.RefreshCalls);
        }

        [Fact]
        public async Task SignOut_RevokesOnServer_AndClearsStore()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            RymiqSignedOutEventArgs e = null;
            account.SignedOut += (s, a) => e = a;
            await account.SignOutAsync(CancellationToken.None);
            Assert.Single(gw.RequestsTo("/auth/logout"));
            Assert.True(gw.SessionRevoked);
            Assert.False(account.IsSignedIn);
            Assert.Equal("signed_out", e.Reason);
            Assert.Null(account.TokenStore.Get(RymiqAccountService.SessionKey));
            await Assert.ThrowsAsync<RymiqApiException>(() => account.GetAccessTokenAsync(false, CancellationToken.None));
        }

        [Fact]
        public void SessionForAnotherServer_IsNotRestored()
        {
            var store = SecureTokenStore.CreateFileStore(dir);
            store.Set(RymiqAccountService.SessionKey, "{\"refresh_token\":\"rrt_x\",\"base_url\":\"https://other.example\"}");
            var account = new RymiqAccountService(gw.BaseUrl, store);
            Assert.False(account.TryRestoreSession());
            Assert.False(account.IsSignedIn);
        }

        [Fact]
        public void FileStore_RoundTrip_OwnerOnlyPermissions()
        {
            var store = SecureTokenStore.CreateFileStore(dir);
            Assert.False(store.IsHardwareBacked);
            Assert.Equal("File (owner-only)", store.BackendName);
            Assert.Null(store.Get("rymiq.test"));
            Assert.True(store.Set("rymiq.test", "s3cret \"quoted\" ✓\nline2"));
            Assert.Equal("s3cret \"quoted\" ✓\nline2", store.Get("rymiq.test"));
            string path = ((FileSecretBackend)store.Backend).PathFor("rymiq.test");
            Assert.DoesNotContain("s3cret", File.ReadAllText(path)); // encoded, not greppable
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(Path.GetDirectoryName(path)));
            }
            Assert.True(store.Set("rymiq.test", "v2"));
            Assert.Equal("v2", store.Get("rymiq.test"));
            Assert.True(store.Delete("rymiq.test"));
            Assert.Null(store.Get("rymiq.test"));
            Assert.Throws<ArgumentException>(() => store.Set("bad key; rm -rf", "x"));
        }

        [Fact]
        public void ErrorMapping_402_IncludesUpgradeUrlAndEconomyHint_AndIsNotRetryable()
        {
            var ex = RymiqApiException.FromHttp(402, "{\"error\":{\"code\":\"quota_exceeded\",\"message\":\"Balanced credit used up.\",\"upgrade_url\":\"https://rymiq.test/#ide\",\"fallback_model\":\"economy\"}}", null);
            Assert.Contains("https://rymiq.test/#ide", ex.Message);
            Assert.Contains("Economy", ex.Message);
            Assert.Contains("Balanced credit used up.", ex.Message);
            Assert.False(ex.IsRetryable);
            var r429 = RymiqApiException.FromHttp(429, "{\"error\":{\"code\":\"rate_limited\"}}", "7");
            Assert.True(r429.IsRetryable);
            Assert.Equal(7000, r429.RetryAfterMs);
            Assert.Contains("7 s", r429.Message);
            Assert.False(RymiqApiException.FromHttp(503, "{\"error\":{\"code\":\"tier_disabled\"}}", null).IsRetryable);
            Assert.False(RymiqApiException.FromHttp(413, "{\"error\":{\"code\":\"prompt_too_large\"}}", null).IsRetryable);
            var bad = RymiqApiException.FromHttp(403, "{\"error\":{\"code\":\"tier_not_in_plan\",\"upgrade_url\":\"javascript:alert(1)\"}}", null);
            Assert.DoesNotContain("javascript", bad.Message);
        }

        [Fact]
        public void Endpoints_NormalizeAndValidate()
        {
            Assert.Equal("https://rymiqai.savatarr.com", RymiqEndpoints.NormalizeBaseUrl("https://rymiqai.savatarr.com/api/ide/v1/"));
            Assert.Equal("http://127.0.0.1:5050", RymiqEndpoints.NormalizeBaseUrl("http://127.0.0.1:5050"));
            Assert.Null(RymiqEndpoints.NormalizeBaseUrl("http://example.com")); // no cleartext tokens over the network
            Assert.Null(RymiqEndpoints.NormalizeBaseUrl("ftp://x"));
            Assert.True(RymiqEndpoints.IsSafeLoginUrl("http://localhost:3001/ide-login?request=1"));
            Assert.False(RymiqEndpoints.IsSafeLoginUrl("file:///etc/passwd"));
            Assert.Matches(@"^codeLess/\d+\.\d+\.\d+ \((macos|windows|linux)-[a-z0-9]+\)$", RymiqEndpoints.ClientHeader);
            var s = new IdePersistentSettings();
            Assert.Equal("", s.RymiqBaseUrl); // "" = the default server
            Assert.Equal(RymiqEndpoints.DefaultBaseUrl, RymiqEndpoints.ResolveBaseUrl(s));
            s.RymiqBaseUrl = RymiqEndpoints.DefaultBaseUrl + "/";
            Assert.Equal("", s.RymiqBaseUrl); // a stored default is kept as ""
            s.RymiqBaseUrl = "http://127.0.0.1:5050";
            Assert.Equal("http://127.0.0.1:5050", s.RymiqBaseUrl);
            Assert.Equal("", s.AutocompleteModel);
            Assert.Equal(0, s.InlineCompletionDebounceMs);
            Assert.True(s.EnableInlineGhostText);
            Assert.Equal("rymiq", StudioSettings.NormalizeProviderId("Rymiq AI"));
            Assert.Equal("anthropic", StudioSettings.NormalizeProviderId("Anthropic Claude"));
        }
    }
}
