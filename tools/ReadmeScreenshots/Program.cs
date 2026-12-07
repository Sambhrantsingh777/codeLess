using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using codeLess.AvaloniaApp;
using codeLess.Studio;

namespace ReadmeScreenshots
{
    /// <summary>
    /// Renders README screenshots of the real codeLess workbench offscreen (Avalonia headless platform with Skia drawing,
    /// so nothing opens on the desktop). Uses a throwaway settings folder so the developer's own settings never leak in.
    /// Usage: dotnet run --project tools/ReadmeScreenshots -- [outDir] [workspace]
    /// </summary>
    public static class Program
    {
        public static AppBuilder BuildAvaloniaApp()
        {
            return AppBuilder.Configure<App>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
        }

        public static int Main(string[] args)
        {
            string repo = FindRepoRoot();
            string outDir = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(repo, "docs", "images"));
            string ws = args.Length > 1 ? Path.GetFullPath(args[1]) : null;
            Directory.CreateDirectory(outDir);

            string settings = Path.Combine(Path.GetTempPath(), "codeless-shots-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(settings);
            Environment.SetEnvironmentVariable("CODELESS_SETTINGS_DIR", settings);
            Environment.SetEnvironmentVariable("CODELESS_NO_JIT_PROFILE", "1");
            MainWindow.ExtensionsRootOverride = Path.Combine(settings, "extensions");

            using (var session = HeadlessUnitTestSession.StartNew(typeof(Program)))
            {
                // Func<Task<int>> so the session waits for the whole async run (a Func<Task> would bind to Func<TResult>).
                session.Dispatch(async () => { await Shots.RunAsync(outDir, ws); return 0; }, CancellationToken.None).GetAwaiter().GetResult();
            }
            try { Directory.Delete(settings, true); } catch { }
            return 0;
        }

        private static string FindRepoRoot()
        {
            string d = AppContext.BaseDirectory;
            while (d != null && !File.Exists(Path.Combine(d, "codeLess.sln"))) d = Path.GetDirectoryName(d);
            return d ?? Directory.GetCurrentDirectory();
        }
    }

    internal static class Shots
    {
        public static async Task RunAsync(string outDir, string ws)
        {
            if (ws == null) ws = DemoWorkspace.Create();
            WorkspaceTrust.Trust(ws);

            // 1. Hero: editor + agent turn with the proposed edit shown as an inline diff + terminal.
            var w = Open(ws);
            w.OpenFileInTab(Path.Combine(ws, "app", "pricing.py"));
            await Settle(20);
            w.HarnessEngine.CustomModelResponder = (sys, msgs) => Task.FromResult(DemoWorkspace.AgentReply);
            await w.SendChatMessageAsync("Orders of 10+ items should get a 5% bulk discount. Keep the existing coupon logic.");
            await Settle(40);
            Save(w, Path.Combine(outDir, "hero.png"));
            w.HarnessEngine.CustomModelResponder = null;
            w.Close();
            await Settle(5);

            // 2. Find in Files
            w = Open(ws);
            w.OpenFileInTab(Path.Combine(ws, "app", "orders.py"));
            w.SwitchActivityView("search");
            w.ExecuteWorkspaceSearch("order_id");
            await Settle(40);
            Save(w, Path.Combine(outDir, "search.png"));
            w.Close();
            await Settle(5);

            // 3. Source control with a diff open
            w = Open(ws);
            w.SwitchActivityView("git");
            await Settle(40);
            w.OpenGitFileDiffInEditor(Path.Combine(ws, "app", "orders.py"));
            await Settle(40);
            Save(w, Path.Combine(outDir, "git.png"));
            w.Close();
            await Settle(5);

            // 4. Light theme + Command Palette
            w = Open(ws);
            w.ApplyTheme("Light Modern");
            w.OpenFileInTab(Path.Combine(ws, "web", "src", "Cart.tsx"));
            await Settle(20);
            w.OpenCommandPalette(">");
            await Settle(30);
            Save(w, Path.Combine(outDir, "light.png"));
            w.Close();
            await Settle(5);
        }

        private static MainWindow Open(string ws)
        {
            var w = new MainWindow(ws) { SuppressUnsavedPrompts = true, Width = 1600, Height = 1000 };
            w.Show();
            w.CloseWelcomeTab();
            return w;
        }

        public static async Task Settle(int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                await Task.Delay(25);
            }
        }

        public static void Save(Avalonia.Controls.TopLevel w, string path)
        {
            var frame = w.CaptureRenderedFrame();
            frame.Save(path);
            Console.WriteLine("wrote " + path + " (" + frame.PixelSize.Width + "x" + frame.PixelSize.Height + ")");
        }
    }
}
