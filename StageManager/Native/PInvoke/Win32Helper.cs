using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace StageManager.Native.PInvoke
{
    public static class Win32Helper
    {
        private static readonly ConcurrentDictionary<IntPtr, bool> _withoutTransitions = new ConcurrentDictionary<IntPtr, bool>();

        public static void QuitApplication(IntPtr hwnd)
        {
            Win32.SendNotifyMessage(hwnd, Win32.WM_SYSCOMMAND, Win32.SC_CLOSE, IntPtr.Zero);
        }

        public static bool IsCloaked(IntPtr hwnd)
        {
            bool isCloaked;
            var attr = Win32.DwmGetWindowAttribute(hwnd, (int)Win32.DwmWindowAttribute.DWMWA_CLOAKED, out isCloaked, Marshal.SizeOf(typeof(bool)));
            return isCloaked;
        }

        public static bool IsAppWindow(IntPtr hwnd)
        {
            // Regular minimized windows are still "visible" (WS_VISIBLE), so a window that is iconic
            // but not visible is hidden on purpose, e.g. background apps living in the tray
            return Win32.IsWindowVisible(hwnd) &&
                   !Win32.GetWindowExStyleLongPtr(hwnd).HasFlag(Win32.WS_EX.WS_EX_NOACTIVATE) &&
                   !Win32.GetWindowStyleLongPtr(hwnd).HasFlag(Win32.WS.WS_CHILD);
        }

        // http://blogs.msdn.com/b/oldnewthing/archive/2007/10/08/5351207.aspx
        // http://stackoverflow.com/questions/210504/enumerate-windows-like-alt-tab-does
        public static bool IsAltTabWindow(IntPtr hWnd)
        {
            var exStyle = Win32.GetWindowExStyleLongPtr(hWnd);
            if (exStyle.HasFlag(Win32.WS_EX.WS_EX_TOOLWINDOW) ||
                Win32.GetWindow(hWnd, Win32.GW.GW_OWNER) != IntPtr.Zero)
            {
                return false;
            }
            if (exStyle.HasFlag(Win32.WS_EX.WS_EX_APPWINDOW))
            {
                return true;
            }

            return true;
            // I am leaving this code here for testing purposes, but I don't think I need it.
            // the old-school alt-tab implementation clearly doesn't 100% line up with the aforementioned
            // blog post, or the below implementation in C# is wrong, because some windows are hidden when 
            // popups are created. For my purposes, I want to layout them anyway, so always return true;
            /*
            // Start at the root owner
            var hWndTry = Win32.GetAncestor(hWnd, Win32.GA.GA_ROOTOWNER);
            IntPtr oldHWnd;

            // See if we are the last active visible popup
            do
            {
                oldHWnd = hWndTry;
                hWndTry = Win32.GetLastActivePopup(hWndTry);
            }
            while (oldHWnd != hWndTry && !Win32.IsWindowVisible(hWndTry));

            return hWndTry == hWnd;
            */
        }

        /// <summary>
        /// Switches the system's own animations for a single window, like the one for minimizing it to the taskbar
        /// </summary>
        public static void SetTransitions(IntPtr hwnd, bool enabled)
        {
            if (enabled)
                _withoutTransitions.TryRemove(hwnd, out _);
            else
                _withoutTransitions[hwnd] = true;

            var disabled = enabled ? 0 : 1;
            Interop.NativeMethods.DwmSetWindowAttribute(hwnd, (int)Win32.DwmWindowAttribute.DWMWA_TRANSITIONS_FORCEDISABLED, ref disabled, sizeof(int));
        }

        /// <summary>
        /// Has to be called before exiting, the windows would stay without animations until they are closed otherwise
        /// </summary>
        public static void RestoreAllTransitions()
        {
            foreach (var hwnd in _withoutTransitions.Keys)
                SetTransitions(hwnd, true);
        }

        public static async Task RestoreTransitionsLater(IntPtr hwnd)
        {
            await Task.Delay(700).ConfigureAwait(false);
            SetTransitions(hwnd, true);
        }

        /// <summary>
        /// Runs an action which shows or hides a window without the system's own animation
        /// </summary>
        public static void WithoutTransitions(IntPtr hwnd, Action action)
        {
            SetTransitions(hwnd, false);
            try
            {
                action();
            }
            finally
            {
                _ = RestoreTransitionsLater(hwnd);
            }
        }

        /// <summary>
        /// Gets the bounds of a window without its invisible resize borders, which GetWindowRect includes
        /// </summary>
        public static System.Drawing.Rectangle GetVisibleBounds(IntPtr hwnd)
        {
            if (Win32.DwmGetWindowAttribute(hwnd, (int)Win32.DwmWindowAttribute.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.Rect rect, Marshal.SizeOf<Win32.Rect>()) != 0)
                Win32.GetWindowRect(hwnd, ref rect);

            return System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        public static void ForceForegroundWindow(IntPtr hWnd)
        {
            FocusStealer.Steal(hWnd);
        }
    }
}
