using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace codeLess.Studio
{
    /// <summary>
    /// Files whose text is never sent for inline (ghost text) suggestions: credentials and keys by default (.env*, *.pem,
    /// *.key, SSH keys, .npmrc, credentials.json, anything under a "secrets" or ".ssh" folder, ...), codeLess's own
    /// settings / keybindings / secret files, plus the user's <see cref="IdePersistentSettings.InlineCompletionExcludePatterns"/>.
    /// Globs: '*' = any run of characters except '/', '**' = anything including '/', '?' = one character. A pattern
    /// without '/' matches the file name; one with '/' matches the end of the path at a folder boundary. Matching is
    /// case-insensitive. Strict C# 5.
    /// </summary>
    public static class InlineCompletionExclusions
    {
        /// <summary>Built-in file-name globs.</summary>
        public static readonly string[] DefaultFileNamePatterns = new string[]
        {
            ".env", ".env.*", "*.pem", "*.key", "*.p12", "*.pfx", "*.jks", "*.keystore",
            "id_rsa*", "id_ed25519*", "id_ecdsa*", "id_dsa*",
            ".npmrc", ".pypirc", ".netrc", ".git-credentials", "credentials", "credentials.json",
            "secrets.*", "*.secrets"
        };

        /// <summary>Any path segment (folder or file) with one of these names excludes the file.</summary>
        public static readonly string[] DefaultSegmentNames = new string[] { "secrets", ".ssh" };

        private static readonly object cacheGate = new object();
        private static readonly Dictionary<string, Regex> regexCache = new Dictionary<string, Regex>(StringComparer.Ordinal);

        /// <summary>
        /// Why <paramref name="filePath"/> must not be sent ("" / null = allowed). <paramref name="userPatterns"/>: comma- or
        /// semicolon-separated extra globs (the setting).
        /// </summary>
        public static string GetReason(string filePath, string userPatterns)
        {
            return GetReason(filePath, userPatterns, SettingsDirectoryNoCreate());
        }

        /// <summary>As above with an explicit codeLess settings directory (tests).</summary>
        public static string GetReason(string filePath, string userPatterns, string settingsDir)
        {
            if (string.IsNullOrEmpty(filePath)) return null;
            string path = filePath.Replace('\\', '/');
            string name = path;
            int slash = path.LastIndexOf('/');
            if (slash >= 0) name = path.Substring(slash + 1);

            for (int i = 0; i < DefaultFileNamePatterns.Length; i++)
                if (GlobMatch(DefaultFileNamePatterns[i], name)) return "secret or credential file (" + DefaultFileNamePatterns[i] + ")";

            string[] segments = path.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int s = 0; s < segments.Length; s++)
                for (int i = 0; i < DefaultSegmentNames.Length; i++)
                    if (string.Equals(segments[s], DefaultSegmentNames[i], StringComparison.OrdinalIgnoreCase))
                        return "secret or credential file (in a \"" + DefaultSegmentNames[i] + "\" folder)";

            if (IsCodelessPrivateFile(path, settingsDir)) return "codeLess settings or secrets file";

            foreach (string pattern in SplitPatterns(userPatterns))
            {
                bool matched = pattern.IndexOf('/') >= 0 ? PathGlobMatch(pattern, path) : GlobMatch(pattern, name);
                if (matched) return "excluded by Inline suggestion exclusions (" + pattern + ")";
            }
            return null;
        }

        /// <summary>Splits the setting value on ',' and ';' (blank entries dropped).</summary>
        public static List<string> SplitPatterns(string value)
        {
            List<string> list = new List<string>();
            if (string.IsNullOrWhiteSpace(value)) return list;
            foreach (string p in value.Split(new char[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = p.Trim().Replace('\\', '/');
                if (t.Length > 0) list.Add(t);
            }
            return list;
        }

        /// <summary>codeLess's own settings.json (+ backups), User/keybindings.json and the secrets folder of the settings dir.</summary>
        private static bool IsCodelessPrivateFile(string normalizedPath, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            string d = dir.Replace('\\', '/').TrimEnd('/') + "/";
            if (!normalizedPath.StartsWith(d, StringComparison.OrdinalIgnoreCase)) return false;
            string rel = normalizedPath.Substring(d.Length);
            if (rel.StartsWith("secrets/", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(rel, "settings.json", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("settings.json.", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(rel, "User/keybindings.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, "User/settings.json", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>The directory of settings.json (same rule as <see cref="IdePersistentSettings.GetSettingsFilePath"/>, without creating it).</summary>
        public static string SettingsDirectoryNoCreate()
        {
            try
            {
                string overrideDir = Environment.GetEnvironmentVariable("CODELESS_SETTINGS_DIR");
                if (!string.IsNullOrEmpty(overrideDir)) return overrideDir;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "codeLess");
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Whole-string glob match ('*' does not cross '/').</summary>
        public static bool GlobMatch(string pattern, string text)
        {
            if (string.IsNullOrEmpty(pattern) || text == null) return false;
            return GetRegex(pattern, false).IsMatch(text);
        }

        /// <summary>Matches the end of <paramref name="path"/> at a folder boundary (a leading "/" anchors nothing extra).</summary>
        public static bool PathGlobMatch(string pattern, string path)
        {
            if (string.IsNullOrEmpty(pattern) || path == null) return false;
            return GetRegex(pattern.TrimStart('/'), true).IsMatch(path);
        }

        private static Regex GetRegex(string pattern, bool pathSuffix)
        {
            string key = (pathSuffix ? "p:" : "n:") + pattern;
            lock (cacheGate)
            {
                Regex r;
                if (regexCache.TryGetValue(key, out r)) return r;
                StringBuilder sb = new StringBuilder();
                sb.Append(pathSuffix ? "(?:^|/)" : "^");
                for (int i = 0; i < pattern.Length; i++)
                {
                    char c = pattern[i];
                    if (c == '*')
                    {
                        if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                        {
                            i++;
                            if (i + 1 < pattern.Length && pattern[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                            else sb.Append(".*");
                        }
                        else sb.Append("[^/]*");
                    }
                    else if (c == '?') sb.Append("[^/]");
                    else sb.Append(Regex.Escape(c.ToString()));
                }
                sb.Append('$');
                r = new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (regexCache.Count > 256) regexCache.Clear();
                regexCache[key] = r;
                return r;
            }
        }
    }
}
