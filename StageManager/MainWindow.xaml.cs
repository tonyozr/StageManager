using AsyncAwaitBestPractices;
using Microsoft.Xaml.Behaviors.Core;
using SharpHook;
using StageManager.Model;
using StageManager.Native;
using StageManager.Native.PInvoke;
using StageManager.Native.Interop;
using StageManager.Native.Window;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StageManager
{
	/// <summary>
	/// Interaction logic for MainWindow.xaml
	/// </summary>
	public partial class MainWindow : Window, ISceneTransition
	{
		private const int TIMERINTERVAL_MILLISECONDS = 500;
		private const int MAX_SCENES = 6;
		private const string APP_NAME = "StageManager";
		private IntPtr _thisHandle;
		private ThumbnailHost _thumbnailHost;
		private TaskPoolGlobalHook _hook;
		private WindowMode _mode;
		private double _lastWidth;
		private Timer _overlapCheckTimer;
		private Point _mouse = new Point(0, 0);
		private SceneModel _removedCurrentScene;

		public bool EnableWindowDropToScene = true;
		public bool EnableWindowPullToScene = true;
		public bool EnableMinimizeToSidebar = true;

		public MainWindow()
		{
			InitializeComponent();

			DataContext = this;

			Microsoft.Win32.SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
			Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
			_overlapCheckTimer = new Timer(OverlapCheck, null, 2500, TIMERINTERVAL_MILLISECONDS);

			SwitchSceneCommand = new ActionCommand(async model => await SceneManager!.SwitchTo(((SceneModel)model).Scene));
		}

		protected override void OnInitialized(EventArgs e)
		{
			base.OnInitialized(e);

			_thisHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
			_lastWidth = Width;

			StartHook();	
		}

		protected override void OnSourceInitialized(EventArgs e)
		{
			base.OnSourceInitialized(e);

			_thumbnailHost = new ThumbnailHost(this);
			DwmThumbnail.HostHandle = _thumbnailHost.Handle;
		}

		protected override void OnClosed(EventArgs e)
		{
			Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
			Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;

			StopHook();

			trayIcon.Dispose();

			Win32Helper.RestoreAllTransitions();

			// null if this is a second instance, which is shut down right away
			SceneManager?.Stop();

			base.OnClosed(e);

			Environment.Exit(0);
		}

		private bool _initialStateApplied;

		protected override async void OnContentRendered(EventArgs e)
		{
			base.OnContentRendered(e);

			// raised again every time the window is shown after being hidden
			if (_initialStateApplied)
				return;

			_initialStateApplied = true;

			_thisHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;

			if (LoadEnabledState())
				await EnableAsync().ConfigureAwait(true);
			else
			{
				Hide();
				UpdateTrayIcon();
			}
		}

		private const string STATE_KEY = @"Software\StageManager";
		private const string STATE_VALUE = "Enabled";

		private static bool LoadEnabledState()
		{
			using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(STATE_KEY);
			return key?.GetValue(STATE_VALUE) is not int value || value != 0;
		}

		private static void SaveEnabledState(bool enabled)
		{
			using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(STATE_KEY);
			key.SetValue(STATE_VALUE, enabled ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
		}

		private bool _isEnabled;
		private System.Drawing.Icon _enabledIcon;
		private System.Drawing.Icon _disabledIcon;

		private static System.Drawing.Icon CreateGrayIcon(System.Drawing.Icon source)
		{
			using var bitmap = source.ToBitmap();
			for (int y = 0; y < bitmap.Height; y++)
			{
				for (int x = 0; x < bitmap.Width; x++)
				{
					var c = bitmap.GetPixel(x, y);
					bitmap.SetPixel(x, y, System.Drawing.Color.FromArgb(c.A * 35 / 100, 90, 90, 90));
				}
			}

			return System.Drawing.Icon.FromHandle(bitmap.GetHicon());
		}

		private void UpdateTrayIcon()
		{
			if (_enabledIcon is null)
			{
				var stream = Application.GetResourceStream(new Uri("pack://application:,,,/StageManager.ico")).Stream;
				_enabledIcon = new System.Drawing.Icon(stream);
				_disabledIcon = CreateGrayIcon(_enabledIcon);
			}

			trayIcon.Icon = _isEnabled ? _enabledIcon : _disabledIcon;
			trayIcon.ToolTipText = _isEnabled ? "Enabled" : "Disabled";
		}
		private bool _isToggling;

		private async Task EnableAsync()
		{
			var windowsManager = new WindowsManager();
			var sceneManager = new SceneManager(windowsManager);
			sceneManager.Transition = this;
			await sceneManager.Start().ConfigureAwait(true);

			sceneManager.SceneChanged += SceneManager_SceneChanged;
			sceneManager.CurrentSceneSelectionChanged += SceneManager_CurrentSceneSelectionChanged;
			windowsManager.WindowUpdated += WindowsManager_WindowUpdated;
			windowsManager.WindowDestroyed += WindowsManager_WindowDestroyed;

			SceneManager = sceneManager;
			_isEnabled = true;
			UpdateTrayIcon();

			AddInitialScenes();
			Show();

			var foreground = Win32.GetForegroundWindow();
			var foregroundScene = SceneManager.FindSceneForWindow(foreground);
			if (foregroundScene is object)
				await SceneManager.SwitchTo(foregroundScene).ConfigureAwait(true);
		}

		private void Disable()
		{
			_isEnabled = false;
			UpdateTrayIcon();

			var sceneManager = SceneManager;
			SceneManager = null;
			sceneManager?.Stop();

			Win32Helper.RestoreAllTransitions();

			Scenes.Clear();
			_removedCurrentScene = null;
			Hide();
		}

		private static readonly TimeSpan STARTUP_GRACE_PERIOD = TimeSpan.FromSeconds(15);
		private readonly DateTime _startedAt = DateTime.UtcNow;

		/// <summary>
		/// Called when the app is started again. Launches right after startup (e.g. duplicate autostart entries) are ignored, so they don't flip the saved state.
		/// </summary>
		public void OnRelaunched()
		{
			if (DateTime.UtcNow - _startedAt < STARTUP_GRACE_PERIOD)
				return;

			ToggleEnabled();
		}

		public async void ToggleEnabled()
		{
			if (_isToggling)
				return;

			_isToggling = true;
			try
			{
				if (_isEnabled)
					Disable();
				else
					await EnableAsync().ConfigureAwait(true);

				SaveEnabledState(_isEnabled);
			}
			finally
			{
				_isToggling = false;
			}
		}

		private void TrayIcon_LeftMouseUp(object sender, RoutedEventArgs e)
		{
			ToggleEnabled();
		}

		private void AddInitialScenes()
		{
			var initialScenes = SceneManager.GetScenes().ToArray();
			for (int i = 0; i < initialScenes.Length; i++)
			{
				var model = SceneModel.FromScene(initialScenes[i]);
				model.IsVisible = i <= MAX_SCENES; // i is zero based, so it should be i+1 but one scene gets selected (and removed from the sidebar) that makes i+0 again
				Scenes.Add(model);
			}
		}

		private void SceneManager_CurrentSceneSelectionChanged(object? sender, CurrentSceneSelectionChangedEventArgs args)
		{
			var currentModel = args.Current is null ? null : Scenes.FirstOrDefault(m => m.Id == args.Current.Id);

			if (currentModel is object)
			{
				var currentIndex = Scenes.IndexOf(currentModel);
				Scenes.RemoveAt(currentIndex);

				if (_removedCurrentScene is object)
					Scenes.Insert(currentIndex, _removedCurrentScene);
			}
			else
			{
				if (_removedCurrentScene is object)
					Scenes.Add(_removedCurrentScene);
			}

			_removedCurrentScene = currentModel;

			SyncVisibilityByUpdatedTimeStamp();
		}

		protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
		{
			base.OnRenderSizeChanged(sizeInfo);
			FitToWorkArea();
		}

		private void FitToWorkArea()
		{
			var area = this.GetMonitorWorkSize();
			if (area.Height <= 0)
				return;

			var dpi = VisualTreeHelper.GetDpi(this);

			this.Left = 0;
			this.Top = 0;
			this.Height = area.Height / dpi.DpiScaleY;
		}

		private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
		{
			// fired on resolution, scaling and monitor changes, sometimes multiple times in a row
			Dispatcher.BeginInvoke(new Action(RefitToDisplay));
		}

		private void SystemEvents_UserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
		{
			// the work area changes with the taskbar size or position
			if (e.Category is Microsoft.Win32.UserPreferenceCategory.Desktop or Microsoft.Win32.UserPreferenceCategory.Window)
				Dispatcher.BeginInvoke(new Action(RefitToDisplay));
		}

		private void RefitToDisplay()
		{
			// stop a running slide animation, it holds the old position
			BeginAnimation(LeftProperty, null);

			FitToWorkArea();

			if (Mode == WindowMode.OffScreen)
				Left = -1 * Width;
		}

		private void SceneManager_SceneChanged(object sender, SceneChangedEventArgs e)
		{
			this.Dispatcher.Invoke(() =>
			{
				switch (e.Change)
				{
					case ChangeType.Created:
						Scenes.Add(SceneModel.FromScene(e.Scene));
						SyncVisibilityByUpdatedTimeStamp();
						break;
					case ChangeType.Updated:
						if (AllScenes.FirstOrDefault(s => s.Id == e.Scene.Id) is SceneModel toUpdate)
							toUpdate.UpdateFromScene(e.Scene);
						break;
					case ChangeType.Removed:
						if (AllScenes.FirstOrDefault(s => s.Id == e.Scene.Id) is SceneModel toRemove)
						{
							if (toRemove.Equals(_removedCurrentScene))
								_removedCurrentScene = null;
							else
								Scenes.Remove(toRemove);
						}
						SyncVisibilityByUpdatedTimeStamp();
						break;
				}
			});
		}

		private SceneModel FindSceneByPoint(Point p)
		{
			var thisWindow = new WindowsWindow(_thisHandle);
			var pointOnWindow = new Point(p.X - thisWindow.Location.X, p.Y - thisWindow.Location.Y);

			var dpi = VisualTreeHelper.GetDpi(this);

			pointOnWindow.X /= dpi.DpiScaleX;
			pointOnWindow.Y /= dpi.DpiScaleY;

			SceneModel model = null;

			var element = VisualTreeHelper.HitTest(this, pointOnWindow)?.VisualHit;

			while (element is not null)
			{
				if (element is FrameworkElement { DataContext: SceneModel m })
				{
					model = m;
					break;
				}

				element = element.GetParentObject();
			}

			return model;
		}
		private void SyncVisibilityByUpdatedTimeStamp()
		{
			var scenes = Scenes.OrderByDescending(s => s.Updated).ToArray();
			for (int i = 0; i < scenes.Length; i++)
				scenes[i].IsVisible = i < MAX_SCENES;
		}

		public ObservableCollection<SceneModel> Scenes { get; } = new ObservableCollection<SceneModel>();

		public IEnumerable<SceneModel> AllScenes => Scenes.Union(new[] { _removedCurrentScene }).Where(s => s is not null);

		public ICommand SwitchSceneCommand { get; }

		public SceneManager SceneManager { get; private set; }

		public IntPtr Handle => _thisHandle;

		public WindowMode Mode
		{
			get => _mode;
			set
			{
				if (value == _mode)
					return;

				_mode = value;

				this.Topmost = value == WindowMode.Flyover;

				ApplyWindowMode();
			}
		}

		private void ApplyWindowMode()
		{
			var newLeft = Mode == StageManager.WindowMode.OffScreen ? (-1 * Width) : 0.0;
			if (Left == newLeft)
				return;

			var isIncoming = newLeft > Left;
			var easingMode = isIncoming ? EasingMode.EaseOut : EasingMode.EaseIn;

			var animation = new DoubleAnimationUsingKeyFrames();
			animation.Duration = new Duration(TimeSpan.FromSeconds(0.5));
			var easingFunction = new PowerEase { EasingMode = easingMode };
			animation.KeyFrames.Add(new EasingDoubleKeyFrame(Left, KeyTime.FromPercent(0)));
			animation.KeyFrames.Add(new EasingDoubleKeyFrame(newLeft, KeyTime.FromPercent(1.0), easingFunction));

			BeginAnimation(LeftProperty, animation);
		}

		private void StartHook()
		{
			_hook = new TaskPoolGlobalHook();

			_hook.MouseMoved += _hook_MouseMoved;
			_hook.MousePressed += OnMousePressed;
			_hook.MouseReleased += OnMouseReleased;
			_hook.KeyPressed += OnKeyPressed;

			Task.Run(_hook.Run);
		}

		private void StopHook()
		{
			_hook.MouseMoved -= _hook_MouseMoved;
			_hook.MousePressed -= OnMousePressed;
			_hook.MouseReleased -= OnMouseReleased;
			_hook.KeyPressed -= OnKeyPressed;

			// the mouse button won't be noticed to be released anymore
			EnableTransitionsLater();

			try
			{
				_hook.Dispose();
			}
			catch (HookException)
			{
			}
		}

		private void _hook_MouseMoved(object? sender, MouseHookEventArgs e)
		{
			_mouse.X = e.Data.X;
			_mouse.Y = e.Data.Y;

			if (_isEnabled && Mode == WindowMode.OffScreen && e.Data.X <= 44)
			{
				Dispatcher.Invoke(() => Mode = WindowMode.Flyover);
			}
		}

		private void OverlapCheck(object? _)
		{
			var sceneManager = SceneManager;
			if (!_isEnabled || sceneManager is null)
				return;

			var currentWindows = sceneManager.GetCurrentWindows().ToArray(); // in case the enumeration changes
			UpdateModeByWindows(currentWindows);
		}

		private void UpdateModeByWindows(IEnumerable<IWindow> windows)
		{
			// keep the sidebar in place while windows are dragged from or to it
			if (_dragPreview is object || _movingWindow is object || _flyingWindows.Count > 0)
				return;

			bool doesOverlap(IWindowLocation loc) => loc.State == Native.Window.WindowState.Maximized || (loc.State == Native.Window.WindowState.Normal && (loc.X * 2) < _lastWidth);

			var anyOverlappingWindows = windows.Any(w => doesOverlap(w.Location));

			var containsMouse = _mouse.X <= _lastWidth;
			var setMode = Mode == WindowMode.OnScreen && !containsMouse
							|| Mode == WindowMode.OffScreen
							|| (Mode == WindowMode.Flyover && !containsMouse);

			if (setMode)
			{
				Dispatcher.Invoke(() =>
				{
					Mode = anyOverlappingWindows ? WindowMode.OffScreen : WindowMode.OnScreen;
				});
			}
		}

		private void NavigateToProjectPage()
		{
			Process.Start(new ProcessStartInfo("https://github.com/awaescher/StageManager")
			{
				UseShellExecute = true
			});
		}

		public static bool StartsWithWindows
		{ 
			get => AutoStart.IsStartup(APP_NAME);
			set => AutoStart.SetStartup(APP_NAME, value);
		}

		private void MenuItem_ProjectPage_Click(object sender, RoutedEventArgs e)
		{
			NavigateToProjectPage();
		}

		private void MenuItem_Quit_Click(object sender, RoutedEventArgs e)
		{
			Close();
		}

		private void ContextMenu_Closed(object sender, RoutedEventArgs e)
		{
			StartHook();
		}

		private void ContextMenu_Opened(object sender, RoutedEventArgs e)
		{
			StopHook();
		}
	}

	public enum WindowMode
	{
		OnScreen,
		OffScreen,
		Flyover
	}
}
