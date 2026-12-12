using StageManager.Native.PInvoke;
using StageManager.Native.Window;

namespace StageManager.Strategies
{
    internal class NormalizeAndMinimizeWindowStrategy : IWindowStrategy
	{
		// ShowWindow would make hidden windows visible again, so windows that
		// were hidden by their app (e.g. to the tray) have to be left alone

		public void Show(IWindow window)
		{
			if (!Win32.IsWindowVisible(window.Handle))
				return;

			Win32.ShowWindow(window.Handle, Win32.SW.SW_SHOWNOACTIVATE);
		}

		public void Hide(IWindow window)
		{
			if (!Win32.IsWindowVisible(window.Handle))
				return;

			Win32.ShowWindow(window.Handle, Win32.SW.SW_MINIMIZE);
		}
	}
}
