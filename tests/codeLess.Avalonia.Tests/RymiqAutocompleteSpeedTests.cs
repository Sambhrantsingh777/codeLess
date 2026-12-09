using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// Faster Rymiq AI autocomplete: adaptive debounce (0 ms at natural pauses / after an accept, typing-rhythm based
    /// otherwise), the early first line of a block (completion_partial), intent "invoked" for Alt+\, the server sizing the
    /// answer (no forced max_tokens) and the realtime socket opened before the first request.
    /// </summary>
    public class RymiqAutocompleteSpeedTests : IDisposable
    {
        private readonly string dir = RymiqTestUtil.NewTempDir();
        private readonly FakeRymiqGateway gw = new FakeRymiqGateway();

        public void Dispose()
        {
            gw.Dispose();
            RymiqTestUtil.TryDelete(dir);
        }

        private static EditorTabBuffer Buf(string text, int line, int col)
        {
            var b = new EditorTabBuffer { FileName = "app.py", FilePath = "/ws/app.py", Language = "python" };
            b.Lines = text.Split('\n').ToList();
            b.CursorLine = line;
            b.CursorCol = col;
            return b;
        }

        private static InlineCompletionContext Ctx(string text, int line, int col) =>
            InlineCompletionService.BuildContext(Buf(text, line, col), line, col, "app.py");

        [Theory]
        [InlineData("def f():\n    ", 1, 4, true)]        // new line, indented
        [InlineData("items = [", 0, 9, true)]            // block opener
        [InlineData("if x:", 0, 5, true)]                 // colon
        [InlineData("total = ", 0, 8, true)]              // assignment
        [InlineData("f = lambda x => ", 0, 16, true)]
        [InlineData("print(val", 0, 9, false)]            // mid-identifier: keep the rhythm debounce
        [InlineData("total =", 0, 7, false)]              // no space yet after '='
        public void NaturalPauses(string text, int line, int col, bool expected)
        {
            Assert.Equal(expected, InlineCompletionService.IsNaturalPause(Ctx(text, line, col)));
        }

        [Fact]
        public void AdaptiveDebounce_RymiqOnly_FixedSettingsWin()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var svc = new InlineCompletionService(engine, settings);
            var rymiq = LlmHarnessAndAgentEngine.CreateRymiqVendor(null);
            var byok = new ByokVendor { Id = "openai", ApiKey = "sk-test-0123456789" };

            Assert.Equal(0, svc.GetAdaptiveDebounceMs(rymiq, Ctx("if x:", 0, 5)));
            Assert.Equal(InlineCompletionService.DefaultRymiqDebounceMs, svc.GetAdaptiveDebounceMs(rymiq, Ctx("print(val", 0, 9)));
            Assert.Equal(InlineCompletionService.DefaultByokDebounceMs, svc.GetAdaptiveDebounceMs(byok, Ctx("if x:", 0, 5)));

            svc.ExplicitInvoke = true;
            Assert.Equal(0, svc.GetAdaptiveDebounceMs(rymiq, Ctx("print(val", 0, 9)));
            svc.ExplicitInvoke = false;

            var fixedSettings = new IdePersistentSettings { InlineCompletionDebounceMs = 200 };
            var svc2 = new InlineCompletionService(engine, fixedSettings);
            Assert.Equal(200, svc2.GetAdaptiveDebounceMs(rymiq, Ctx("if x:", 0, 5)));
            Assert.Equal(30, new InlineCompletionService(engine, settings) { DebounceMsOverride = 30 }.GetAdaptiveDebounceMs(rymiq, Ctx("if x:", 0, 5)));
        }

        [Fact]
        public async Task AdaptiveDebounce_FollowsTypingRhythm_WithinBounds()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var rymiq = LlmHarnessAndAgentEngine.CreateRymiqVendor(null);
            var svc = new InlineCompletionService(engine, settings)
            {
                ActiveVendorProvider = () => rymiq,
                ProviderOverride = (c, v, ct) => Task.FromResult(""),
                DelayAsync = (ms, ct) => Task.CompletedTask
            };
            // GetSkipReason refuses a signed-out Rymiq AI vendor, so measure the rhythm through the public estimate:
            // feed requests (they are skipped, but each still records the gap) about 40 ms apart.
            var b = Buf("print(val", 0, 9);
            for (int i = 0; i < 6; i++) { svc.RequestCompletion(b, null); await Task.Delay(40); }
            int d = svc.GetAdaptiveDebounceMs(rymiq, Ctx("print(val", 0, 9));
            Assert.InRange(d, InlineCompletionService.MinAdaptiveDebounceMs, InlineCompletionService.MaxAdaptiveDebounceMs);
        }

        [Fact]
        public async Task EarlyFirstLine_IsShownThenReplacedByTheFullSuggestion()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            var release = new TaskCompletionSource<bool>();
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            svc.StreamingProviderOverride = async (ctx, v, onPartial, ct) =>
            {
                onPartial("for x in items:");
                await release.Task;
                return "for x in items:\n        print(x)";
            };
            var results = new List<InlineCompletionResult>();
            var gotPartial = new TaskCompletionSource<bool>();
            var gotFinal = new TaskCompletionSource<bool>();
            var buf = Buf("def f(items):\n    ", 1, 4);
            Assert.Null(svc.RequestCompletion(buf, r =>
            {
                lock (results) results.Add(r);
                if (r.Source == "rymiq-partial") gotPartial.TrySetResult(true); else gotFinal.TrySetResult(true);
            }));
            Assert.True(await Task.WhenAny(gotPartial.Task, Task.Delay(5000)) == gotPartial.Task);
            Assert.True(InlineSuggestionRules.TryApply(results[0], buf, svc));
            Assert.Equal("for x in items:", buf.GhostText);
            release.SetResult(true);
            Assert.True(await Task.WhenAny(gotFinal.Task, Task.Delay(5000)) == gotFinal.Task);
            var final = results.Last();
            Assert.True(InlineSuggestionRules.TryApply(final, buf, svc));
            Assert.Equal("for x in items:\n        print(x)", buf.GhostText);
        }

        [Fact]
        public async Task EarlyFirstLine_TypedThrough_ContinuesWithTheFullSuggestion()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            var release = new TaskCompletionSource<bool>();
            var finished = new TaskCompletionSource<bool>();
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            svc.StreamingProviderOverride = async (ctx, v, onPartial, ct) =>
            {
                onPartial("for x in items:");
                await release.Task;
                finished.TrySetResult(true);
                return "for x in items:\n        print(x)";
            };
            var partial = new TaskCompletionSource<bool>();
            var buf = Buf("def f(items):\n    ", 1, 4);
            svc.RequestCompletion(buf, r => { if (r.Source == "rymiq-partial") partial.TrySetResult(true); });
            Assert.True(await Task.WhenAny(partial.Task, Task.Delay(5000)) == partial.Task);
            // the user types "for" while the rest is still coming
            buf.Lines[1] = "    for"; buf.CursorCol = 7;
            var instant = svc.RequestCompletion(buf, null);
            Assert.NotNull(instant);
            Assert.Equal(" x in items:", instant.Text);
            release.SetResult(true);
            await finished.Task;
            await Task.Delay(100);
            buf.Lines[1] = "    for "; buf.CursorCol = 8;
            var next = svc.RequestCompletion(buf, null);
            Assert.NotNull(next);
            Assert.Equal("x in items:\n        print(x)", next.Text);
        }

        [Fact]
        public async Task AcceptedSuggestion_NextRequestIsNotDebounced()
        {
            var settings = new IdePersistentSettings();
            var engine = new LlmHarnessAndAgentEngine(settings);
            var vendor = engine.Vendors.Single(v => v.Id == "openai");
            vendor.ApiKey = "sk-test-0123456789";
            var svc = new InlineCompletionService(engine, settings) { DebounceMsOverride = 0, ActiveVendorProvider = () => vendor };
            svc.ProviderOverride = (c, v, ct) => Task.FromResult("value)");
            var shown = new TaskCompletionSource<InlineCompletionResult>();
            var buf = Buf("print(", 0, 6);
            svc.RequestCompletion(buf, r => shown.TrySetResult(r));
            Assert.True(await Task.WhenAny(shown.Task, Task.Delay(5000)) == shown.Task);
            // accept: the whole suggestion is now in the line
            buf.Lines[0] = "print(value)"; buf.CursorCol = 12;
            svc.DebounceMsOverride = -1; // automatic
            var rymiq = LlmHarnessAndAgentEngine.CreateRymiqVendor(null);
            svc.RequestCompletion(buf, null); // records the accept (BYOK vendor: the request itself uses 260 ms)
            Assert.Equal(0, svc.GetAdaptiveDebounceMs(rymiq, InlineCompletionService.BuildContext(buf, 0, 12, "app.py")));
            Assert.NotEqual(0, svc.GetAdaptiveDebounceMs(rymiq, Ctx("print(val", 0, 9))); // one-shot
        }

        [Fact]
        public async Task RealtimeClient_SendsIntentAndStream_NoForcedMaxTokens_DeliversPartial()
        {
            gw.PartialCompletionText = "first line";
            gw.CompletionText = "first line\nsecond line";
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = account.Realtime;
            string partial = null;
            var req = new RymiqCompletionRequest { Prefix = "def f():\n    ", Suffix = "", Language = "python", Path = "app.py", Intent = "invoked" };
            string full = await rt.CompleteAsync(req, p => partial = p, CancellationToken.None);
            Assert.Equal("first line\nsecond line", full);
            Assert.Equal("first line", partial);
            var body = gw.LastCompleteBody;
            Assert.Equal("invoked", Convert.ToString(body["intent"]));
            Assert.True(body.ContainsKey("stream"));
            Assert.False(body.ContainsKey("max_tokens"));

            // without a partial callback: no stream flag, no partial frame
            partial = null;
            Assert.Equal("first line\nsecond line", await rt.CompleteAsync(new RymiqCompletionRequest { Prefix = "x = " }, CancellationToken.None));
            Assert.False(gw.LastCompleteBody.ContainsKey("stream"));
            Assert.Null(partial);
        }

        [Fact]
        public async Task RealtimeClient_PrewarmOpensTheSocketBeforeTheFirstRequest()
        {
            var account = await RymiqTestUtil.SignedInAccount(gw, dir);
            var rt = account.Realtime;
            Assert.False(rt.IsConnected);
            rt.Prewarm();
            var end = DateTime.UtcNow.AddSeconds(5);
            while (!rt.IsConnected && DateTime.UtcNow < end) await Task.Delay(20);
            Assert.True(rt.IsConnected);
            rt.Prewarm(); // no second connection
            Assert.Equal("completion()", await rt.CompleteAsync(new RymiqCompletionRequest { Prefix = "x" }, CancellationToken.None));
        }
    }
}
