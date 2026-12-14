using System;
using System.Threading;
using System.Windows;

namespace StageManager
{
	/// <summary>
	/// Interaction logic for App.xaml
	/// </summary>
	public partial class App : Application
	{
		private const string MUTEX_NAME = "StageManager-SingleInstance-Mutex";
		private const string EXIT_EVENT_NAME = "StageManager-Exit-Event";

		private Mutex _instanceMutex;
		private EventWaitHandle _exitEvent;
		private Thread _exitListenerThread;

		protected override void OnStartup(StartupEventArgs e)
		{
			base.OnStartup(e);

			_instanceMutex = new Mutex(initiallyOwned: true, name: MUTEX_NAME, createdNew: out var createdNew);

			if (!createdNew)
			{
				// another instance is already running: ask it to exit instead of starting a new one
				try
				{
					using var existingExitEvent = EventWaitHandle.OpenExisting(EXIT_EVENT_NAME);
					existingExitEvent.Set();
				}
				catch (WaitHandleCannotBeOpenedException)
				{
					// the other instance is between creating the mutex and the exit event, nothing we can do about that edge case
				}

				Shutdown();
				return;
			}

			_exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EXIT_EVENT_NAME);

			_exitListenerThread = new Thread(WaitForExitSignal) { IsBackground = true };
			_exitListenerThread.Start();
		}

		private void WaitForExitSignal()
		{
			while (_exitEvent.WaitOne())
			{
				Dispatcher.Invoke(() =>
				{
					if (MainWindow is StageManager.MainWindow main)
						main.ToggleEnabled();
				});
			}
		}

		protected override void OnExit(ExitEventArgs e)
		{
			_exitEvent?.Dispose();
			_instanceMutex?.ReleaseMutex();
			_instanceMutex?.Dispose();

			base.OnExit(e);
		}
	}
}
