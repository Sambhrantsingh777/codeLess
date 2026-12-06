using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>Offline Mode blocks every Rymiq AI request (toggles the process-wide flag, hence sequential).</summary>
    [Collection("SequentialWorkbench")]
    public class RymiqOfflineTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly bool wasOffline = NetworkLedger.OfflineMode;

        public void Dispose()
        {
            NetworkLedger.SetOfflineMode(wasOffline);
            RymiqTestUtil.TryDelete(dir);
        }

        [Fact]
        public async Task OfflineModeOn_ClosesTheRealtimeSocket()
        {
            using var gw = new FakeRymiqGateway();
            NetworkLedger.SetOfflineMode(false);
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = account.Realtime;
            Assert.Equal("completion()", await rt.CompleteAsync(new RymiqCompletionRequest { Prefix = "x" }, CancellationToken.None));
            Assert.True(rt.IsConnected);
            NetworkLedger.SetOfflineMode(true);
            Assert.False(rt.IsConnected);
            NetworkLedger.SetOfflineMode(false);
        }

        [Fact]
        public async Task OfflineMode_BlocksSignInTokensChatAndCompletions()
        {
            const string server = "https://rymiq.invalid";
            var store = SecureTokenStore.CreateFileStore(dir);
            store.Set(RymiqAccountService.SessionKey, "{\"refresh_token\":\"rrt_offline\",\"base_url\":\"" + server + "\",\"email\":\"a@b.c\"}");
            var account = new RymiqAccountService(server, store) { BrowserOpener = _ => throw new Exception("must not open") };
            Assert.True(account.TryRestoreSession());

            NetworkLedger.SetOfflineMode(true);
            await Assert.ThrowsAsync<NetworkBlockedException>(() => account.BeginSignInAsync("d", CancellationToken.None));
            await Assert.ThrowsAsync<NetworkBlockedException>(() => account.GetAccessTokenAsync(false, CancellationToken.None));
            Assert.True(account.IsSignedIn); // offline is not a sign-out

            var engine = new LlmHarnessAndAgentEngine(null) { RymiqAccount = account };
            var vendor = engine.Vendors.Single(v => v.Id == "rymiq");
            Assert.False(LlmHarnessAndAgentEngine.IsVendorReachableUnderOfflineMode(vendor));
            await Assert.ThrowsAsync<NetworkBlockedException>(() => engine.CallByokVendorAsync(vendor, "s", "u", 0.1));
            await Assert.ThrowsAsync<NetworkBlockedException>(() => account.Realtime.CompleteAsync(new RymiqCompletionRequest { Prefix = "x" }, CancellationToken.None));

            var svc = new InlineCompletionService(engine, new IdePersistentSettings()) { ActiveVendorProvider = () => vendor };
            var buf = new EditorTabBuffer { FilePath = "/w/a.py", FileName = "a.py" };
            buf.Lines = new System.Collections.Generic.List<string> { "x = " };
            buf.CursorCol = 4;
            Assert.Equal("Offline Mode (cloud provider)", svc.GetSkipReason(buf, vendor));

            // a loopback Rymiq dev server (and Ollama) stays usable offline
            var ollama = engine.Vendors.Single(v => v.Id == "ollama");
            Assert.True(LlmHarnessAndAgentEngine.IsVendorReachableUnderOfflineMode(ollama));
            Assert.Contains(NetworkLedger.Snapshot(), e => e.Blocked && e.Url.StartsWith(server, StringComparison.Ordinal));
        }
    }
}
