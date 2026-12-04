using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using codeLess.AvaloniaApp;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// macOS report "excessive RAM usage sometimes": per-session histories and caches that grew without bound
    /// (agent change sets / staged turn history, Output panel text, Markdown preview images).
    /// </summary>
    public class MemoryCapsW26Tests
    {
        [Fact]
        public void StagedTurnHistory_KeepsAtMostMaxSnapshots()
        {
            var h = new StagedTurnHistory();
            for (int i = 0; i < StagedTurnHistory.MaxSnapshots + 30; i++)
                h.RecordTurn("t" + i, "turn " + i, null, new Dictionary<string, string> { { "/w/f" + i + ".cs", "x" + i } });
            Assert.Equal(StagedTurnHistory.MaxSnapshots, h.Snapshots.Count);
            Assert.Equal("t" + (StagedTurnHistory.MaxSnapshots + 29), h.Snapshots[h.Snapshots.Count - 1].TurnId);
            Assert.True(h.CanUndo);
        }

        [Fact]
        public void Coordinator_DropsOldSettledChangeSets_KeepsEveryPendingOne()
        {
            var c = new AgentTrustCoordinator(null);
            var pending = c.CreateChangeSet(new Dictionary<string, string> { { "/w/keep.cs", "new" } }, "/w", p => "old", "pending", "t0");
            for (int i = 0; i < AgentTrustCoordinator.MaxSettledChangeSets + 15; i++)
            {
                var cs = c.CreateChangeSet(new Dictionary<string, string> { { "/w/f" + i + ".cs", "new" } }, "/w", p => "old", "s" + i, "t" + (i + 1));
                foreach (var f in cs.Files) f.Status = "Accepted";
            }
            c.CreateChangeSet(new Dictionary<string, string> { { "/w/last.cs", "new" } }, "/w", p => "old", "last", "tl");
            Assert.Contains(pending, c.ChangeSets);
            int settled = c.ChangeSets.FindAll(x => !x.HasPending).Count;
            Assert.Equal(AgentTrustCoordinator.MaxSettledChangeSets, settled);
            Assert.Same(c.ChangeSets[c.ChangeSets.Count - 1], c.ActiveChangeSet);
        }

        [Fact]
        public void OutputPanel_AppendCappedLog_TrimsOldestLinesAtLineStart()
        {
            string text = "";
            for (int i = 0; i < 2000; i++) text = MainWindow.AppendCappedLog(text, "line " + i + " " + new string('x', 40), 16 * 1024);
            Assert.True(text.Length <= 16 * 1024);
            Assert.StartsWith("line ", text);
            Assert.EndsWith("line 1999 " + new string('x', 40) + "\n", text);
            Assert.Equal("a\nb\n", MainWindow.AppendCappedLog("a\n", "b", 1024));
        }

        [AvaloniaFact]
        public void MarkdownImageCache_IsBoundedLru_AndMissingFilesAreNull()
        {
            // (The headless test platform cannot decode PNGs, so decode/downscale is exercised by the app, not here.)
            MarkdownImageCache.ClearForTests();
            try
            {
                Func<WriteableBitmap> make = () => new WriteableBitmap(new global::Avalonia.PixelSize(4, 4), new global::Avalonia.Vector(96, 96),
                    global::Avalonia.Platform.PixelFormat.Bgra8888, global::Avalonia.Platform.AlphaFormat.Premul);
                var first = make();
                MarkdownImageCache.Put("k0", first);
                for (int i = 1; i < MarkdownImageCache.MaxEntries; i++) MarkdownImageCache.Put("k" + i, make());
                Assert.Same(first, MarkdownImageCache.Get("k0")); // touch: k0 becomes most recent
                MarkdownImageCache.Put("extra", make());           // evicts the least recent (k1), not k0
                Assert.Equal(MarkdownImageCache.MaxEntries, MarkdownImageCache.Count);
                Assert.NotNull(MarkdownImageCache.Get("k0"));
                Assert.Null(MarkdownImageCache.Get("k1"));
                Assert.Null(MarkdownImageCache.GetLocal(Path.Combine(Path.GetTempPath(), "codeLess_missing_" + Guid.NewGuid().ToString("N") + ".png")));
            }
            finally { MarkdownImageCache.ClearForTests(); }
        }
    }
}
