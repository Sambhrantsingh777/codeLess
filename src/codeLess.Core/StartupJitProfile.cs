using System;
using System.IO;

// NOTE: compiled by the legacy C# 5 compiler for the Windows build - keep this file strictly C# 5.
namespace codeLess.Studio
{
    /// <summary>
    /// Multicore JIT for startup (both apps): the runtime records which methods a launch compiles and, on the next launch,
    /// compiles them ahead on background cores while the UI is built. Needs no admin rights (unlike NGen), which matters for
    /// the per-user Windows installers; on macOS / Linux it covers what the ReadyToRun images do not. The profile is stored
    /// per version so an update never replays a stale list. Call first thing in Main; never throws.
    /// </summary>
    public static class StartupJitProfile
    {
        public static bool Started { get; private set; }

        public static void Start(string version)
        {
            if (Environment.GetEnvironmentVariable("CODELESS_NO_JIT_PROFILE") == "1") return;
            Start(version, InlineCompletionExclusions.SettingsDirectoryNoCreate());
        }

        /// <summary>Starts profiling into &lt;<paramref name="settingsDir"/>&gt;/jit; returns the profile path, or null.</summary>
        public static string Start(string version, string settingsDir)
        {
            return Start(version, settingsDir, true);
        }

        /// <summary><paramref name="startProfiling"/> = false only prepares the folder (tests: no process-wide JIT side effects).</summary>
        public static string Start(string version, string settingsDir, bool startProfiling)
        {
            try
            {
                if (string.IsNullOrEmpty(settingsDir)) return null;
                string dir = Path.Combine(settingsDir, "jit");
                Directory.CreateDirectory(dir);
                string v = string.IsNullOrEmpty(version) ? "dev" : version;
                foreach (char c in Path.GetInvalidFileNameChars()) v = v.Replace(c, '_');
                string name = "startup-" + v + ".jitprofile";
                // Keep only this version's profile.
                foreach (string old in Directory.GetFiles(dir, "startup-*.jitprofile"))
                {
                    if (!string.Equals(Path.GetFileName(old), name, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(old); } catch { }
                    }
                }
#if NETSTANDARD2_0
                // ProfileOptimization is not part of .NET Standard 2.0; both apps run the net48 / net8.0 builds.
                return null;
#else
                if (!startProfiling) return Path.Combine(dir, name);
                System.Runtime.ProfileOptimization.SetProfileRoot(dir);
                System.Runtime.ProfileOptimization.StartProfile(name);
                Started = true;
                return Path.Combine(dir, name);
#endif
            }
            catch { return null; }
        }
    }
}
