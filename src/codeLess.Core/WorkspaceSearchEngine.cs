using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// NOTE: compiled by the legacy C# 5 compiler for the Windows build - keep this file strictly C# 5
// (no string interpolation, no ?., no expression-bodied members, no out var, no auto-property initializers).
namespace codeLess.Studio
{
    public sealed class WorkspaceReplaceUndoEntry
    {
        public string FilePath;
        public bool TouchedDisk;
        public string PreDiskRaw;
        public string PostDiskRaw;
        public Encoding PreEncoding;
        public bool PreHasBom;
        public string PreEol;
        public bool PreHasFinalNewline;
        public bool WasOpen;
        public bool WasDirty;
        public string PreOpenContent;
        public string PreOpenSavedContent;
        public string PostOpenContent;
    }

    /// <summary>One match occurrence (VS Code shows one result row per occurrence, highlighting its range).</summary>
    public class WorkspaceSearchMatch
    {
        public string FilePath { get; set; }
        public string RelativePath { get; set; }
        /// <summary>1-based line number.</summary>
        public int LineNumber { get; set; }
        /// <summary>1-based column of the first matched character.</summary>
        public int Column { get; set; }
        /// <summary>Length of the matched range in characters (on <see cref="LineNumber"/>).</summary>
        public int MatchLength { get; set; }
        /// <summary>Trimmed / windowed line text shown in the results list.</summary>
        public string LinePreview { get; set; }
        /// <summary>0-based start of the match inside <see cref="LinePreview"/>.</summary>
        public int PreviewMatchStart { get; set; }
        /// <summary>Length of the highlighted part inside <see cref="LinePreview"/>.</summary>
        public int PreviewMatchLength { get; set; }

        public string DisplayText
        {
            get { return RelativePath + ":" + LineNumber + "  " + LinePreview; }
        }
    }

    public class WorkspaceSearchOptions
    {
        public bool CaseSensitive { get; set; }
        public bool WholeWord { get; set; }
        public bool UseRegex { get; set; }
        public int MaxResults { get; set; }
        public long MaxFileSizeBytes { get; set; }
        /// <summary>VS Code "files to include": comma separated globs / folder paths (e.g. "./src, *.cs").</summary>
        public string IncludePattern { get; set; }
        /// <summary>VS Code "files to exclude": comma separated globs / folder paths.</summary>
        public string ExcludePattern { get; set; }
        /// <summary>In-memory content of open (possibly unsaved) editors, keyed by full path. Searched instead of the disk copy.</summary>
        public Dictionary<string, string> ContentOverrides { get; set; }

        public WorkspaceSearchOptions()
        {
            MaxResults = 10000;
            MaxFileSizeBytes = 4L * 1024 * 1024;
        }
    }

    public class WorkspaceSearchResult
    {
        public List<WorkspaceSearchMatch> Matches { get; set; }
        public int FilesSearched { get; set; }
        public int FilesMatched { get; set; }
        public bool Truncated { get; set; }
        public bool Cancelled { get; set; }
        public string Error { get; set; }

        public WorkspaceSearchResult()
        {
            Matches = new List<WorkspaceSearchMatch>();
        }
    }

    /// <summary>
    /// VS Code style include / exclude glob filter. Comma separated entries; each entry is either
    ///  - "./path" (anchored at the workspace root), "path/sub" or "name" (matches at any folder depth),
    ///  - a glob using *, **, ?, [abc], {a,b},
    ///  - or an absolute path.
    /// An entry that matches a folder also matches everything below it.
    /// </summary>
    public sealed class GlobPathFilter
    {
        private readonly List<Regex> relRegexes = new List<Regex>();
        private readonly List<Regex> absRegexes = new List<Regex>();
        private readonly List<string> absPrefixes = new List<string>();
        private readonly List<string> literalRoots = new List<string>();
        private bool allLiteral = true;

        public bool IsEmpty
        {
            get { return relRegexes.Count == 0 && absRegexes.Count == 0 && absPrefixes.Count == 0; }
        }

