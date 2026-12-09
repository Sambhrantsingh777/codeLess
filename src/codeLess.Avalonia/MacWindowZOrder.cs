using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// macOS: keeps the focused workbench window in front of the other workbench windows.
    /// <para>
    /// Avalonia 11.1's native backend raises a window itself when it becomes key: <c>-[AvnWindow windowDidBecomeKey:]</c>
    /// calls <c>WindowImpl::BringToFront</c> at once and again from a <c>dispatch_async</c> block. When key changes come close
    /// together (for example a window opened by <c>codeless &lt;folder&gt;</c> from a terminal while codeLess is not the active
    /// app, so app activation completes later), a late <c>BringToFront</c> for the previous window can run after the new one
    /// came forward. The result is window B focused while window A stays on top. Clicking B then does nothing, because B is
    /// already key and so nothing raises it ("one window keeps lying in front of the other").
    /// </para>
    /// <para>
    /// Fix: after a window is activated (now, and again after the deferred raises have run) and on every mouse press inside
    /// it, order it front if it is key but not the front-most normal-level window. Popups, menus and tooltips use higher
    /// window levels and are ignored. A no-op on other platforms and in headless runs.
    /// </para>
    /// </summary>
    public static class MacWindowZOrder
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgL(IntPtr r, IntPtr s, long a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgP(IntPtr r, IntPtr s, IntPtr a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgB(IntPtr r, IntPtr s, byte a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern long MsgRetL(IntPtr r, IntPtr s);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern byte MsgRetB(IntPtr r, IntPtr s);

        private static IntPtr S(string n) => sel_registerName(n);

        /// <summary>Delays (ms) of the follow-up checks after activation: catch Avalonia's deferred BringToFront of the previous window.</summary>
        internal static readonly int[] FollowUpDelaysMs = { 0, 120, 450 };

        /// <summary>Number of corrections made (diagnostics / self-test).</summary>
        public static int Corrections { get; private set; }

        /// <summary>Hooks a workbench window (call once from its constructor; macOS desktop only).</summary>
        public static void Attach(Window w)
        {
            if (w == null || !OperatingSystem.IsMacOS()) return;
            w.Activated += (s, e) => ScheduleChecks(w);
            // A click into a window that is already key but behind another one: nothing else would raise it.
            w.AddHandler(InputElement.PointerPressedEvent, (s, e) => EnsureFront(w), RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        private static void ScheduleChecks(Window w)
        {
            foreach (int ms in FollowUpDelaysMs)
            {
                if (ms == 0) { Dispatcher.UIThread.Post(() => EnsureFront(w), DispatcherPriority.Background); continue; }
                DispatcherTimer.RunOnce(() => EnsureFront(w), TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background);
            }
        }

        /// <summary>Orders <paramref name="w"/> front when it is the key window but another normal-level window of the app is above it.</summary>
        public static bool EnsureFront(Window w)
        {
            try
            {
                if (w == null || !w.IsVisible || !w.IsActive || w.WindowState == WindowState.Minimized) return false;
                IntPtr ns = NsWindow(w);
                if (ns == IntPtr.Zero || MsgRetB(ns, S("isKeyWindow")) == 0) return false;
                IntPtr top = FrontMostNormalWindow(MsgRetL(ns, S("level")));
                if (top == IntPtr.Zero || top == ns) return false;
                MsgP(ns, S("orderFront:"), IntPtr.Zero);
                Corrections++;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Brings the app forward (CLI / Dock / IPC opened or focused a window while another app was active), so AppKit does
        /// not finish a later activation by re-keying and raising a different window.
        /// </summary>
        public static void ActivateApp()
        {
            if (!OperatingSystem.IsMacOS()) return;
            try
            {
                IntPtr app = Msg(objc_getClass("NSApplication"), S("sharedApplication"));
                if (app == IntPtr.Zero || MsgRetB(app, S("isActive")) != 0) return;
                MsgB(app, S("activateIgnoringOtherApps:"), 1);
            }
            catch { }
        }

        private static IntPtr NsWindow(Window w)
        {
            var h = w.TryGetPlatformHandle();
            return h != null && h.HandleDescriptor == "NSWindow" ? h.Handle : IntPtr.Zero;
        }

        /// <summary>The front-most visible window of the app at <paramref name="level"/> (front-to-back order).</summary>
        private static IntPtr FrontMostNormalWindow(long level)
        {
            IntPtr app = Msg(objc_getClass("NSApplication"), S("sharedApplication"));
            IntPtr arr = Msg(app, S("orderedWindows"));
            if (arr == IntPtr.Zero) return IntPtr.Zero;
            long n = MsgRetL(arr, S("count"));
            for (long i = 0; i < n && i < 64; i++)
            {
                IntPtr win = MsgL(arr, S("objectAtIndex:"), i);
                if (win == IntPtr.Zero || MsgRetB(win, S("isVisible")) == 0) continue;
                if (MsgRetL(win, S("level")) != level) continue;
                if (MsgRetB(win, S("isMiniaturized")) != 0) continue;
                return win;
            }
            return IntPtr.Zero;
        }
    }
}
