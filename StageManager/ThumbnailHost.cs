using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using StageManager.Native.PInvoke;

namespace StageManager
{
	/// <summary>
	/// An empty, click-through window which always stays directly below another one at the same place
	/// </summary>
	internal class ThumbnailHost : Window
	{
		private const int WM_WINDOWPOSCHANGED = 0x0047;

		private readonly Window _window;
		private readonly IntPtr _windowHandle;

		public ThumbnailHost(Window window)
		{
			_window = window;

			Title = "StageManager Thumbnails";
			AllowsTransparency = true;
			WindowStyle = WindowStyle.None;
			Background = Brushes.Transparent;
			ShowInTaskbar = false;
			ShowActivated = false;
			Focusable = false;
			ResizeMode = ResizeMode.NoResize;
			WindowStartupLocation = WindowStartupLocation.Manual;

			Sync();
			Show();

			Handle = new WindowInteropHelper(this).Handle;
			Win32.SetWindowStyleExLongPtr(Handle, Win32.GetWindowExStyleLongPtr(Handle) | Win32.WS_EX.WS_EX_TRANSPARENT | Win32.WS_EX.WS_EX_NOACTIVATE | Win32.WS_EX.WS_EX_TOOLWINDOW);

			// owned windows are always above their owner
			new WindowInteropHelper(window).Owner = Handle;

			window.LocationChanged += (_, _) => Sync();
			window.SizeChanged += (_, _) => Sync();

			DependencyPropertyDescriptor.FromProperty(TopmostProperty, typeof(Window)).AddValueChanged(window, (_, _) => SyncOrder());

			_windowHandle = new WindowInteropHelper(window).Handle;
			HwndSource.FromHwnd(_windowHandle).AddHook(WindowHook);
			SyncOrder();
		}

		public IntPtr Handle { get; }

		private IntPtr WindowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
		{
			if (msg == WM_WINDOWPOSCHANGED)
			{
				// WINDOWPOS: hwnd, hwndInsertAfter, x, y, cx, cy, flags
				var flags = (Win32.SetWindowPosFlags)Marshal.ReadInt32(lParam, 2 * IntPtr.Size + 4 * sizeof(int));
				if (!flags.HasFlag(Win32.SetWindowPosFlags.IgnoreZOrder))
					SyncOrder();
			}

			return IntPtr.Zero;
		}

		/// <summary>
		/// Other windows could get in between, because Windows just guarantees that this one is somewhere below
		/// </summary>
		private void SyncOrder()
		{
			if (Topmost != _window.Topmost)
				Topmost = _window.Topmost;

			Win32.SetWindowPos(Handle, _windowHandle, 0, 0, 0, 0, Win32.SetWindowPosFlags.IgnoreMove | Win32.SetWindowPosFlags.IgnoreResize | Win32.SetWindowPosFlags.DoNotActivate | Win32.SetWindowPosFlags.DoNotChangeOwnerZOrder);
		}

		private void Sync()
		{
			if (double.IsNaN(_window.Left) || double.IsNaN(_window.Top))
				return;

			Left = _window.Left;
			Top = _window.Top;
			Width = _window.ActualWidth > 0 ? _window.ActualWidth : _window.Width;
			Height = _window.ActualHeight > 0 ? _window.ActualHeight : _window.Height;
		}
	}
}