        public static GlobPathFilter Parse(string patterns, string workspaceRoot)
        {
            GlobPathFilter f = new GlobPathFilter();
            if (string.IsNullOrWhiteSpace(patterns)) return f;
            string root = string.IsNullOrEmpty(workspaceRoot) ? "" : NormalizeSlashes(workspaceRoot).TrimEnd('/');

            foreach (string rawEntry in SplitPatterns(patterns))
            {
                string p = rawEntry.Trim();
                if (p.Length == 0) continue;
                bool rooted = false;
                try { rooted = Path.IsPathRooted(p) && !p.StartsWith("./") && !p.StartsWith(".\\"); } catch { }
                p = NormalizeSlashes(p);

                if (rooted)
                {
                    string abs = p.TrimEnd('/');
                    if (root.Length > 0 && (string.Equals(abs, root, StringComparison.OrdinalIgnoreCase) ||
                                            abs.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)))
                    {
                        string rel = abs.Length > root.Length ? abs.Substring(root.Length + 1) : "";
                        p = "./" + rel;
                    }
                    else
                    {
                        if (abs.IndexOfAny(new[] { '*', '?', '[', '{' }) >= 0)
                        {
                            f.allLiteral = false;
                            f.absRegexes.Add(new Regex("^" + GlobBody(abs) + "(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                        }
                        else
                        {
                            f.absPrefixes.Add(abs);
                            f.literalRoots.Add(abs);
                        }
                        continue;
                    }
                }

                bool anchored = false;
                if (p.StartsWith("./")) { anchored = true; p = p.Substring(2); }
                else if (p.StartsWith("/")) { anchored = true; p = p.TrimStart('/'); }
                p = p.TrimEnd('/');
                if (p.Length == 0 || p == ".")
                {
                    f.relRegexes.Add(new Regex("^.*$", RegexOptions.Singleline));
                    if (anchored && root.Length > 0) f.literalRoots.Add(root); else f.allLiteral = false;
                    continue;
                }

                bool hasGlob = p.IndexOfAny(new[] { '*', '?', '[', '{' }) >= 0;
                string body = hasGlob ? GlobBody(p) : Regex.Escape(p);
                string pattern = (anchored ? "^" : "(?:^|/)") + body + "(?:/.*)?$";
                f.relRegexes.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                if (anchored && !hasGlob && root.Length > 0) f.literalRoots.Add(root + "/" + p);
                else f.allLiteral = false;
            }
            return f;
        }

        /// <summary>True when the file / folder (full path + workspace relative path) is matched by any entry.</summary>
        public bool IsMatch(string fullPath, string relPath)
        {
            string rel = NormalizeSlashes(relPath ?? "").TrimStart('/');
            if (rel.StartsWith("./")) rel = rel.Substring(2);
            string full = NormalizeSlashes(fullPath ?? "");
            for (int i = 0; i < relRegexes.Count; i++)
            {
                if (relRegexes[i].IsMatch(rel)) return true;
            }
            for (int i = 0; i < absRegexes.Count; i++)
            {
                if (full.Length > 0 && absRegexes[i].IsMatch(full)) return true;
            }
            for (int i = 0; i < absPrefixes.Count; i++)
            {
                string pre = absPrefixes[i];
                if (string.Equals(full, pre, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(pre + "/", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// When every include entry is a plain folder path (e.g. "./src/app" from Explorer &gt; Find in Folder) the
        /// file walk can start at those folders instead of the whole workspace. Returns null otherwise.
        /// </summary>
        public List<string> GetLiteralRootDirectories()
        {
            if (IsEmpty || !allLiteral || literalRoots.Count == 0) return null;
            List<string> dirs = new List<string>();
            foreach (string r in literalRoots)
            {
                string native = r.Replace('/', Path.DirectorySeparatorChar);
                if (native.Length == 0) native = r;
                if (!Directory.Exists(native)) return null;
                dirs.Add(native);
            }
            return dirs;
        }

        public static string NormalizeSlashes(string p)
        {
            return (p ?? "").Replace('\\', '/');
        }

        private static IEnumerable<string> SplitPatterns(string patterns)
        {
            List<string> parts = new List<string>();
            StringBuilder cur = new StringBuilder();
            int depth = 0;
            foreach (char c in patterns)
            {
                if (c == '{') depth++;
                else if (c == '}' && depth > 0) depth--;
                if (c == ',' && depth == 0)
                {
                    parts.Add(cur.ToString());
                    cur.Length = 0;
                    continue;
                }
                cur.Append(c);
            }
            parts.Add(cur.ToString());
            return parts;
        }

        /// <summary>Converts a glob (without anchors) into a regex body. '/' is the only separator.</summary>
        public static string GlobBody(string glob)
        {
            StringBuilder sb = new StringBuilder();
            int braceDepth = 0;
            int i = 0;
            while (i < glob.Length)
            {
                char c = glob[i];
                if (c == '*')
                {
                    if (i + 1 < glob.Length && glob[i + 1] == '*')
                    {
                        if (i + 2 < glob.Length && glob[i + 2] == '/') { sb.Append("(?:.*/)?"); i += 3; }
                        else { sb.Append(".*"); i += 2; }
                        continue;
                    }
                    sb.Append("[^/]*");
                }
                else if (c == '?') sb.Append("[^/]");
                else if (c == '{') { sb.Append("(?:"); braceDepth++; }
                else if (c == '}' && braceDepth > 0) { sb.Append(")"); braceDepth--; }
                else if (c == ',' && braceDepth > 0) sb.Append("|");
                else if (c == '[')
                {
                    int close = glob.IndexOf(']', i + 1);
                    if (close > i + 1)
                    {
                        string cls = glob.Substring(i + 1, close - i - 1);
                        if (cls.StartsWith("!")) cls = "^" + cls.Substring(1);
                        sb.Append("[").Append(cls.Replace("\\", "\\\\")).Append("]");
                        i = close + 1;
                        continue;
                    }
                    sb.Append("\\[");
                }
                else sb.Append(Regex.Escape(c.ToString()));
                i++;
            }
            while (braceDepth-- > 0) sb.Append(")");
            return sb.ToString();
        }
    }

    public static class WorkspaceSearchEngine
    {
        public static readonly string[] DefaultExcludedFolders = new[] { ".git", "node_modules", "bin", "obj", "dist", "build", "out", ".venv", "__pycache__", ".next", "target", "packages", ".vs" };

        public static readonly HashSet<string> BinaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".pdb", ".zip", ".ico", ".png", ".dat", ".bin", ".obj", ".cache", ".suo", ".vsix", ".nupkg",
            ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".pdf", ".woff", ".woff2", ".ttf", ".otf", ".eot", ".mp3", ".mp4",
            ".wav", ".avi", ".mov", ".tar", ".gz", ".tgz", ".7z", ".rar", ".so", ".dylib", ".class", ".jar", ".pyc", ".icns",
            ".a", ".lib", ".o", ".wasm", ".sqlite", ".db", ".psd", ".tiff", ".heic"
        };

        /// <summary>When true (default) workspace enumeration for search / quick open / indexing honours .gitignore files.</summary>
        public static bool RespectGitIgnore = true;

        public static List<string> EnumerateWorkspaceFiles(string workspaceRoot, IEnumerable<string> excludedFolders = null, int maxFiles = 5000)
        {
            return EnumerateSearchFiles(new[] { workspaceRoot }, workspaceRoot, excludedFolders, null, null, maxFiles, CancellationToken.None);
        }

        /// <summary>
        /// All searchable files under <paramref name="roots"/>, sorted like VS Code's results (path order). Honours excluded
        /// folder names, .gitignore, the "files to exclude" filter (folders are pruned) and the "files to include" filter
        /// (applied to files); known binary extensions are skipped. At most <paramref name="maxFiles"/> files (the first in
        /// path order).
        /// </summary>
        public static List<string> EnumerateSearchFiles(
            IEnumerable<string> roots,
            string workspaceRoot,
            IEnumerable<string> excludedFolders,
            GlobPathFilter include,
            GlobPathFilter exclude,
            int maxFiles,
            CancellationToken ct)
        {
            List<string> results = new List<string>();
            if (roots == null || ct.IsCancellationRequested) return results;
            OrderedWalk walk = new OrderedWalk(roots, workspaceRoot, excludedFolders, include, exclude, ct);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // overlapping roots
            walk.Run(delegate(string f) { if (seen.Add(f)) results.Add(f); return results.Count < maxFiles; });
            // Each root is already in path order; sorting also orders several roots like one list.
            results.Sort(ComparePathsForResults);
            return results;
        }

        /// <summary>
        /// Find in Files over a folder walk: <see cref="EnumerateSearchFiles"/> + <see cref="Search"/> overlapped, so files
        /// are searched while later folders are still being listed. Results stream through <paramref name="onFileMatches"/>
        /// in the same path order as the two-step version. <paramref name="extraFiles"/> (open editors outside every root)
        /// are searched after the walk.
        /// </summary>
        public static WorkspaceSearchResult SearchWorkspace(
            IEnumerable<string> roots,
            string workspaceRoot,
            IEnumerable<string> excludedFolders,
            GlobPathFilter include,
            GlobPathFilter exclude,
            int maxFiles,
            IEnumerable<string> extraFiles,
            string query,
            WorkspaceSearchOptions options,
            CancellationToken ct,
            Action<List<WorkspaceSearchMatch>> onFileMatches)
        {
            WorkspaceSearchResult early = new WorkspaceSearchResult();
            if (string.IsNullOrEmpty(query)) return early;
            string err;
            CompileSearchRegex(query, options ?? new WorkspaceSearchOptions(), out err);
            if (err != null) { early.Error = err; return early; }

            List<string> rootList = new List<string>();
            if (roots != null) rootList.AddRange(roots);
            rootList.Sort(ComparePathsForResults);
            List<string> extras = extraFiles == null ? new List<string>() : new List<string>(extraFiles);

            using (CancellationTokenSource walkCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (System.Collections.Concurrent.BlockingCollection<string> queue = new System.Collections.Concurrent.BlockingCollection<string>())
            {
                CancellationToken walkToken = walkCts.Token;
                Task producer = Task.Factory.StartNew(delegate
                {
                    try
                    {
                        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        int count = 0;
                        OrderedWalk walk = new OrderedWalk(rootList, workspaceRoot, excludedFolders, include, exclude, walkToken);
                        walk.Threads = Math.Max(1, WalkParallelism / 2);
                        walk.Run(delegate(string f)
                        {
                            if (!seen.Add(f)) return true;
                            queue.Add(f);
                            return ++count < maxFiles;
                        });
                        foreach (string f in extras)
                            if (!walkToken.IsCancellationRequested && !string.IsNullOrEmpty(f) && seen.Add(f)) queue.Add(f);
                    }
                    catch (OperationCanceledException) { }
                    catch (InvalidOperationException) { }
                    finally
                    {
                        try { queue.CompleteAdding(); } catch { }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                WorkspaceSearchResult result;
                try
                {
                    result = SearchCore(workspaceRoot, delegate(List<string> batch, int max)
                    {
                        string first;
                        try { if (!queue.TryTake(out first, Timeout.Infinite, ct)) return false; }
                        catch (OperationCanceledException) { return false; }
                        batch.Add(first);
                        string more;
                        while (batch.Count < max && queue.TryTake(out more)) batch.Add(more);
                        return true;
                    }, query, options, ct, onFileMatches);
                }
                finally
                {
                    walkCts.Cancel(); // the search may stop early (result limit / cancel): stop listing folders too
                    try { producer.Wait(); } catch { }
                }
                if (ct.IsCancellationRequested) result.Cancelled = true;
                return result;
            }
        }

        /// <summary>
        /// Depth-first walk in result (path) order with folders listed ahead of it by helper threads: entries of a folder
        /// are sorted by name, folders as "name/", which is exactly the order of the full-path sort. The walking thread
        /// lists a folder itself when no helper has reached it yet, so it never waits on queue order.
        /// </summary>
        private sealed class OrderedWalk
        {
            private sealed class Node
            {
                public string Path;
                public int Depth;
                public int State; // 0 = pending, 1 = being listed, 2 = listed
                public readonly ManualResetEventSlim Listed = new ManualResetEventSlim(false);
                public List<object> Entries; // string = file, Node = folder, in path order
            }

            private readonly List<string> roots = new List<string>();
            private readonly string workspaceRoot;
            private readonly WorkspaceIgnoreRules ignoreRules;
            private readonly GlobPathFilter include, exclude;
            private readonly bool hasInclude, hasExclude;
            private readonly CancellationToken ct;
            private readonly System.Collections.Concurrent.BlockingCollection<Node> prefetch = new System.Collections.Concurrent.BlockingCollection<Node>();
            private volatile bool stopped;
            /// <summary>Total threads listing folders, including the walking thread.</summary>
            public int Threads = WalkParallelism;

            public OrderedWalk(IEnumerable<string> roots, string workspaceRoot, IEnumerable<string> excludedFolders,
                GlobPathFilter include, GlobPathFilter exclude, CancellationToken ct)
            {
                HashSet<string> seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string r in roots)
                {
                    if (string.IsNullOrEmpty(r)) continue;
                    string full;
                    try { full = System.IO.Path.GetFullPath(r); } catch { continue; }
                    if (Directory.Exists(full) && seenRoots.Add(full)) this.roots.Add(full);
                }
                // Excluded folder names + .gitignore (VS Code: files.exclude / search.exclude + search.useIgnoreFiles).
                string rulesRoot = workspaceRoot;
                if (string.IsNullOrEmpty(rulesRoot) && this.roots.Count > 0) rulesRoot = this.roots[0];
                this.workspaceRoot = workspaceRoot;
                ignoreRules = new WorkspaceIgnoreRules(rulesRoot, excludedFolders ?? DefaultExcludedFolders, RespectGitIgnore);
                this.include = include;
                this.exclude = exclude;
                hasInclude = include != null && !include.IsEmpty;
                hasExclude = exclude != null && !exclude.IsEmpty;
                this.ct = ct;
            }

            /// <summary>Calls <paramref name="emit"/> for each file in path order until it returns false or the walk ends.</summary>
            public void Run(Func<string, bool> emit)
            {
                if (roots.Count == 0) return;
                int helpers = Math.Max(0, Threads - 1);
                List<Thread> threads = new List<Thread>();
                for (int i = 0; i < helpers; i++)
                {
                    Thread t = new Thread(HelperLoop);
                    t.IsBackground = true;
                    t.Name = "codeLess search walk";
                    t.Start();
                    threads.Add(t);
                }
                try
                {
                    foreach (string r in roots)
                    {
                        if (stopped || ct.IsCancellationRequested) break;
                        Node n = new Node();
                        n.Path = r;
                        Visit(n, emit);
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    stopped = true;
                    try { prefetch.CompleteAdding(); } catch { }
                    foreach (Thread t in threads) t.Join();
                    prefetch.Dispose();
                }
            }

            private void HelperLoop()
            {
                try
                {
                    foreach (Node n in prefetch.GetConsumingEnumerable())
                    {
                        if (stopped || ct.IsCancellationRequested) break;
                        if (Interlocked.CompareExchange(ref n.State, 1, 0) == 0) List(n);
                    }
                }
                catch { }
            }

            private void Visit(Node n, Func<string, bool> emit)
            {
                if (Interlocked.CompareExchange(ref n.State, 1, 0) == 0) List(n);
                else n.Listed.Wait(ct);
                List<object> entries = n.Entries;
                n.Entries = null; // visited once: let the listing go
                if (entries == null) return;
                foreach (object e in entries)
                {
                    if (stopped || ct.IsCancellationRequested) return;
                    string file = e as string;
                    if (file != null)
                    {
                        if (!emit(file)) { stopped = true; return; }
                    }
                    else Visit((Node)e, emit);
                }
            }

            private void List(Node n)
            {
                List<KeyValuePair<string, object>> keyed = new List<KeyValuePair<string, object>>();
                try
                {
                    List<string> rawFiles = new List<string>();
                    List<string> rawDirs = new List<string>();
                    ListDirectory(n.Path, rawFiles, rawDirs);
                    foreach (string file in rawFiles)
                    {
                        if (ignoreRules.IsIgnoredFile(file)) continue;
                        if (hasInclude || hasExclude)
                        {
                            string rel = GetRelative(workspaceRoot, file);
                            if (hasExclude && exclude.IsMatch(file, rel)) continue;
                            if (hasInclude && !include.IsMatch(file, rel)) continue;
                        }
                        keyed.Add(new KeyValuePair<string, object>(System.IO.Path.GetFileName(file), file));
                    }
                    if (n.Depth < WorkspaceIgnoreRules.MaxWalkDepth)
                    {
                        foreach (string sub in rawDirs)
                        {
                            string name = System.IO.Path.GetFileName(sub);
                            if (string.IsNullOrEmpty(name) || ignoreRules.IsExcludedDirectory(sub)) continue;
                            if (hasExclude && exclude.IsMatch(sub, GetRelative(workspaceRoot, sub))) continue;
                            Node child = new Node();
                            child.Path = sub;
                            child.Depth = n.Depth + 1;
                            keyed.Add(new KeyValuePair<string, object>(name + "/", child));
                        }
                    }
                    keyed.Sort(delegate(KeyValuePair<string, object> a, KeyValuePair<string, object> b)
                    {
                        return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
                    });
                }
                catch { }
                List<object> entries = new List<object>(keyed.Count);
                foreach (KeyValuePair<string, object> kv in keyed) entries.Add(kv.Value);
                n.Entries = entries;
                Volatile.Write(ref n.State, 2);
                n.Listed.Set();
                if (stopped) return;
                foreach (KeyValuePair<string, object> kv in keyed)
                {
                    Node child = kv.Value as Node;
                    if (child == null) continue;
                    try { prefetch.Add(child); } catch { return; } // walk finished
                }
            }
        }

        /// <summary>
        /// Threads listing folders for <see cref="EnumerateSearchFiles"/> (1 = sequential). <see cref="SearchWorkspace"/> uses
        /// half as many, since its file readers compete for the same file-system calls (measured on a 38k-file repository).
        /// </summary>
        public static int WalkParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount));

        /// <summary>Lists one folder in a single pass: files and sub-folders (symlinked folders count as folders, as before).</summary>
        private static void ListDirectory(string dir, List<string> files, List<string> dirs)
        {
#if NET8_0_OR_GREATER
            EnumerationOptions eo = new EnumerationOptions();
            eo.IgnoreInaccessible = true;
            eo.AttributesToSkip = 0;
            eo.RecurseSubdirectories = false;
            System.IO.Enumeration.FileSystemEnumerable<KeyValuePair<string, bool>> en =
                new System.IO.Enumeration.FileSystemEnumerable<KeyValuePair<string, bool>>(dir,
                    (ref System.IO.Enumeration.FileSystemEntry e) => new KeyValuePair<string, bool>(e.ToFullPath(), e.IsDirectory), eo);
            foreach (KeyValuePair<string, bool> kv in en)
            {
                if (kv.Value) dirs.Add(kv.Key); else files.Add(kv.Key);
            }
#else
            foreach (FileSystemInfo e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if ((e.Attributes & FileAttributes.Directory) != 0) dirs.Add(e.FullName); else files.Add(e.FullName);
            }
#endif
        }

        private static int ComparePathsForResults(string a, string b)
        {
            return string.Compare(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }

        private static string GetRelative(string workspaceRoot, string fullPath)
        {
            if (string.IsNullOrEmpty(workspaceRoot)) return Path.GetFileName(fullPath);
            string root = workspaceRoot.TrimEnd('\\', '/');
            if (fullPath.Length > root.Length + 1 && fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                (fullPath[root.Length] == '/' || fullPath[root.Length] == '\\'))
                return fullPath.Substring(root.Length + 1).Replace('\\', '/');
            return fullPath.Replace('\\', '/');
        }

        /// <summary>
        /// Builds the line regex for whole-word / regex searches. Returns null (and no error) for plain substring
        /// searches, which use the faster ordinal IndexOf path.
        /// </summary>
        public static Regex CompileSearchRegex(string query, WorkspaceSearchOptions options, out string errorMessage)
        {
            errorMessage = null;
            if (string.IsNullOrEmpty(query)) return null;
            if (options == null) options = new WorkspaceSearchOptions();

            if (!options.UseRegex && !options.WholeWord)
                return null;

            try
            {
                return new Regex(BuildPattern(query, options), BuildRegexOptions(options), TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return null;
            }
        }

        private static string BuildPattern(string query, WorkspaceSearchOptions options)
        {
            string pattern = options.UseRegex ? query : Regex.Escape(query);
            // VS Code whole-word rule: a match edge is valid when the neighbouring character is not a word character OR
            // the match itself starts / ends with a separator ("foo(" matches in "foo(x)", "->x" in "a->x")
            if (options.WholeWord) pattern = WholeWordPattern(pattern);
            return pattern;
        }

        /// <summary>Wraps a regex so it only matches whole words (VS Code rule, see <see cref="BuildPattern"/>).</summary>
        public static string WholeWordPattern(string inner)
        {
            return @"(?:(?<!\w)|(?=\W))(?:" + inner + @")(?:(?!\w)|(?<=\W))";
        }

        private static RegexOptions BuildRegexOptions(WorkspaceSearchOptions options)
        {
            RegexOptions rxOpts = RegexOptions.CultureInvariant;
            if (!options.CaseSensitive) rxOpts |= RegexOptions.IgnoreCase;
            return rxOpts;
        }

        /// <summary>Back-compat wrapper returning the flat match list.</summary>
        public static List<WorkspaceSearchMatch> SearchFiles(
            string workspaceRoot,
            IEnumerable<string> files,
            string query,
            WorkspaceSearchOptions options = null,
            CancellationToken ct = default(CancellationToken),
            Action<WorkspaceSearchMatch> onMatchFound = null)
        {
            Action<List<WorkspaceSearchMatch>> perFile = null;
            if (onMatchFound != null)
            {
                perFile = delegate(List<WorkspaceSearchMatch> list)
                {
                    foreach (WorkspaceSearchMatch m in list) onMatchFound(m);
                };
            }
            return Search(workspaceRoot, files, query, options, ct, perFile).Matches;
        }

        /// <summary>
        /// Searches <paramref name="files"/> line by line and reports every match occurrence (column + length) so a click
        /// can select the exact range. <paramref name="onFileMatches"/> is invoked once per file that has matches
        /// (from the calling thread) which lets the UI stream grouped results while a background search runs.
        /// </summary>
        public static WorkspaceSearchResult Search(
            string workspaceRoot,
            IEnumerable<string> files,
            string query,
            WorkspaceSearchOptions options,
            CancellationToken ct,
            Action<List<WorkspaceSearchMatch>> onFileMatches)
        {
            if (string.IsNullOrEmpty(query) || files == null)
                return new WorkspaceSearchResult();
            IList<string> list = files as IList<string>;
            if (list == null) list = new List<string>(files);
            int next = 0;
            return SearchCore(workspaceRoot, delegate(List<string> batch, int max)
            {
                if (next >= list.Count) return false;
                int end = Math.Min(list.Count, next + max);
                for (; next < end; next++) batch.Add(list[next]);
                return true;
            }, query, options, ct, onFileMatches);
        }

        /// <summary>Search over files pulled in batches from <paramref name="nextBatch"/> (fills the list; false = no more files).</summary>
        private static WorkspaceSearchResult SearchCore(
            string workspaceRoot,
            Func<List<string>, int, bool> nextBatch,
            string query,
            WorkspaceSearchOptions options,
            CancellationToken ct,
            Action<List<WorkspaceSearchMatch>> onFileMatches)
        {
            WorkspaceSearchResult result = new WorkspaceSearchResult();
            if (string.IsNullOrEmpty(query))
                return result;

            if (options == null) options = new WorkspaceSearchOptions();
            string regexErr;
            Regex rx = CompileSearchRegex(query, options, out regexErr);
            if (regexErr != null)
            {
                result.Error = regexErr;
                return result;
            }

            StringComparison cmp = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            // Literal needle usable to reject a whole file cheaply (plain and whole-word searches).
            string quickRejectNeedle = options.UseRegex ? null : query;
            ByteNeedle byteNeedle = quickRejectNeedle != null ? ByteNeedle.Create(quickRejectNeedle, options.CaseSensitive) : null;
            int maxResults = options.MaxResults > 0 ? options.MaxResults : 10000;

            // Files are read and scanned in parallel batches (I/O bound on many small files) and merged in input order,
            // so results and onFileMatches callbacks keep the same deterministic order as a sequential scan.
            int batchSize = SearchParallelism > 1 ? 256 : 64;
            List<string> fileList = new List<string>(batchSize);
            while (true)
            {
                if (ct.IsCancellationRequested) { result.Cancelled = true; break; }
                fileList.Clear();
                if (!nextBatch(fileList, batchSize) || fileList.Count == 0) break;
                int n = fileList.Count;
                FileScanResult[] slots = new FileScanResult[n];
                int remaining = maxResults - result.Matches.Count;
                int baseIndex = 0;
                WorkspaceSearchOptions opts = options;
                if (SearchParallelism <= 1 || n == 1)
                {
                    for (int k = 0; k < n; k++)
                        slots[k] = ScanOneFile(fileList[baseIndex + k], workspaceRoot, query, rx, cmp, quickRejectNeedle, byteNeedle, opts, remaining, ct);
                }
                else
                {
                    ParallelOptions po = new ParallelOptions();
                    po.MaxDegreeOfParallelism = SearchParallelism;
                    System.Threading.Tasks.Parallel.For(0, n, po, delegate (int k)
                    {
                        slots[k] = ScanOneFile(fileList[baseIndex + k], workspaceRoot, query, rx, cmp, quickRejectNeedle, byteNeedle, opts, remaining, ct);
                    });
                }
                bool stop = false;
                for (int k = 0; k < n; k++)
                {
                    FileScanResult fr = slots[k];
                    if (fr == null) continue;
                    if (fr.Searched) result.FilesSearched++;
                    if (fr.Cancelled) result.Cancelled = true;
                    List<WorkspaceSearchMatch> fileMatches = fr.Matches;
                    if (fileMatches != null && fileMatches.Count > 0)
                    {
                        int room = maxResults - result.Matches.Count;
                        if (fileMatches.Count > room) { fileMatches = fileMatches.GetRange(0, Math.Max(0, room)); stop = true; }
                        if (fileMatches.Count > 0)
                        {
                            result.FilesMatched++;
                            result.Matches.AddRange(fileMatches);
                            if (onFileMatches != null) onFileMatches(fileMatches);
                        }
                    }
                    if (fr.HitLimit || result.Matches.Count >= maxResults) stop = true;
                    if (stop) break;
                }
                if (stop)
                {
                    result.Truncated = true;
                    break;
                }
                if (result.Cancelled) break;
            }
            return result;
        }

        /// <summary>Degree of parallelism for Find in Files (file reads + scanning). 1 = sequential.</summary>
        public static int SearchParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount));

        private sealed class FileScanResult
        {
            public bool Searched;
            public bool Cancelled;
            public bool HitLimit;
            public List<WorkspaceSearchMatch> Matches;
        }

        private static FileScanResult ScanOneFile(string fp, string workspaceRoot, string query, Regex rx, StringComparison cmp,
            string quickRejectNeedle, ByteNeedle byteNeedle, WorkspaceSearchOptions options, int maxMatches, CancellationToken ct)
        {
            FileScanResult fr = new FileScanResult();
            if (ct.IsCancellationRequested) { fr.Cancelled = true; return fr; }
            string text = null;
            try
            {
                string overrideText;
                if (options.ContentOverrides != null && options.ContentOverrides.TryGetValue(fp, out overrideText) && overrideText != null)
                {
                    text = overrideText;
                }
                else
                {
                    // Read into a per-thread buffer and reject files without the needle on the raw bytes: most files of a
                    // workspace do not match, and decoding each one to UTF-16 first was most of the search time.
                    int len;
                    byte[] bytes = ReadFileIntoThreadBuffer(fp, options.MaxFileSizeBytes, out len);
                    if (bytes == null) return fr;
                    int textStart;
                    Encoding enc = DetectSearchEncoding(bytes, len, out textStart);
                    if (enc == null) return fr; // binary
                    if (byteNeedle != null && enc is UTF8Encoding && !byteNeedle.MayMatch(bytes, textStart, len - textStart))
                    {
                        fr.Searched = true;
                        return fr;
                    }
                    text = enc.GetString(bytes, textStart, len - textStart);
                }
            }
            catch { text = null; }
            if (text == null) return fr;
            fr.Searched = true;

            if (quickRejectNeedle != null && text.IndexOf(quickRejectNeedle, cmp) < 0)
                return fr;

            List<WorkspaceSearchMatch> fileMatches = new List<WorkspaceSearchMatch>();
            fr.Matches = fileMatches;
            string rel = GetRelative(workspaceRoot, fp);
            int lineNo = 0;
            int pos = 0;
            bool stop = false;
            try
            {
                while (pos <= text.Length && !stop)
                {
                    if ((lineNo & 255) == 0 && ct.IsCancellationRequested) { fr.Cancelled = true; break; }
                    int nl = text.IndexOf('\n', pos);
                    int end = nl < 0 ? text.Length : nl;
                    int lineEnd = (end > pos && text[end - 1] == '\r') ? end - 1 : end;
                    string line = text.Substring(pos, lineEnd - pos);
                    lineNo++;

                    if (rx != null)
                    {
                        Match m = rx.Match(line);
                        while (m.Success)
                        {
                            if (m.Length > 0)
                            {
                                fileMatches.Add(BuildMatch(fp, rel, lineNo, line, m.Index, m.Length));
                                if (fileMatches.Count >= maxMatches) { stop = true; fr.HitLimit = true; break; }
                            }
                            m = m.NextMatch();
                        }
                    }
                    else
                    {
                        int idx = line.IndexOf(query, 0, cmp);
                        while (idx >= 0)
                        {
                            fileMatches.Add(BuildMatch(fp, rel, lineNo, line, idx, query.Length));
                            if (fileMatches.Count >= maxMatches) { stop = true; fr.HitLimit = true; break; }
                            int next = idx + Math.Max(1, query.Length);
                            if (next >= line.Length) break;
                            idx = line.IndexOf(query, next, cmp);
                        }
                    }

                    if (nl < 0) break;
                    pos = nl + 1;
                }
            }
            catch (RegexMatchTimeoutException) { }
            return fr;
        }

        private static WorkspaceSearchMatch BuildMatch(string fp, string rel, int lineNo, string line, int idx, int len)
        {
            int lead = 0;
            while (lead < line.Length && (line[lead] == ' ' || line[lead] == '\t')) lead++;
            if (lead > idx) lead = idx;
            int start = Math.Max(lead, idx - 40);
            // Do not cut a surrogate pair in half.
            if (start > lead && start < line.Length && char.IsLowSurrogate(line[start])) start--;
            string prefix = start > lead ? "…" : "";
            string body = line.Substring(start);
            int maxLen = Math.Max(160, (idx - start) + len + 40);
            if (body.Length > maxLen)
            {
                int cut = maxLen;
                if (cut > 0 && char.IsHighSurrogate(body[cut - 1])) cut--;
                body = body.Substring(0, cut) + "…";
            }
            string preview = (prefix + body).TrimEnd();
            int pStart = prefix.Length + (idx - start);
            int pLen = Math.Max(0, Math.Min(len, preview.Length - pStart));

            WorkspaceSearchMatch match = new WorkspaceSearchMatch();
            match.FilePath = fp;
            match.RelativePath = rel;
            match.LineNumber = lineNo;
            match.Column = idx + 1;
            match.MatchLength = len;
            match.LinePreview = preview;
            match.PreviewMatchStart = Math.Max(0, Math.Min(pStart, preview.Length));
            match.PreviewMatchLength = pLen;
            return match;
        }

        [ThreadStatic] private static byte[] threadReadBuffer;

        /// <summary>
        /// Reads <paramref name="path"/> into this thread's reusable buffer (no per-file array). Returns null when the file
        /// is missing, unreadable or larger than <paramref name="maxBytes"/>; the buffer is only valid until the next call.
        /// </summary>
        internal static byte[] ReadFileIntoThreadBuffer(string path, long maxBytes, out int length)
        {
            length = 0;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
            {
                long size = fs.Length;
                if (size > maxBytes || size > int.MaxValue) return null;
                byte[] buf = threadReadBuffer;
                if (buf == null || buf.Length < size)
                {
                    long cap = Math.Max(size, 64 * 1024);
                    if (buf != null && size <= 256 * 1024) cap = Math.Max(cap, Math.Min((long)buf.Length * 2, 256 * 1024));
                    buf = new byte[cap];
                    // Keep at most 256 KB per worker thread (most source files fit); bigger files get a one-off array.
                    if (cap <= 256 * 1024) threadReadBuffer = buf;
                }
                int total = 0;
                while (total < size)
                {
                    int n = fs.Read(buf, total, (int)size - total);
                    if (n <= 0) break;
                    total += n;
                }
                length = total;
                return buf;
            }
        }

        /// <summary>Text encoding for search: UTF-16 by BOM, otherwise UTF-8 (BOM skipped); null for binary (NUL bytes).</summary>
        internal static Encoding DetectSearchEncoding(byte[] bytes, int len, out int textStart)
        {
            textStart = 0;
            if (len >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { textStart = 2; return Encoding.Unicode; }
            if (len >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { textStart = 2; return Encoding.BigEndianUnicode; }
            int probe = Math.Min(len, 8000);
#if NET8_0_OR_GREATER
            if (new ReadOnlySpan<byte>(bytes, 0, probe).IndexOf((byte)0) >= 0) return null;
#else
            if (Array.IndexOf(bytes, (byte)0, 0, probe) >= 0) return null;
#endif
            if (len >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) textStart = 3;
            return Utf8Decoder;
        }

        private static readonly Encoding Utf8Decoder = new UTF8Encoding(false);

        /// <summary>
        /// Byte-level pre-filter for literal searches on UTF-8 text. <see cref="MayMatch"/> returning false proves the decoded
        /// text has no match (same Ordinal / OrdinalIgnoreCase semantics); true means "decode and search properly".
        /// </summary>
        internal sealed class ByteNeedle
        {
            private byte[] exact;      // UTF-8 bytes (case-sensitive)
            private byte[] lower;      // ASCII-lowercased bytes (case-insensitive, ASCII needle)
            private byte[] upper;
            private bool foldsFromNonAscii; // needle has i/s, which U+0131 / U+017F also match under OrdinalIgnoreCase

            public static ByteNeedle Create(string needle, bool caseSensitive)
            {
                if (string.IsNullOrEmpty(needle) || needle.IndexOf('\uFFFD') >= 0) return null;
                ByteNeedle n = new ByteNeedle();
                if (caseSensitive)
                {
                    n.exact = new UTF8Encoding(false).GetBytes(needle);
                    return n;
                }
                foreach (char c in needle) if (c > 0x7F) return null; // non-ASCII + ignore case: no byte shortcut
                n.lower = new byte[needle.Length];
                n.upper = new byte[needle.Length];
                for (int i = 0; i < needle.Length; i++)
                {
                    char c = needle[i];
                    n.lower[i] = (byte)char.ToLowerInvariant(c);
                    n.upper[i] = (byte)char.ToUpperInvariant(c);
                    if (c == 'i' || c == 'I' || c == 's' || c == 'S') n.foldsFromNonAscii = true;
                }
                return n;
            }

            public bool MayMatch(byte[] b, int start, int count)
            {
                if (exact != null) return IndexOfExact(b, start, count, exact) >= 0;
                if (IndexOfIgnoreAsciiCase(b, start, count) >= 0) return true;
                return foldsFromNonAscii && HasNonAscii(b, start, count);
            }

            private static int IndexOfExact(byte[] b, int start, int count, byte[] n)
            {
#if NET8_0_OR_GREATER
                int r = new ReadOnlySpan<byte>(b, start, count).IndexOf(n);
                return r < 0 ? -1 : start + r;
#else
                int last = start + count - n.Length;
                byte f = n[0];
                for (int i = start; i <= last; i++)
                {
                    i = Array.IndexOf(b, f, i, last - i + 1);
                    if (i < 0) return -1;
                    int k = 1;
                    while (k < n.Length && b[i + k] == n[k]) k++;
                    if (k == n.Length) return i;
                }
                return -1;
#endif
            }

            private int IndexOfIgnoreAsciiCase(byte[] b, int start, int count)
            {
                int m = lower.Length;
                int end = start + count;
                int last = end - m;
                byte l0 = lower[0], u0 = upper[0];
                int i = start;
                while (i <= last)
                {
#if NET8_0_OR_GREATER
                    int r = l0 == u0 ? new ReadOnlySpan<byte>(b, i, last - i + 1).IndexOf(l0)
                                     : new ReadOnlySpan<byte>(b, i, last - i + 1).IndexOfAny(l0, u0);
                    if (r < 0) return -1;
                    i += r;
#else
                    while (i <= last && b[i] != l0 && b[i] != u0) i++;
                    if (i > last) return -1;
#endif
                    int k = 1;
                    while (k < m && (b[i + k] == lower[k] || b[i + k] == upper[k])) k++;
                    if (k == m) return i;
                    i++;
                }
                return -1;
            }

            private static bool HasNonAscii(byte[] b, int start, int count)
            {
#if NET8_0_OR_GREATER
                return new ReadOnlySpan<byte>(b, start, count).IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0;
#else
                int end = start + count;
                for (int i = start; i < end; i++) if (b[i] >= 0x80) return true;
                return false;
#endif
            }
        }

        /// <summary>Reads a text file for searching; returns null for binary content (NUL bytes without a UTF-16 BOM).</summary>
        public static string ReadTextFileForSearch(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            int probe = Math.Min(bytes.Length, 8000);
            for (int i = 0; i < probe; i++)
            {
                if (bytes[i] == 0) return null;
            }
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// Regex used by Replace All. It is applied line by line (see <see cref="ReplaceInText"/>), exactly like the search,
        /// so ^ / $ / \s / [^x] / lookarounds can never see or consume a line break the results list did not show.
        /// </summary>
        public static Regex BuildReplaceRegex(string query, WorkspaceSearchOptions options, out string errorMessage)
        {
            errorMessage = null;
            if (string.IsNullOrEmpty(query)) return null;
            if (options == null) options = new WorkspaceSearchOptions();
            try
            {
                return new Regex(BuildPattern(query, options), BuildRegexOptions(options), TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return null;
            }
        }

        /// <summary>In plain-text mode the replacement must be literal: '$' is escaped so "$1", "$&amp;", "$$" are not substitutions.</summary>
        public static string PrepareReplacementText(string replacementText, bool useRegex)
        {
            string rep = replacementText ?? "";
            if (!useRegex) rep = rep.Replace("$", "$$");
            return rep;
        }

        /// <summary>
        /// Applies the replacement to in-memory text. Returns the input unchanged when nothing matched.
        /// The regex runs on each line separately (line content without its "\n" / "\r\n" terminator) and zero-length
        /// matches are skipped - the same semantics as the search (<see cref="ScanOneFile"/>), so the number of replaced
        /// matches always equals the number of results the user previewed and line breaks are never removed or joined.
        /// </summary>
        public static string ReplaceInText(string text, Regex rx, string preparedReplacement, out int replacedCount)
        {
            replacedCount = 0;
            if (string.IsNullOrEmpty(text) || rx == null) return text;
            int count = 0;
            string rep = preparedReplacement ?? "";
            StringBuilder sb = null;
            int pos = 0;
            int copiedUpTo = 0;
            try
            {
                while (pos <= text.Length)
                {
                    int nl = text.IndexOf('\n', pos);
                    int end = nl < 0 ? text.Length : nl;
                    int lineEnd = (end > pos && text[end - 1] == '\r') ? end - 1 : end;
                    string line = text.Substring(pos, lineEnd - pos);
                    int lineCount = 0;
                    string replaced = rx.Replace(line, delegate(Match m)
                    {
                        if (m.Length == 0) return m.Value;
                        lineCount++;
                        return m.Result(rep);
                    });
                    if (lineCount > 0)
                    {
                        if (sb == null) sb = new StringBuilder(text.Length + 64);
                        sb.Append(text, copiedUpTo, pos - copiedUpTo);
                        sb.Append(replaced);
                        copiedUpTo = lineEnd;
                        count += lineCount;
                    }
                    if (nl < 0) break;
                    pos = nl + 1;
                }
            }
            catch (RegexMatchTimeoutException) { return text; }
            if (count == 0 || sb == null) return text;
            sb.Append(text, copiedUpTo, text.Length - copiedUpTo);
            replacedCount = count;
            return sb.ToString();
        }

        /// <summary>
        /// Replacement text for one find-widget match at (<paramref name="col"/>, <paramref name="len"/>) of
        /// <paramref name="line"/>. In regex mode the match is re-run at that position on the whole line (so lookbehinds keep
        /// their context) and $1 / ${name} / $&amp; are expanded like VS Code; plain mode returns the text literally.
        /// </summary>
        public static string ExpandReplacementAt(string line, Regex rx, int col, int len, string replacement, bool useRegex)
        {
            string rep = replacement ?? "";
            if (!useRegex || rx == null || line == null || col < 0 || col > line.Length) return rep;
            try
            {
                Match m = rx.Match(line, col);
                while (m.Success && m.Index < col) m = m.NextMatch();
                if (m.Success && m.Index == col && m.Length == len)
                {
                    string normRep = NormalizeNumberedCaptures(rep, m.Groups.Count);
                    return m.Result(normRep);
                }
            }
            catch (RegexMatchTimeoutException) { }
            catch (ArgumentException) { }
            return rep;
        }

        /// <summary>
        /// VS Code replacePattern parity: when a 2-digit capture $nn exceeds the regex's group count but the 1-digit
        /// capture $n exists (e.g. "$20" with 2 groups -> group $2 followed by literal '0'), disambiguates to "${n}d".
        /// </summary>
        private static string NormalizeNumberedCaptures(string rep, int groupCount)
        {
            if (string.IsNullOrEmpty(rep) || rep.IndexOf('$') < 0) return rep;
            StringBuilder sb = new StringBuilder(rep.Length + 4);
            for (int i = 0; i < rep.Length; i++)
            {
                char c = rep[i];
                if (c == '$' && i + 1 < rep.Length)
                {
                    char next = rep[i + 1];
                    if (next == '$')
                    {
                        sb.Append("$$");
                        i++;
                        continue;
                    }
                    if (next >= '1' && next <= '9' && i + 2 < rep.Length && rep[i + 2] >= '0' && rep[i + 2] <= '9')
                    {
                        int twoDigit = (next - '0') * 10 + (rep[i + 2] - '0');
                        int oneDigit = next - '0';
                        if (twoDigit >= groupCount && oneDigit < groupCount)
                        {
                            sb.Append("${").Append(next).Append('}').Append(rep[i + 2]);
                            i += 2;
                            continue;
                        }
                    }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Counts the matches <see cref="ReplaceInText"/> would replace (same per-line semantics as the search).</summary>
        public static int CountReplaceableMatches(string text, Regex rx)
        {
            if (string.IsNullOrEmpty(text) || rx == null) return 0;
            int n;
            ReplaceInText(text, rx, "", out n);
            return n;
        }

        public static Dictionary<string, string> ReplaceInFiles(
            IEnumerable<string> files,
            string query,
            string replacementText,
            WorkspaceSearchOptions options = null)
        {
            Dictionary<string, string> updatedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query) || files == null)
                return updatedFiles;

            if (options == null) options = new WorkspaceSearchOptions();
            string err;
            Regex rx = BuildReplaceRegex(query, options, out err);
            if (rx == null) return updatedFiles;
            string rep = PrepareReplacementText(replacementText, options.UseRegex);

            foreach (string fp in files)
            {
                try
                {
                    FileInfo fi = new FileInfo(fp);
                    if (!fi.Exists || fi.Length > options.MaxFileSizeBytes) continue;
                    Encoding fEnc;
                    bool fBom;
                    string fEol;
                    bool fFinalNl;
                    string raw = EditorTabBuffer.ReadFilePreservingMetadata(fp, out fEnc, out fBom, out fEol, out fFinalNl);
                    if (raw.IndexOf('\0') >= 0) continue;
                    int n;
                    string next = ReplaceInText(raw, rx, rep, out n);
                    if (n > 0 && !string.Equals(next, raw, StringComparison.Ordinal))
                    {
                        EditorTabBuffer.WriteFilePreservingMetadata(fp, next, fEnc, fBom, fEol, fFinalNl);
                        string written = EditorTabBuffer.ReadFilePreservingMetadata(fp, out fEnc, out fBom, out fEol, out fFinalNl);
                        updatedFiles[fp] = written;
                    }
                }
                catch { }
            }
            return updatedFiles;
        }

        /// <summary>
        /// Checks whether a file touched by Replace in Files has been modified on disk or in an open editor since
        /// the replacement was applied. Undo must never overwrite a file that changed after the replace.
        /// </summary>
        public static bool HasFileChangedSinceReplace(WorkspaceReplaceUndoEntry entry, EditorTabBuffer openTab)
        {
            if (entry == null) return true;
            if (entry.TouchedDisk)
            {
                if (string.IsNullOrEmpty(entry.FilePath) || !File.Exists(entry.FilePath))
                    return true;
                try
                {
                    Encoding cEnc;
                    bool cBom;
                    string cEol;
                    bool cNl;
                    string currentDisk = EditorTabBuffer.ReadFilePreservingMetadata(entry.FilePath, out cEnc, out cBom, out cEol, out cNl);
                    if (entry.PostDiskRaw != null && !string.Equals(currentDisk, entry.PostDiskRaw, StringComparison.Ordinal))
                        return true;
                }
                catch
                {
                    return true;
                }
                if (openTab != null && !entry.WasDirty && openTab.IsDirty)
                    return true;
                if (openTab != null && entry.PostOpenContent != null && !string.Equals(openTab.Content ?? "", entry.PostOpenContent, StringComparison.Ordinal))
                    return true;
                return false;
            }
            if (openTab != null && entry.PostOpenContent != null && !string.Equals(openTab.Content ?? "", entry.PostOpenContent, StringComparison.Ordinal))
                return true;
            return false;
        }

        /// <summary>
        /// Splits a Quick Open query such as "MainWindow.cs:120:5" into the file part and an optional 1-based line /
        /// column (VS Code "file:line:col" syntax). Returns the query unchanged when there is no numeric suffix.
        /// </summary>
        public static string SplitQuickOpenLineSuffix(string query, out int line, out int column)
        {
            line = 0;
            column = 0;
            if (string.IsNullOrEmpty(query)) return query ?? "";
            Match m = Regex.Match(query, @"^(?<f>.*?)[:(](?<l>\d+)(?:[:,](?<c>\d+))?\)?\s*$");
            if (!m.Success || m.Groups["f"].Value.Trim().Length == 0) return query;
            int.TryParse(m.Groups["l"].Value, out line);
            if (m.Groups["c"].Success) int.TryParse(m.Groups["c"].Value, out column);
            return m.Groups["f"].Value.Trim();
        }

        public static int ComputeFuzzySubsequenceScore(string candidate, string query)
        {
            if (string.IsNullOrEmpty(query)) return 1;
            if (string.IsNullOrEmpty(candidate)) return 0;

            string cLow = candidate.ToLowerInvariant();
            string qLow = query.ToLowerInvariant();
            if (cLow == qLow) return 1000;
            if (cLow.StartsWith(qLow, StringComparison.Ordinal)) return 800 - Math.Min(200, candidate.Length);
            int subIdx = cLow.IndexOf(qLow, StringComparison.Ordinal);
            if (subIdx >= 0) return Math.Max(301, 600 - subIdx * 2 - Math.Min(200, candidate.Length));

            int qi = 0;
            int score = 100;
            int lastMatch = -2;
            for (int ci = 0; ci < candidate.Length && qi < qLow.Length; ci++)
            {
                if (cLow[ci] == qLow[qi])
                {
                    bool boundary = ci == 0 || candidate[ci - 1] == '/' || candidate[ci - 1] == '\\' ||
                                    candidate[ci - 1] == '_' || candidate[ci - 1] == '-' || candidate[ci - 1] == '.' ||
                                    (char.IsUpper(candidate[ci]) && !char.IsUpper(candidate[ci - 1]));
                    score += boundary ? 25 : (ci == lastMatch + 1 ? 10 : 3);
                    lastMatch = ci;
                    qi++;
                }
            }
            return qi == qLow.Length ? Math.Min(300, score) : 0;
        }
    }
}
