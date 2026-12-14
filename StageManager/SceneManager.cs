using AsyncAwaitBestPractices;
using StageManager.Native;
using StageManager.Native.PInvoke;
using StageManager.Native.Window;
using StageManager.Strategies;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace StageManager
{
	public class SceneManager
	{
		private readonly Desktop _desktop;
		private List<Scene> _scenes;
		private Scene _current;
		private bool _suspend = false;
		private Guid? _reentrancyLockSceneId;
		private DateTime _ignoreDesktopFocusUntil;

		// more windows than that are switched without animations
		private const int MAX_ANIMATED_WINDOWS = 12;

		private readonly HashSet<IntPtr> _minimizedByManager = new HashSet<IntPtr>();

		public event EventHandler<SceneChangedEventArgs> SceneChanged;
		public event EventHandler<CurrentSceneSelectionChangedEventArgs> CurrentSceneSelectionChanged;

		private IWindowStrategy WindowStrategy { get; } = new NormalizeAndMinimizeWindowStrategy(); // new WindowNormalizeStrategy/OpacityWindowStrategy/ShowAndHideWindowStrategy

		public WindowsManager WindowsManager { get; }

		public ISceneTransition? Transition { get; set; }

		/// <summary>
		/// True if the window is minimized because its scene is not the current one, in contrast to being minimized by the user
		/// </summary>
		public bool IsMinimizedByManager(IWindow window) => _minimizedByManager.Contains(window.Handle);

		private void ShowWindow(IWindow window)
		{
			_minimizedByManager.Remove(window.Handle);
			WindowStrategy.Show(window);
		}

		private void HideWindow(IWindow window)
		{
			_minimizedByManager.Add(window.Handle);
			WindowStrategy.Hide(window);
		}

		/// <summary>
		/// The current scene or null if there is none or if all of its windows were closed
		/// </summary>
		public Scene? CurrentScene => _current?.Windows.Any() == true ? _current : null;

		public SceneManager(WindowsManager windowsManager)
		{
			WindowsManager = windowsManager ?? throw new ArgumentNullException(nameof(windowsManager));
			_desktop = new Desktop();
			_desktop.HideIcons();
		}

		public async Task Start()
		{
			if (Thread.CurrentThread.ManagedThreadId != 1)
				throw new NotSupportedException("Start has to be called on the main thread, otherwise events won't be fired.");

			WindowsManager.WindowCreated += WindowsManager_WindowCreated;
			WindowsManager.WindowUpdated += WindowsManager_WindowUpdated;
			WindowsManager.WindowDestroyed += WindowsManager_WindowDestroyed;
			WindowsManager.UntrackedFocus += WindowsManager_UntrackedFocus;

			await WindowsManager.Start();
		}

		internal void Stop()
		{
			WindowsManager.Stop();

			foreach (var scene in _scenes)
			{
				foreach (var w in scene.Windows)
					WindowStrategy.Show(w);
			}

			_desktop.ShowIcons();
		}

		private void WindowsManager_WindowUpdated(IWindow window, WindowUpdateType type)
		{
			if (type == WindowUpdateType.MinimizeEnd && !window.IsMinimized)
				_minimizedByManager.Remove(window.Handle);

			if (_suspend)
				return;

			if (type == WindowUpdateType.Foreground)
				SwitchToSceneByWindow(window).SafeFireAndForget();
		}

		private void WindowsManager_UntrackedFocus(object? sender, IntPtr e)
		{
			if (_suspend)
				return;

			if (!_desktop.HasDesktopView)
				_desktop.TrySetDesktopView(e);

			// the desktop gets the focus if there's no window while switching the scenes
			if (DateTime.UtcNow < _ignoreDesktopFocusUntil)
				return;

			if (_desktop.HasDesktopView && _desktop.DesktopViewHandle == e)
				SwitchTo(null).SafeFireAndForget();
		}

		private void WindowsManager_WindowDestroyed(IWindow window)
		{
			_minimizedByManager.Remove(window.Handle);

			var scene = FindSceneForWindow(window);

			if (scene is not null)
			{
				scene.Remove(window);

				if (scene.Windows.Any())
				{
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Updated));
				}
				else
				{
					_scenes.Remove(scene);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Removed));
				}
			}
		}

		public Scene FindSceneForWindow(IWindow window) => FindSceneForWindow(window.Handle);

		public Scene FindSceneForWindow(IntPtr handle) => _scenes?.FirstOrDefault(s => s.Windows.Any(w => w.Handle == handle));

		/// <summary>
		/// Finds the scene that already holds windows of the same app, preferring the current scene.
		/// Scene keys are not reliable for that because windows can be moved between scenes.
		/// </summary>
		private Scene FindSceneForProcess(IWindow window)
		{
			var candidates = _scenes
				.Where(s => s.Windows.Any(w => w.Handle != window.Handle && string.Equals(w.ProcessName, window.ProcessName, StringComparison.OrdinalIgnoreCase)))
				.ToArray();

			return candidates.FirstOrDefault(s => s.Equals(_current)) ?? candidates.FirstOrDefault();
		}

		private async void WindowsManager_WindowCreated(IWindow window, bool firstCreate)
		{
			SwitchToSceneByNewWindow(window).SafeFireAndForget();
		}

		private async Task SwitchToSceneByWindow(IWindow window)
		{
			var scene = FindSceneForWindow(window);
			if (scene is null)
			{
				scene = FindSceneForProcess(window);

				if (scene is object)
				{
					scene.Add(window);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Updated));
				}
				else
				{
					scene = new Scene(GetWindowGroupKey(window), window);
					_scenes.Add(scene);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Created));
				}
			}

			await SwitchTo(scene);
		}

		private async Task SwitchToSceneByNewWindow(IWindow window)
		{
			var scene = FindSceneForWindow(window);

			if (scene is null)
			{
				var existentScene = FindSceneForProcess(window);
				scene = existentScene ?? new Scene(window.ProcessName, window);

				if (existentScene is null)
				{
					_scenes.Add(scene);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Created));
				}
				else
				{
					scene.Add(window);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Updated));
				}
			}

			await SwitchTo(scene).ConfigureAwait(true);
		}

		/// <summary>
		/// Determines if a scene is switched back to shortly after it has been hidden.
		/// This can happen if an app activates one of it's windows after being hidde,
		/// like Microsoft Teams does if there's a small floating window for a current call.
		/// </summary>
		/// <param name="scene"></param>
		/// <returns></returns>
		private bool IsReentrancy(Scene? scene)
		{
			if (scene is null)
				return false;

			if (Guid.Equals(scene.Id, _reentrancyLockSceneId))
				return true;

			if (_current is object)
			{
				_reentrancyLockSceneId = _current.Id;

				Task.Run(async () =>
				{
					await Task.Delay(1000).ConfigureAwait(false);
					_reentrancyLockSceneId = null;
				}).SafeFireAndForget();
			}

			return false;
		}

		public async Task SwitchTo(Scene? scene)
		{
			if (object.Equals(scene, _current))
				return;

			if (IsReentrancy(scene))
				return;

			try
			{
				_suspend = true;

				var otherWindows = GetSceneableWindows().Except(scene?.Windows ?? Array.Empty<IWindow>()).ToArray();

				var incoming = scene?.Windows.Where(w => w.IsMinimized).ToArray() ?? Array.Empty<IWindow>();
				var outgoing = otherWindows.Where(w => !w.IsMinimized && Win32.IsWindowVisible(w.Handle)).ToArray();
				var animatedWindows = incoming.Length + outgoing.Length;
				var transition = animatedWindows > 0 && animatedWindows <= MAX_ANIMATED_WINDOWS && System.Windows.SystemParameters.ClientAreaAnimation ? Transition : null;

				transition?.Prepare(incoming, outgoing);

				if (transition is object && incoming.Length > 0)
					_ignoreDesktopFocusUntil = DateTime.UtcNow.AddMilliseconds(700);

				var prior = _current;
				_current = scene;

				foreach (var s in _scenes)
					s.IsSelected = s.Equals(scene);

				if (scene is object)
				{
					foreach (var w in scene.Windows)
					{
						// the transition shows the others as soon as they arrive
						if (transition is null || !incoming.Contains(w))
							ShowWindow(w);
					}
				}

				foreach (var o in otherWindows)
				{
					if (transition is null)
						HideWindow(o);
					else
						Win32Helper.WithoutTransitions(o.Handle, () => HideWindow(o));
				}

				CurrentSceneSelectionChanged?.Invoke(this, new CurrentSceneSelectionChangedEventArgs(prior, _current));

				transition?.Run(w => ShowIncomingWindow(w, scene, incoming));

				if (scene is null)
					_desktop.ShowIcons();
				else
					_desktop.HideIcons();
			}
			finally
			{
				_suspend = false;
			}
		}

		private bool ShowIncomingWindow(IWindow window, Scene? scene, IWindow[] incoming)
		{
			if (scene is null || !scene.Equals(_current) || !scene.Windows.Contains(window))
				return false;

			Win32Helper.WithoutTransitions(window.Handle, () => ShowWindow(window));

			// the windows arrive from bottom to top, but never cover the one the user just activated
			var foreground = Win32.GetForegroundWindow();
			var insertAfter = scene.Windows.Except(incoming).Any(w => w.Handle == foreground) ? foreground : IntPtr.Zero;
			Win32.SetWindowPos(window.Handle, insertAfter, 0, 0, 0, 0, Win32.SetWindowPosFlags.IgnoreMove | Win32.SetWindowPosFlags.IgnoreResize | Win32.SetWindowPosFlags.DoNotActivate);
			return true;
		}

		public Task MoveWindow(Scene sourceScene, IWindow window, Scene targetScene)
		{
			try
			{
				_suspend = true;

				if (sourceScene is null || sourceScene.Equals(targetScene))
					return Task.CompletedTask;

				sourceScene.Remove(window);
				targetScene.Add(window);

				SceneChanged?.Invoke(this, new SceneChangedEventArgs(sourceScene, window, ChangeType.Updated));
				SceneChanged?.Invoke(this, new SceneChangedEventArgs(targetScene, window, ChangeType.Updated));

				if (!sourceScene.Windows.Any())
				{
					_scenes.Remove(sourceScene);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(sourceScene, window, ChangeType.Removed));
				}

				if (targetScene.Equals(_current))
				{
					Win32Helper.WithoutTransitions(window.Handle, () => ShowWindow(window));
					window.Focus();
				}
				else
				{
					HideMovedWindow(window);
				}

				return Task.CompletedTask;
			}
			finally
			{
				_suspend = false;
			}
		}

		private void HideMovedWindow(IWindow window)
		{
			// minimized by the user, its location didn't change
			if (window.IsMinimized)
				return;

			Win32Helper.WithoutTransitions(window.Handle, () => HideWindow(window));

			// reset window position after move so that the window is back at the starting position on the new scene
			(window as WindowsWindow)?.ResetToLastLocation();
		}

		/// <summary>
		/// Takes a window out of the current scene
		/// </summary>
		/// <param name="targetScene">The scene to move the window to or null to give it a scene on its own</param>
		public async Task ReturnWindow(IWindow window, Scene? targetScene)
		{
			var sourceScene = FindSceneForWindow(window);

			if (sourceScene is null || !sourceScene.Equals(CurrentScene) || sourceScene.Equals(targetScene))
				return;

			if (targetScene is object)
			{
				await MoveWindow(sourceScene, window, targetScene);
			}
			else if (sourceScene.Windows.Count() > 1)
			{
				try
				{
					_suspend = true;

					sourceScene.Remove(window);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(sourceScene, window, ChangeType.Updated));

					var scene = new Scene(GetWindowGroupKey(window), window);
					_scenes.Add(scene);
					SceneChanged?.Invoke(this, new SceneChangedEventArgs(scene, window, ChangeType.Created));

					HideMovedWindow(window);
				}
				finally
				{
					_suspend = false;
				}
			}
			else
			{
				// the window already has a scene on its own, which goes back as a whole
				HideMovedWindow(window);
			}

			// nothing left
			if (CurrentScene is null || CurrentScene.Windows.All(w => w.Handle == window.Handle))
				await SwitchTo(null);
		}

		public async Task MoveWindow(IntPtr handle, Scene targetScene)
		{
			var source = FindSceneForWindow(handle);

			if (source is null || source.Equals(targetScene))
				return;

			var window = source.Windows.First(w => w.Handle == handle);
			await MoveWindow(source, window, targetScene);
		}

		public async Task PopWindowFrom(Scene sourceScene)
		{
			if (sourceScene is null || CurrentScene is not Scene targetScene || sourceScene.Equals(targetScene))
				return;

			var window = sourceScene.Windows.LastOrDefault();

			if (window is object)
				await MoveWindow(sourceScene, window, targetScene).ConfigureAwait(false);
		}

		private IEnumerable<IWindow> GetSceneableWindows() => WindowsManager?.Windows?.Where(w => !string.IsNullOrEmpty(w.ProcessFileName) && !string.IsNullOrEmpty(w.Title));

		public IEnumerable<Scene> GetScenes()
		{
			if (_scenes is null)
			{
				_scenes = GetSceneableWindows()
							.GroupBy(GetWindowGroupKey)
							.Select(group => new Scene(group.Key, group.ToArray()))
							.ToList();
			}

			return _scenes;
		}

		public IEnumerable<IWindow> GetCurrentWindows() => _current?.Windows ?? GetSceneableWindows();

		private string GetWindowGroupKey(IWindow window) => window.ProcessName;
	}
}
