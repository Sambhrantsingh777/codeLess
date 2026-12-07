using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>
    /// Find in Files fast paths: the overlapped walk + search (<see cref="WorkspaceSearchEngine.SearchWorkspace"/>) must give
    /// exactly what EnumerateSearchFiles + Search give, in the same order, and the byte-level pre-filter must never hide a
    /// match the decoded-text search would find.
    /// </summary>
    public class SearchFastPathTests : IDisposable
    {
        private readonly string root;

        public SearchFastPathTests()
        {
            root = Path.Combine(Path.GetTempPath(), "codeLess_fastsearch_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
        }

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch { }
        }

        private string Write(string rel, string text)
        {
            string p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllText(p, text);
            return p;
        }

        private static List<string> Keys(WorkspaceSearchResult r)
        {
            return r.Matches.Select(m => m.FilePath + ":" + m.LineNumber + ":" + m.Column).ToList();
        }

        [Fact]
        public void Overlapped_MatchesTwoStep_OrderAndCounts_OnTrickyNames()
        {
            // Names around the '/' sort boundary: "b" (folder) vs "b.txt", "b-x.txt", "b0.txt", "B2", nested folders.
            foreach (string rel in new[] { "b.txt", "b-x.txt", "b0.txt", "b/inner.txt", "b/c/deep.txt", "B2/x.txt", "a b/space.txt",
                                           "z.txt", "m/n/o/p.txt", "m/n.txt", "m-n/q.txt", "node_modules/dep/index.txt", "ignored/out.txt" })
                Write(rel, "line one\nneedle here\nNEEDLE again needle\n");
            Write(".gitignore", "ignored/\n");
            string outside = Path.Combine(Path.GetTempPath(), "codeLess_fastsearch_extra_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
            File.WriteAllText(outside, "an extra needle\n");
            try
            {
                var opts = new WorkspaceSearchOptions();
                var files = WorkspaceSearchEngine.EnumerateSearchFiles(new[] { root }, root, null, null, null, 200000, CancellationToken.None);
                var twoStep = WorkspaceSearchEngine.Search(root, files.Concat(new[] { outside }).ToList(), "needle", opts, CancellationToken.None, null);
                var streamed = new List<string>();
                var overlapped = WorkspaceSearchEngine.SearchWorkspace(new[] { root }, root, null, null, null, 200000, new[] { outside }, "needle", opts,
                    CancellationToken.None, list => streamed.AddRange(list.Select(m => m.FilePath + ":" + m.LineNumber + ":" + m.Column)));

                Assert.Equal(Keys(twoStep), Keys(overlapped));
                Assert.Equal(Keys(overlapped), streamed); // streamed in the final order
                Assert.Equal(twoStep.FilesSearched, overlapped.FilesSearched);
                Assert.Equal(twoStep.FilesMatched, overlapped.FilesMatched);
                Assert.DoesNotContain(overlapped.Matches, m => m.FilePath.Contains("node_modules") || m.FilePath.Contains("ignored"));
                Assert.Equal(outside, overlapped.Matches.Last().FilePath); // open editors outside the folder come last
                // 11 searchable files x 3 matches each + the extra file
                Assert.Equal(11 * 3 + 1, overlapped.Matches.Count);
            }
            finally { File.Delete(outside); }
        }

        [Fact]
        public void Overlapped_HonoursIncludeExcludeAndResultLimit()
        {
            for (int i = 0; i < 40; i++) Write("src/f" + i.ToString("D2") + ".cs", "class C { int needle; }\n");
            for (int i = 0; i < 10; i++) Write("docs/d" + i + ".md", "needle\n");
            var inc = GlobPathFilter.Parse("src/**", root);
            var exc = GlobPathFilter.Parse("**/f0*.cs", root);
            var r = WorkspaceSearchEngine.SearchWorkspace(new[] { root }, root, null, inc, exc, 200000, null, "needle", new WorkspaceSearchOptions(), CancellationToken.None, null);
            Assert.Equal(30, r.Matches.Count);
            Assert.All(r.Matches, m => Assert.Contains("src", m.FilePath));
            Assert.DoesNotContain(r.Matches, m => Path.GetFileName(m.FilePath).StartsWith("f0"));

            var limited = WorkspaceSearchEngine.SearchWorkspace(new[] { root }, root, null, null, null, 200000, null, "needle", new WorkspaceSearchOptions { MaxResults = 5 }, CancellationToken.None, null);
            Assert.True(limited.Truncated);
            Assert.Equal(5, limited.Matches.Count);
        }

        [Fact]
        public void Overlapped_ReportsRegexErrors_AndHonoursCancellation()
        {
            Write("a.txt", "needle\n");
            var bad = WorkspaceSearchEngine.SearchWorkspace(new[] { root }, root, null, null, null, 200000, null, "(", new WorkspaceSearchOptions { UseRegex = true }, CancellationToken.None, null);
            Assert.False(string.IsNullOrEmpty(bad.Error));
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                var r = WorkspaceSearchEngine.SearchWorkspace(new[] { root }, root, null, null, null, 200000, null, "needle", new WorkspaceSearchOptions(), cts.Token, null);
                Assert.True(r.Cancelled);
                Assert.Empty(r.Matches);
            }
        }

        [Fact]
        public void BytePrefilter_NeverHidesAMatchTheTextSearchFinds()
        {
            var cases = new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>("plain.txt", Encoding.UTF8.GetBytes("x = Needle;\n")),
                new KeyValuePair<string, byte[]>("bom8.txt", new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("héllo NEEDLE\n")).ToArray()),
                new KeyValuePair<string, byte[]>("utf16.txt", new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("utf16 needle\n")).ToArray()),
                new KeyValuePair<string, byte[]>("utf16be.txt", new byte[] { 0xFE, 0xFF }.Concat(Encoding.BigEndianUnicode.GetBytes("be needle\n")).ToArray()),
                // Dotless i (U+0131) / long s (U+017F): non-ASCII letters whose upper case is ASCII I / S in Unicode.
                new KeyValuePair<string, byte[]>("dotless.txt", Encoding.UTF8.GetBytes("a nıd b\n")),
                new KeyValuePair<string, byte[]>("longs.txt", Encoding.UTF8.GetBytes("ſecret\n")),
                new KeyValuePair<string, byte[]>("nomatch.txt", Encoding.UTF8.GetBytes("nothing to see\n")),
                new KeyValuePair<string, byte[]>("binary.bin2", new byte[] { 0x6E, 0x65, 0x65, 0x64, 0x6C, 0x65, 0x00, 0x01 }),
                new KeyValuePair<string, byte[]>("multibyte.txt", Encoding.UTF8.GetBytes("日本語 needle 日本語\n")),
            };
            var paths = new List<string>();
            foreach (var c in cases)
            {
                string p = Path.Combine(root, c.Key);
                File.WriteAllBytes(p, c.Value);
                paths.Add(p);
            }
            foreach (string q in new[] { "needle", "NEEDLE", "nId", "NID", "secret", "SECRET", "日本語", "x = N" })
            {
                foreach (bool cs in new[] { false, true })
                {
                    var opts = new WorkspaceSearchOptions { CaseSensitive = cs };
                    var r = WorkspaceSearchEngine.Search(root, paths, q, opts, CancellationToken.None, null);
                    var cmp = cs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    // Reference: decode every file (old path) and count matching lines.
                    int expected = 0;
                    foreach (string p in paths)
                    {
                        string text = WorkspaceSearchEngine.ReadTextFileForSearch(p);
                        if (text == null) continue;
                        foreach (string line in text.Split('\n'))
                        {
                            int idx = line.IndexOf(q, cmp);
                            while (idx >= 0) { expected++; idx = idx + q.Length >= line.Length ? -1 : line.IndexOf(q, idx + Math.Max(1, q.Length), cmp); }
                        }
                    }
                    Assert.True(expected == r.Matches.Count, "query '" + q + "' case=" + cs + ": expected " + expected + ", got " + r.Matches.Count);
                }
            }
            // (.NET's OrdinalIgnoreCase does not currently fold U+0131 / U+017F to ASCII; the pre-filter still decodes such
            // files for i/s needles, so it stays correct if that ever changes.)
        }

        [Fact]
        public void FilesOverTheSizeLimit_AreSkipped_AndLargeFilesUnderItAreSearched()
        {
            string big = Write("big.txt", new string('x', 300 * 1024) + "\nneedle\n"); // bigger than the reusable buffer
            string huge = Write("huge.txt", new string('y', 2048) + "\nneedle\n");
            var r = WorkspaceSearchEngine.Search(root, new[] { big, huge }, "needle", new WorkspaceSearchOptions { MaxFileSizeBytes = 1024 * 1024 }, CancellationToken.None, null);
            Assert.Equal(2, r.Matches.Count);
            var limited = WorkspaceSearchEngine.Search(root, new[] { big, huge }, "needle", new WorkspaceSearchOptions { MaxFileSizeBytes = 4096 }, CancellationToken.None, null);
            Assert.Single(limited.Matches);
            Assert.EndsWith("huge.txt", limited.Matches[0].FilePath);
        }
    }
}
