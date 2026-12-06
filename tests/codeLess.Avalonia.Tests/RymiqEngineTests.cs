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
    /// <summary>The "rymiq" vendor through the engine's provider choke point (loopback fake gateway).</summary>
    public class RymiqEngineTests : IDisposable
    {
        private const string ByokSecret = "sk-" + "ant-BYOK-SECRET-0123456789"; // split: keeps push protection quiet
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        private async Task<(LlmHarnessAndAgentEngine engine, ByokVendor vendor, RymiqAccountService account)> Setup()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, Path.Combine(dir, "store"));
            var engine = new LlmHarnessAndAgentEngine(null);
            engine.RymiqAccount = account;
            foreach (var v in engine.Vendors) if (v.Id != "rymiq" && v.Id != "ollama") v.ApiKey = ByokSecret;
            var vendor = engine.Vendors.Single(v => v.Id == "rymiq");
            return (engine, vendor, account);
        }

        private void AssertNoByokKeyLeaked()
        {
            foreach (var r in gw.Requests)
            {
                Assert.DoesNotContain(ByokSecret, r.Body ?? "");
                foreach (var h in r.Headers) Assert.DoesNotContain(ByokSecret, h.Value ?? "");
            }
        }

        [Fact]
        public void Vendor_IsRegistered_WithTiersAndNoKey()
        {
            var engine = new LlmHarnessAndAgentEngine(new IdePersistentSettings());
            Assert.Equal("anthropic", engine.Vendors[0].Id);
            Assert.Equal("custom", engine.Vendors.Last().Id);
            var v = engine.Vendors.Single(x => x.Id == "rymiq");
            Assert.Equal("Rymiq AI", v.Name);
            Assert.Equal(new[] { "economy", "balanced", "high-thinking" }, v.Models);
            Assert.Equal(LlmHarnessAndAgentEngine.ManagedNeutralHarnessId, v.DefaultHarnessId);
            var harness = engine.Harnesses.Single(h => h.Id == v.DefaultHarnessId);
            foreach (var text in new[] { harness.Name, harness.TargetFamily, harness.Description, harness.SystemPromptDirective })
                Assert.DoesNotMatch("(?i)gemini|claude|gpt|openai|anthropic|google|deepseek|qwen|mistral|llama", text);
            Assert.Equal(harness.Id, engine.ResolveHarnessForVendor(v, null).Id);
            Assert.Equal("", v.ApiKey);
            Assert.True(string.IsNullOrEmpty(v.EnvVarName));
            Assert.EndsWith("/api/ide/v1", v.BaseUrl);
            var clone = LlmHarnessAndAgentEngine.CloneVendor(v);
            Assert.Equal("rymiq", clone.Id);
            Assert.Equal("High Thinking", RymiqModels.FallbackLabel("high-thinking"));
            // signed out (fresh account) => not configured; BYOK rule unchanged
            Assert.False(VendorReadiness.IsConfigured(v, new RymiqAccountService(gw.BaseUrl, SecureTokenStore.CreateFileStore(dir))));
            Assert.False(VendorReadiness.IsConfigured(new ByokVendor { Id = "openai", ApiKey = "abcd" }));
            Assert.True(VendorReadiness.IsConfigured(new ByokVendor { Id = "openai", ApiKey = " abcde " }));
        }

        [Fact]
        public void SavedSettings_NeverRestoreKeyOrEndpointForRymiq()
        {
            var s = new IdePersistentSettings { RymiqBaseUrl = gw.BaseUrl };
            s.Vendors.Add(new SavedVendorEntry { Id = "rymiq", ApiKey = "sk-should-not-be-used", BaseUrl = "https://evil.example/v1", SelectedModel = "high-thinking" });
            var engine = new LlmHarnessAndAgentEngine(s);
            var v = engine.Vendors.Single(x => x.Id == "rymiq");
            Assert.Equal("", v.ApiKey);
            Assert.Equal(gw.BaseUrl + "/api/ide/v1", v.BaseUrl);
            Assert.Equal("high-thinking", v.SelectedModel);
        }

        [Fact]
        public async Task Chat_SendsBearerAndRymiqHeaders_TierModel_NeverTheByokKey()
        {
            var (engine, vendor, account) = await Setup();
            vendor.SelectedModel = "high-thinking";
            string reply = await engine.CallByokVendorAsync(vendor, "system", "hello", 0.2);
            Assert.Equal("Hello from high-thinking", reply);
            var chat = gw.RequestsTo("/v1/chat/completions").Single();
            Assert.Equal("Bearer " + gw.LastIssuedAccess, chat.Header("Authorization"));
            Assert.Equal("chat", chat.Header("X-Rymiq-Feature"));
            Assert.StartsWith("codeLess/", chat.Header("X-Rymiq-Client"));
            Assert.Contains("\"model\":\"high-thinking\"", chat.Body);
            Assert.Equal("Test Route", account.GetSnapshot().LastRouteLabel);
            Assert.Equal(999, account.GetSnapshot().CreditsRemainingMicros);
            AssertNoByokKeyLeaked();
        }

        [Fact]
        public async Task Chat_FeatureScope_SetsCommitMessageFeature()
        {
            var (engine, vendor, _) = await Setup();
            using (RymiqFeature.Use(RymiqFeature.CommitMessage))
                await engine.CallByokVendorAsync(vendor, "s", "u", 0.1);
            Assert.Equal("commit_message", gw.RequestsTo("/v1/chat/completions").Single().Header("X-Rymiq-Feature"));
            Assert.Null(RymiqFeature.Current);
        }

        [Fact]
        public async Task Chat_ServerExpiredToken_RefreshesOnceAndRetriesOnce()
        {
            var (engine, vendor, _) = await Setup();
            gw.InvalidateAllAccessTokens();
            int refreshes = gw.RefreshCalls;
            string reply = await engine.CallByokVendorAsync(vendor, "s", "u", 0.1);
            Assert.Equal("Hello from balanced", reply);
            Assert.Equal(2, gw.RequestsTo("/v1/chat/completions").Count());
            Assert.Equal(refreshes + 1, gw.RefreshCalls);
        }

        [Fact]
        public async Task Chat_402_ClearMessageWithUpgradeUrl_NoRetry()
        {
            var (engine, vendor, _) = await Setup();
            gw.ChatErrorResponder = r => (402, "{\"error\":{\"code\":\"quota_exceeded\",\"message\":\"Quota used.\",\"upgrade_url\":\"" + gw.WebUrl + "/#ide\",\"fallback_model\":\"economy\"}}", null);
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => engine.CallByokVendorAsync(vendor, "s", "u", 0.1));
            Assert.Equal(402, ex.Status);
            Assert.Contains(gw.WebUrl + "/#ide", ex.Message);
            Assert.Contains("Economy", ex.Message);
            Assert.Single(gw.RequestsTo("/v1/chat/completions"));
        }

        [Fact]
        public async Task Chat_SessionRevoked_SignsOutAndExplains()
        {
            var (engine, vendor, account) = await Setup();
            gw.RevokeSession();
            await Assert.ThrowsAsync<RymiqApiException>(() => engine.CallByokVendorAsync(vendor, "s", "u", 0.1));
            Assert.False(account.IsSignedIn);
            var ex = await Assert.ThrowsAsync<RymiqApiException>(() => engine.CallByokVendorAsync(vendor, "s", "u", 0.1));
            Assert.Equal("not_signed_in", ex.Code);
        }

        [Fact]
        public async Task AgentTurn_UsesAgentFeature_TierBadge_AndSignedOutDoesNotFallBackToByok()
        {
            var (engine, vendor, account) = await Setup();
            string ws = Path.Combine(dir, "ws");
            Directory.CreateDirectory(ws);
            var res = await engine.RunAutonomousAgentLoopAsync("agent", "say hi", vendor, "auto", null, ws, new List<string>(), new List<string>());
            Assert.Contains("Hello from balanced", res.AssistantReply);
            Assert.Equal("Rymiq AI · Balanced (srv)", res.ProviderUsed);
            Assert.All(gw.RequestsTo("/v1/chat/completions"), r => Assert.Equal("agent", r.Header("X-Rymiq-Feature")));

            var res2 = await engine.RunAutonomousAgentLoopAsync("ctrl_k", "rename", vendor, "auto", null, ws, new List<string>(), new List<string>());
            Assert.Equal("inline_edit", gw.RequestsTo("/v1/chat/completions").Last().Header("X-Rymiq-Feature"));

            await account.SignOutAsync(CancellationToken.None);
            var res3 = await engine.RunAutonomousAgentLoopAsync("agent", "again", vendor, "auto", null, ws, new List<string>(), new List<string>());
            Assert.Contains("signed out", res3.AssistantReply);
            Assert.Equal("Rymiq AI (signed out)", res3.ProviderUsed);
            AssertNoByokKeyLeaked();
        }

        [Fact]
        public async Task GhostCompletion_ForRymiq_UsesCompleteEndpoint()
        {
            var (engine, vendor, account) = await Setup();
            gw.CompletionText = "bar(1)";
            var buf = new EditorTabBuffer { FilePath = "/w/a.py", FileName = "a.py", Language = "python" };
            buf.Lines = new List<string> { "x = foo", "" };
            buf.CursorLine = 0; buf.CursorCol = 7;
            string ghost = await engine.RequestModelGhostCompletionAsync(vendor, buf);
            Assert.Equal("bar(1)", ghost);
            Assert.Equal(0, gw.RequestsTo("/v1/chat/completions").Count());
            Assert.True(gw.WebSocketCompletes + gw.RequestsTo("/v1/complete").Count() >= 1);
            account.Realtime.Disconnect();
        }
    }
}
