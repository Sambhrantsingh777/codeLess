using System;
using System.IO;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    public class StartupJitProfileTests
    {
        [Fact]
        public void Start_UsesAVersionedProfile_AndDropsOtherVersions()
        {
            string dir = Path.Combine(Path.GetTempPath(), "codeLess_jit_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "jit"));
                string stale = Path.Combine(dir, "jit", "startup-3.5.1.jitprofile");
                File.WriteAllText(stale, "old");
                string path = StartupJitProfile.Start("3.5.2", dir, startProfiling: false);
                Assert.Equal(Path.Combine(dir, "jit", "startup-3.5.2.jitprofile"), path);
                Assert.False(File.Exists(stale)); // an update never replays the previous version's method list
                Assert.Null(StartupJitProfile.Start("3.5.2", null, startProfiling: false));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
