using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace FRGVersionControl.UI.Dialogs
{
    /// <summary>
    /// Finds a plugin modal window's handle and asks Windows to repaint it, so a close request from
    /// the Unity CLI's thread is seen promptly (a modal window only draws when Windows repaints it).
    /// Only invalidates: never "repaint now", which would make the calling thread wait on Unity's
    /// blocked main thread. Does nothing outside the Windows editor.
    /// </summary>
    internal static class NativeWindows
    {
#if UNITY_EDITOR_WIN
        private const uint RdwInvalidate = 0x0001;
        private const uint RdwAllChildren = 0x0080;

        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, EnumProc callback, IntPtr lParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);

        /// <summary>Main thread only: the top-level Unity window on this thread with this title that
        /// <paramref name="isTaken"/> doesn't exclude.</summary>
        public static IntPtr FindOwnWindow(string title, Func<IntPtr, bool> isTaken)
        {
            IntPtr found = IntPtr.Zero;
            ForEachOwnWindow(title, h =>
            {
                if (isTaken(h)) return true;
                found = h;
                return false;
            });
            return found;
        }

        /// <summary>Main thread only: every top-level Unity window on this thread with this title.</summary>
        public static HashSet<IntPtr> OwnWindows(string title)
        {
            var all = new HashSet<IntPtr>();
            ForEachOwnWindow(title, h => { all.Add(h); return true; });
            return all;
        }

        private static void ForEachOwnWindow(string title, Func<IntPtr, bool> visit)
        {
            try
            {
                EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
                {
                    var name = new StringBuilder(64);
                    GetClassName(h, name, name.Capacity);
                    if (name.ToString() != "UnityContainerWndClass") return true;
                    var text = new StringBuilder(512);
                    GetWindowText(h, text, text.Capacity);
                    return text.ToString() != title || visit(h);
                }, IntPtr.Zero);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Any thread: marks the window and its children for repainting.</summary>
        public static void Wake(IntPtr hwnd)
        {
            try
            {
                if (hwnd != IntPtr.Zero && IsWindow(hwnd)) RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwAllChildren);
            }
            catch (Exception)
            {
            }
        }
#else
        public static IntPtr FindOwnWindow(string title, Func<IntPtr, bool> isTaken) => IntPtr.Zero;

        public static HashSet<IntPtr> OwnWindows(string title) => new HashSet<IntPtr>();

        public static void Wake(IntPtr hwnd) { }
#endif
    }
}
