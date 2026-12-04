using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using codeLess.AvaloniaApp;
using codeLess.Studio;
using Xunit;

namespace codeLess.Avalonia.Tests
{
    /// <summary>macOS report "unprofessional visual UI, colour combinations": fixes found in real screenshots.</summary>
    [Collection("SequentialWorkbench")]
    public class VisualPolishW26Tests
    {
        [Fact]
        public void AccentFills_KeepTextReadable_InEveryBuiltInTheme()
        {
            foreach (var t in StudioTheme.GetAllBuiltInThemes())
            {
                var fill = UiTokens.AccentFill(t);
                double cr = UiTokens.ContrastRatio(fill, UiTokens.OnAccent(t));
                Assert.True(cr >= UiTokens.AccentTextContrast, t.Id + ": text on accent fill is " + cr.ToString("0.0") + ":1");
                Assert.Equal(fill, UiTokens.ButtonPrimaryBackground(t));
                Assert.True(UiTokens.ContrastRatio(UiTokens.ButtonPrimaryHover(t), UiTokens.OnAccent(t)) >= 4.0, t.Id + " hover");
            }
            // accents that already read well are left untouched (VS Code Dark Modern #0078D4 + white)
            var dm = StudioTheme.GetById("dark-modern");
            Assert.Equal(dm.AccentPrimary, UiTokens.AccentFill(dm));
            Assert.Equal(System.Drawing.Color.White.ToArgb(), UiTokens.OnAccent(dm).ToArgb());
            // light accents get dark text instead of a darkened fill (Monokai yellow)
            var mk = StudioTheme.GetById("sublime-monokai");
            Assert.Equal(mk.AccentPrimary, UiTokens.AccentFill(mk));
            Assert.True(UiTokens.OnAccentIsDark(mk));
        }

        [AvaloniaFact]
        public void WhenOpened_RunsForAWindowThatIsAlreadyOpen()
        {
            // The window manager shows windows itself and Opened fires inside Show(): a handler attached afterwards
            // never ran (no automatic update check, no --screenshot-suite / --smoke-quit since the multi-window rework).
            var w = new Window();
            w.Show();
            int ran = 0;
            App.WhenOpened(w, () => ran++);
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, ran);

            var later = new Window();
            int ranLater = 0;
            App.WhenOpened(later, () => ranLater++);
            later.Show();
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            later.Hide(); later.Show(); // showing again does not repeat the startup action
            global::Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, ranLater);
            w.Close(); later.Close();
        }

        [AvaloniaFact]
        public void ComposerModePills_ShowTheActiveMode()
        {
            string dir = Path.Combine(Path.GetTempPath(), "codeLess_Pills_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            var w = new MainWindow(dir);
            try
            {
                w.Show();
                w.SetAgentMode("build"); // the default mode id; the pill is keyed "agent"
                Assert.NotEqual(Brushes.Transparent, w.AgentModeButtons["agent"].Background);
                Assert.Equal(Brushes.Transparent, w.AgentModeButtons["plan"].Background);
                w.SetAgentMode("plan");
                Assert.Equal(Brushes.Transparent, w.AgentModeButtons["agent"].Background);
                Assert.NotEqual(Brushes.Transparent, w.AgentModeButtons["plan"].Background);
            }
            finally
            {
                w.Close();
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
