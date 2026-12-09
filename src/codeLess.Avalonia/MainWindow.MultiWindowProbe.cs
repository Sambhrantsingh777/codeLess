using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Part of the native self-test (macOS, CODELESS_SELFTEST_MULTIWINDOW=1): opens a second workbench window, then clicks
    /// the window behind with a synthetic left-mouse event sent through <c>-[NSApplication sendEvent:]</c> (the real AppKit
    /// path a click takes, in-process: nothing is sent to the desktop) and records the z-order, key window, levels and
    /// parent / child links AppKit reports — so "clicking the back window does not bring it to the front" is measurable.
    /// It also replays Avalonia's late raise of the previous window (w1 ordered above the key window w2) and checks that a
    /// click into w2 brings it back to the front (<see cref="MacWindowZOrder"/>).
    /// </summary>
    public partial class MainWindow
    {
        internal async Task<Dictionary<string, object>> RunMultiWindowProbeAsync()
        {
            var r = new Dictionary<string, object>();
            var first = this;
            r["prepare"] = MacSelfTestNative.PrepareKeyWindow(NsWindowOf(first));
            await Task.Delay(500);
            r["beforeOpen"] = MacWindowProbeNative.Snapshot(NsWindowOf(first), IntPtr.Zero);
            var second = App.WindowManager.CreateNewWindow(null) as MainWindow;
            if (second == null) { r["error"] = "no second window"; return r; }
            try
            {
                r["immediatelyAfterShow"] = MacWindowProbeNative.Snapshot(NsWindowOf(first), NsWindowOf(second));
                await Task.Delay(1200);
                IntPtr w1 = NsWindowOf(first), w2 = NsWindowOf(second);
                r["afterOpen"] = MacWindowProbeNative.Snapshot(w1, w2);
                r["lastActiveAfterOpen"] = Describe(App.WindowManager.GetLastActiveWindow() as MainWindow, first, second);

                // Click into the window behind (w1).
                r["clickW1Sent"] = MacWindowProbeNative.ClickInWindow(w1);
                await Task.Delay(600);
                r["afterClickW1"] = MacWindowProbeNative.Snapshot(w1, w2);
                r["avaloniaActiveAfterClickW1"] = new { first = first.IsActive, second = second.IsActive };
                r["lastActiveAfterClickW1"] = Describe(App.WindowManager.GetLastActiveWindow() as MainWindow, first, second);

                // ...and back into w2.
                r["clickW2Sent"] = MacWindowProbeNative.ClickInWindow(w2);
                await Task.Delay(600);
                r["afterClickW2"] = MacWindowProbeNative.Snapshot(w1, w2);
                r["avaloniaActiveAfterClickW2"] = new { first = first.IsActive, second = second.IsActive };
                r["lastActiveAfterClickW2"] = Describe(App.WindowManager.GetLastActiveWindow() as MainWindow, first, second);

                // Avalonia's late BringToFront of the previous window: w1 ordered above the key window w2.
                MacWindowProbeNative.OrderFront(w1);
                r["afterStaleRaiseW1"] = MacWindowProbeNative.Snapshot(w1, w2);
                r["clickKeyW2Sent"] = MacWindowProbeNative.ClickInWindow(w2);
                await Task.Delay(300);
                r["afterClickKeyW2"] = MacWindowProbeNative.Snapshot(w1, w2);
                r["zOrderCorrections"] = MacWindowZOrder.Corrections;

                // Activate() (Window menu / ApplicationSession path).
                first.Activate();
                await Task.Delay(600);
                r["afterActivateW1"] = MacWindowProbeNative.Snapshot(w1, w2);
            }
            catch (Exception ex) { r["error"] = ex.ToString(); }
            finally
            {
                try { second.SuppressUnsavedPrompts = true; second.Close(); } catch { }
            }
            return r;
        }

        private static string Describe(MainWindow w, MainWindow first, MainWindow second) =>
            w == null ? "null" : ReferenceEquals(w, first) ? "first" : ReferenceEquals(w, second) ? "second" : "other";

        private static IntPtr NsWindowOf(MainWindow w)
        {
            var h = w?.TryGetPlatformHandle();
            return h != null && h.HandleDescriptor == "NSWindow" ? h.Handle : IntPtr.Zero;
        }
    }

    internal static class MacWindowProbeNative
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";

        [StructLayout(LayoutKind.Sequential)] private struct NSPoint { public double X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NSRect { public double X, Y, W, H; }

        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgL(IntPtr r, IntPtr s, long a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgP(IntPtr r, IntPtr s, IntPtr a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern long MsgRetL(IntPtr r, IntPtr s);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern byte MsgRetB(IntPtr r, IntPtr s);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern NSRect MsgRetRect(IntPtr r, IntPtr s);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr MsgMouseEvent(IntPtr cls, IntPtr sel, ulong type, NSPoint location, ulong flags, double timestamp,
            long windowNumber, IntPtr context, long eventNumber, long clickCount, float pressure);

        private static IntPtr S(string n) => sel_registerName(n);
        private static IntPtr App => Msg(objc_getClass("NSApplication"), S("sharedApplication"));

        private static string Str(IntPtr ns)
        {
            if (ns == IntPtr.Zero) return null;
            IntPtr u = Msg(ns, S("UTF8String"));
            return u == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(u);
        }

        public static Dictionary<string, object> Snapshot(IntPtr w1, IntPtr w2)
        {
            var d = new Dictionary<string, object>();
            try
            {
                IntPtr key = Msg(App, S("keyWindow")), main = Msg(App, S("mainWindow"));
                d["key"] = Name(key, w1, w2);
                d["main"] = Name(main, w1, w2);
                var order = new List<object>();
                IntPtr arr = Msg(App, S("orderedWindows"));
                long n = arr == IntPtr.Zero ? 0 : MsgRetL(arr, S("count"));
                for (long i = 0; i < n && i < 40; i++)
                {
                    IntPtr w = MsgL(arr, S("objectAtIndex:"), i);
                    if (MsgRetB(w, S("isVisible")) == 0) continue;
                    order.Add(Name(w, w1, w2) + ":" + Str(Msg(Msg(w, S("class")), S("description"))) + ":lvl" + MsgRetL(w, S("level")));
                }
                d["orderedVisible"] = order;
                foreach (var (w, label) in new[] { (w1, "w1"), (w2, "w2") })
                {
                    if (w == IntPtr.Zero) continue;
                    IntPtr parent = Msg(w, S("parentWindow"));
                    IntPtr kids = Msg(w, S("childWindows"));
                    d[label] = new Dictionary<string, object>
                    {
                        ["level"] = MsgRetL(w, S("level")),
                        ["parent"] = Name(parent, w1, w2),
                        ["children"] = kids == IntPtr.Zero ? 0 : MsgRetL(kids, S("count")),
                        ["isKey"] = MsgRetB(w, S("isKeyWindow")) != 0,
                        ["canBecomeKey"] = MsgRetB(w, S("canBecomeKeyWindow")) != 0,
                        ["canBecomeMain"] = MsgRetB(w, S("canBecomeMainWindow")) != 0,
                        ["windowNumber"] = MsgRetL(w, S("windowNumber")),
                        ["collectionBehavior"] = MsgRetL(w, S("collectionBehavior")),
                        ["tabbingMode"] = MsgRetL(w, S("tabbingMode")),
                        ["tabbedCount"] = TabbedCount(w)
                    };
                }
            }
            catch (Exception ex) { d["error"] = ex.Message; }
            return d;
        }

        private static long TabbedCount(IntPtr w)
        {
            try { IntPtr t = Msg(w, S("tabbedWindows")); return t == IntPtr.Zero ? 0 : MsgRetL(t, S("count")); } catch { return -1; }
        }

        private static string Name(IntPtr w, IntPtr w1, IntPtr w2) =>
            w == IntPtr.Zero ? "none" : w == w1 ? "w1" : w == w2 ? "w2" : "other";

        public static void OrderFront(IntPtr w) { if (w != IntPtr.Zero) MsgP(w, S("orderFront:"), IntPtr.Zero); }

        /// <summary>Left mouse down + up in the middle of the window's content, dispatched through -[NSApplication sendEvent:].</summary>
        public static bool ClickInWindow(IntPtr w)
        {
            if (w == IntPtr.Zero) return false;
            try
            {
                long num = MsgRetL(w, S("windowNumber"));
                NSRect frame = MsgRetRect(Msg(w, S("contentView")), S("frame"));
                var p = new NSPoint { X = frame.W / 2, Y = frame.H / 2 };
                IntPtr cls = objc_getClass("NSEvent");
                IntPtr sel = S("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:");
                double ts = 0;
                IntPtr down = MsgMouseEvent(cls, sel, 1 /* LeftMouseDown */, p, 0, ts, num, IntPtr.Zero, 0, 1, 1f);
                IntPtr up = MsgMouseEvent(cls, sel, 2 /* LeftMouseUp */, p, 0, ts, num, IntPtr.Zero, 0, 1, 0f);
                if (down == IntPtr.Zero || up == IntPtr.Zero) return false;
                MsgP(App, S("sendEvent:"), down);
                MsgP(App, S("sendEvent:"), up);
                return true;
            }
            catch { return false; }
        }
    }
}
