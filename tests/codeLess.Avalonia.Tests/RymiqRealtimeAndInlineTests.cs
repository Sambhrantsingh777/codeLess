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
    /// <summary>Realtime WebSocket autocomplete client against the fake gateway.</summary>
    public class RymiqRealtimeTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        private static RymiqCompletionRequest Req(string prefix) =>
            new RymiqCompletionRequest { Prefix = prefix, Suffix = ")\n", Language = "python", Path = "src/app.py" };

        [Fact]
        public async Task WebSocket_MultiplexesRequestsOnOneConnection_AndLedgerCountsFrames()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = account.Realtime;
            gw.CompletionText = "x + 1";
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => rt.CompleteAsync(Req("a" + i), CancellationToken.None)));
            Assert.All(results, r => Assert.Equal("x + 1", r));
            Assert.Equal("ws", rt.LastTransport);
            Assert.Equal("Ws Route", rt.LastRouteLabel);
            Assert.Equal(1, gw.WebSocketConnections);
            Assert.Equal(1, rt.ConnectionsOpened);
            Assert.Equal(6, gw.WebSocketCompletes);
            Assert.Empty(gw.RequestsTo("/v1/complete"));
            // token never in the URL
            Assert.All(gw.RequestsTo("/v1/ws"), r => Assert.Null(r.Header("Authorization")));
            rt.Disconnect();
            NetworkLedgerEntry entry = null;
            for (int i = 0; i < 50 && entry == null; i++)
            {
                entry = NetworkLedger.Snapshot().LastOrDefault(e => e.Feature == RymiqRealtimeClient.RealtimeFeature && e.Url.Contains(":" + gw.Port + "/"));
                if (entry == null) await Task.Delay(20);
            }
            Assert.NotNull(entry);
            Assert.True(entry.BytesSent > 0 && entry.BytesReceived > 0);
            Assert.DoesNotContain("at_", entry.Url);
        }

        [Fact]
        public async Task WebSocketUnavailable_FallsBackToHttps()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            gw.DisableWebSocket = true;
            gw.CompletionText = "fallback";
            string r = await account.Realtime.CompleteAsync(Req("b"), CancellationToken.None);
            Assert.Equal("fallback", r);
            Assert.Equal("https", account.Realtime.LastTransport);
            var http = gw.RequestsTo("/v1/complete").Single();
            Assert.Equal("Bearer " + gw.LastIssuedAccess, http.Header("Authorization"));
            Assert.Contains("\"path\":\"src/app.py\"", http.Body);
            // backoff: the next request goes straight to HTTPS without another WS attempt
            int wsAttempts = gw.RequestsTo("/v1/ws").Count();
            await account.Realtime.CompleteAsync(Req("c"), CancellationToken.None);
            Assert.Equal(wsAttempts, gw.RequestsTo("/v1/ws").Count());
        }

        [Fact]
        public async Task WebSocketAuthRejected_4401_FallsBackToHttps()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            gw.RejectWebSocketAuth = true;
            gw.CompletionText = "via https";
            Assert.Equal("via https", await account.Realtime.CompleteAsync(Req("d"), CancellationToken.None));
            Assert.Equal("https", account.Realtime.LastTransport);
        }

        [Fact]
        public async Task Https_ExpiredToken_RefreshesOnce()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            account.Realtime.UseWebSocket = false;
            gw.InvalidateAllAccessTokens();
            Assert.Equal("completion()", await account.Realtime.CompleteAsync(Req("e"), CancellationToken.None));
            Assert.Equal(2, gw.RequestsTo("/v1/complete").Count());
        }

        [Fact]
        public void CompletionRequest_TruncatesToProtocolLimits()
        {
            var r = new RymiqCompletionRequest { Prefix = new string('p', 20000) + "END", Suffix = "START" + new string('s', 9000) };
            var b = r.ToBody();
            Assert.Equal(12000, ((string)b["prefix"]).Length);
            Assert.EndsWith("END", (string)b["prefix"]);
            Assert.Equal(4000, ((string)b["suffix"]).Length);
            Assert.StartsWith("START", (string)b["suffix"]);
        }
    }

    /// <summary>Shared inline completion service: skip rules, debounce, cancellation, cache, type-through, post-processing.</summary>
    public class InlineCompletionServiceTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();

        public void Dispose() => RymiqTestUtil.TryDelete(dir);

        private static EditorTabBuffer Buf(string text, int line, int col)
        {
            var b = new EditorTabBuffer { FilePath = "/w/src/app.py", FileName = "app.py", RelativePath = "src/app.py", Language = "python" };
            b.Lines = text.Split('\n').ToList();
            b.CursorLine = line;
            b.CursorCol = col;
            return b;
        }

        private static (InlineCompletionService svc, ByokVendor vendor) Service(Func<InlineCompletionContext, string> reply, List<InlineCompletionContext> seen = null)
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 40 };
            svc.ActiveVendorProvider = () => vendor;
            svc.ProviderOverride = (ctx, v, ct) =>
            {
                if (seen != null) lock (seen) seen.Add(ctx);
                return Task.FromResult(reply(ctx));
            };
            return (svc, vendor);
        }

        private static async Task<InlineCompletionResult> Await(TaskCompletionSource<InlineCompletionResult> tcs)
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, done);
            return tcs.Task.Result;
        }

        [Fact]
        public async Task Debounce_CancelsStaleRequests_OnlyLatestHitsProvider()
        {
            var seen = new List<InlineCompletionContext>();
            var (svc, _) = Service(ctx => "_done", seen);
            var buf = Buf("value = comp", 0, 0);
            var results = new List<InlineCompletionResult>();
            var last = new TaskCompletionSource<InlineCompletionResult>();
            for (int i = 1; i <= 5; i++)
            {
                buf.Lines[0] = "value = comp" + new string('x', i);
                buf.CursorCol = buf.Lines[0].Length;
                Assert.Null(svc.RequestCompletion(buf, r => { lock (results) results.Add(r); last.TrySetResult(r); }));
            }
            var res = await Await(last);
            await Task.Delay(150);
            Assert.Equal(1, svc.ProviderRequestCount);
            lock (results) Assert.Single(results);
            Assert.Equal("_done", res.Text);
            Assert.Equal(buf.Lines[0].Length, res.Col);
            Assert.True(res.IsStillValidFor(buf, svc));
            Assert.EndsWith("compxxxxx", seen.Single().Prefix);
            Assert.Equal("src/app.py", seen.Single().RelativePath);
            Assert.Equal("python", seen.Single().Language);
        }

        [Fact]
        public async Task Cache_RevisitingSameSpot_IsInstant_AndTypeThroughKeepsRemainder()
        {
            var (svc, _) = Service(ctx => "bar(1)");
            var buf = Buf("x = foo\nprint(x)", 0, 7);
            var tcs = new TaskCompletionSource<InlineCompletionResult>();
            Assert.Null(svc.RequestCompletion(buf, r => tcs.TrySetResult(r)));
            Assert.Equal("bar(1)", (await Await(tcs)).Text);

            // user types the next char of the suggestion: remainder without a new request
            buf.Lines[0] = "x = foob"; buf.CursorCol = 8;
            var through = svc.RequestCompletion(buf, r => throw new Exception("no request expected"));
            Assert.NotNull(through);
            Assert.Equal("type-through", through.Source);
            Assert.Equal("ar(1)", through.Text);

            // backspace to the original spot: served from cache
            buf.Lines[0] = "x = foo"; buf.CursorCol = 7;
            var cached = svc.RequestCompletion(buf, r => throw new Exception("no request expected"));
            Assert.NotNull(cached);
            Assert.Equal("cache", cached.Source);
            Assert.Equal("bar(1)", cached.Text);
            await Task.Delay(100);
            Assert.Equal(1, svc.ProviderRequestCount);

            Assert.Equal("ar(1)", InlineCompletionService.TypeThrough("bar(1)", "b"));
            Assert.Equal("", InlineCompletionService.TypeThrough("bar", "bar"));
            Assert.Null(InlineCompletionService.TypeThrough("bar", "baz"));
        }

        [Fact]
        public void SkipRules()
        {
            var (svc, vendor) = Service(ctx => "x");
            Assert.Null(svc.GetSkipReason(Buf("abc ", 0, 4), vendor));
            Assert.Equal("caret inside a word", svc.GetSkipReason(Buf("abcdef", 0, 2), vendor));
            Assert.Equal("nothing typed yet", svc.GetSkipReason(Buf("   \n  ", 1, 2), vendor));
            var sel = Buf("abc def", 0, 7); sel.SelectionAnchorLine = 0; sel.SelectionAnchorCol = 0;
            Assert.Equal("selection active", svc.GetSkipReason(sel, vendor));
            var ro = Buf("abc ", 0, 4); ro.IsReadOnly = true;
            Assert.Equal("read-only editor", svc.GetSkipReason(ro, vendor));
            var big = Buf("abc ", 0, 4); big.IsLargeFile = true;
            Assert.Equal("large file", svc.GetSkipReason(big, vendor));
            Assert.Equal("no AI provider selected", svc.GetSkipReason(Buf("abc ", 0, 4), null));
            Assert.Equal("AI provider not configured", svc.GetSkipReason(Buf("abc ", 0, 4), new ByokVendor { Id = "openai", ApiKey = "" }));
            var rymiq = LlmHarnessAndAgentEngine.CreateRymiqVendor(null);
            var engine = new LlmHarnessAndAgentEngine(null) { RymiqAccount = new RymiqAccountService("http://127.0.0.1:9", SecureTokenStore.CreateFileStore(dir)) };
            var svc2 = new InlineCompletionService(engine, new IdePersistentSettings());
            Assert.Equal("signed out of Rymiq AI", svc2.GetSkipReason(Buf("abc ", 0, 4), rymiq));
            var off = new IdePersistentSettings { EnableInlineGhostText = false };
            Assert.Equal("inline suggestions are disabled", new InlineCompletionService(engine, off).GetSkipReason(Buf("abc ", 0, 4), vendor));
            Assert.Equal(InlineCompletionService.DefaultRymiqDebounceMs, svc2.GetDebounceMs(rymiq));
            Assert.Equal(InlineCompletionService.DefaultByokDebounceMs, svc2.GetDebounceMs(vendor));
            Assert.Equal(75, new InlineCompletionService(engine, new IdePersistentSettings { InlineCompletionDebounceMs = 75 }).GetDebounceMs(vendor));
        }

        [Fact]
        public void Context_WindowsAreCutOnLineBoundaries()
        {
            var lines = Enumerable.Range(0, 4000).Select(i => "line number " + i).ToList();
            var b = Buf("x", 0, 0);
            b.Lines = lines;
            b.CursorLine = 2000; b.CursorCol = 5;
            var ctx = InlineCompletionService.BuildContext(b, 2000, 5, null);
            Assert.True(ctx.Prefix.Length <= InlineCompletionService.MaxPrefixChars);
            Assert.True(ctx.Suffix.Length <= InlineCompletionService.MaxSuffixChars);
            Assert.StartsWith("line number ", ctx.Prefix);
            Assert.EndsWith("\nline ", ctx.Prefix);
            Assert.StartsWith("number 2000\nline number 2001", ctx.Suffix);
            Assert.EndsWith("", ctx.Suffix);
            Assert.Equal("line ", ctx.LinePrefix);
            Assert.Equal("number 2000", ctx.LineSuffix);
        }

        private static InlineCompletionContext Ctx(string linePrefix, string lineSuffix, string nextLines = "")
        {
            return new InlineCompletionContext
            {
                LinePrefix = linePrefix, LineSuffix = lineSuffix, Prefix = "import os\n" + linePrefix,
                Suffix = lineSuffix + (nextLines.Length > 0 ? "\n" + nextLines : "")
            };
        }

        [Fact]
        public void PostProcess_StripsFences_EchoAndSuffixOverlap()
        {
            Assert.Equal("foo(x)", InlineCompletionService.PostProcess("```python\nfoo(x)\n```", Ctx("y = ", "")));
            Assert.Equal("x", InlineCompletionService.PostProcess("x)", Ctx("print(", ")")));           // auto-closed bracket
            Assert.Equal("foo()", InlineCompletionService.PostProcess("foo()", Ctx("print(", ")")));    // balanced: kept
            Assert.Equal("\"hi\"", InlineCompletionService.PostProcess("\"hi\")", Ctx("print(", ")")));
            Assert.Equal("(a, b):", InlineCompletionService.PostProcess("def run(a, b):", Ctx("def run", "")));
            Assert.Equal("\n    return x", InlineCompletionService.PostProcess("\n    return x\n}  \n", Ctx("{", "", "}")));
            Assert.Equal("", InlineCompletionService.PostProcess(")", Ctx("print(", ")")));
            Assert.Equal("", InlineCompletionService.PostProcess("   \n", Ctx("a = ", "")));
            Assert.Equal("", InlineCompletionService.PostProcess("value", Ctx("x = ", "value")));     // already there
            string many = string.Join("\n", Enumerable.Range(0, 30).Select(i => "l" + i + "   "));
            string capped = InlineCompletionService.PostProcess(many, Ctx("x", ""));
            Assert.Equal(InlineCompletionService.MaxLines, capped.Split('\n').Length);
            Assert.DoesNotContain(" \n", capped);
        }

        [Fact]
        public async Task ProviderError_PausesRequests_AndIsReported()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            svc.ProviderOverride = (c, v, ct) => throw RymiqApiException.FromHttp(402, "{\"error\":{\"code\":\"quota_exceeded\"}}", null);
            var failed = new TaskCompletionSource<Exception>();
            svc.RequestFailed += e => failed.TrySetResult(e);
            svc.RequestCompletion(Buf("abc ", 0, 4), r => { });
            var done = await Task.WhenAny(failed.Task, Task.Delay(5000));
            Assert.Same(failed.Task, done);
            svc.RequestCompletion(Buf("abcd ", 0, 5), r => { });
            Assert.Equal("paused after a provider error", svc.LastSkipReason);
            svc.ResetCooldown();
            svc.RequestCompletion(Buf("abcde ", 0, 6), r => { });
            Assert.Equal("", svc.LastSkipReason);
        }

        [Fact]
        public async Task RymiqVendor_EndToEnd_ThroughRealtimeClient()
        {
            using var gw = new FakeRymiqGateway();
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings) { RymiqAccount = account };
            var vendor = engine.Vendors.Single(v => v.Id == "rymiq");
            gw.CompletionText = "bar(1))";
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            var tcs = new TaskCompletionSource<InlineCompletionResult>();
            var buf = Buf("x = foo(\nprint(x)", 0, 8);
            buf.Lines[0] = "x = foo()"; // auto-closed bracket after the caret
            Assert.Null(svc.RequestCompletion(buf, r => tcs.TrySetResult(r)));
            var res = await Await(tcs);
            Assert.Equal("bar(1)", res.Text);
            Assert.Equal("rymiq", res.Source);
            Assert.Equal("ws", account.Realtime.LastTransport);
            account.Realtime.Disconnect();
        }
    
        [Fact]
        public async Task SignedIn_ChatProviderWithoutKey_AutocompleteStillUsesRymiq()
        {
            // The reported bug: chat provider = Anthropic with no key, signed in to Rymiq -> no suggestion ever appeared.
            using var gw = new FakeRymiqGateway();
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings) { RymiqAccount = account };
            var anthropic = engine.Vendors.Single(v => v.Id == "anthropic");
            anthropic.ApiKey = "";
            gw.CompletionText = "bar(1))";
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => anthropic };
            Assert.True(VendorReadiness.IsRymiq(svc.ResolveVendor(anthropic)));
            var tcs = new TaskCompletionSource<InlineCompletionResult>();
            var buf = Buf("x = foo(\nprint(x)", 0, 8);
            buf.Lines[0] = "x = foo()";
            Assert.Null(svc.RequestCompletion(buf, r => tcs.TrySetResult(r)));
            var res = await Await(tcs);
            Assert.Equal("bar(1)", res.Text);
            Assert.Equal("rymiq", res.Source);
            account.Realtime.Disconnect();
        }

        [Fact]
        public async Task ResolveVendor_ByokModelWithUsableKey_KeepsActiveProvider()
        {
            using var gw = new FakeRymiqGateway();
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var settings = new IdePersistentSettings { AutocompleteModel = "my-fim-model" };
            var engine = new LlmHarnessAndAgentEngine(settings) { RymiqAccount = account };
            var anthropic = engine.Vendors.Single(v => v.Id == "anthropic");
            anthropic.ApiKey = "sk-ant-test-key-0123456789";
            var svc = new InlineCompletionService(engine, settings);
            Assert.Same(anthropic, svc.ResolveVendor(anthropic));
            // BYOK model set but the key is missing: fall back to Rymiq rather than showing nothing.
            anthropic.ApiKey = "";
            Assert.True(VendorReadiness.IsRymiq(svc.ResolveVendor(anthropic)));
        }

        [Fact]
        public void ResolveVendor_SignedOut_KeepsActiveProvider()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings) { RymiqAccount = new RymiqAccountService("http://127.0.0.1:9", SecureTokenStore.CreateFileStore(System.IO.Path.Combine(dir, "signed-out"))) };
            var anthropic = engine.Vendors.Single(v => v.Id == "anthropic");
            var svc = new InlineCompletionService(engine, settings);
            Assert.Same(anthropic, svc.ResolveVendor(anthropic));
        }
}
}
