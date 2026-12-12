using AsyncAwaitBestPractices;
using SharpHook;
using SharpHook.Native;
using StageManager.Model;
using StageManager.Native;
using StageManager.Native.Interop;
using StageManager.Native.PInvoke;
using StageManager.Native.Window;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StageManager
{
	/// <summary>
	/// Dragging windows out of the sidebar and back and the animations of the scenes within
	/// </summary>
	public partial class MainWindow
	{
		private static readonly TimeSpan SceneAnimationDuration = TimeSpan.FromSeconds(0.35);

		private Dictionary<FrameworkElement, double> _scenePositions = new Dictionary<FrameworkElement, double>();
		private Point? _dragStart;
		private WindowDragPreview _dragPreview;

		// Windows snaps windows which are dragged to the very edge of the screen, don't get in the way of that
		private const int SNAP_DISTANCE = 2;
		private const double MIN_DROP_WIDTH = 180;

		private IWindow _movingWindow;
		private IWindowLocation _movingWindowStart;
		private AreaHighlight _dropHighlight;
		private readonly List<(IWindow Window, WindowDragPreview Preview, bool IsIncoming)> _transition = new List<(IWindow, WindowDragPreview, bool)>();
		private readonly List<IntPtr> _windowOrder = new List<IntPtr>();
		private readonly HashSet<IntPtr> _flyingWindows = new HashSet<IntPtr>();
		private IntPtr[] _windowsWithoutTransitions = Array.Empty<IntPtr>();

		private void Scene_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
		{
			if (!EnableWindowPullToScene)
				return;

			// capture right away, otherwise fast movements leave the sidebar unnoticed
			_dragStart = e.GetPosition(this);
			((UIElement)sender).CaptureMouse();
		}

		private void Scene_MouseMove(object sender, MouseEventArgs e)
		{
			if (_dragStart is not Point start)
				return;

			if (_dragPreview is null)
			{
				var distance = e.GetPosition(this) - start;
				if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance)
					return;

				BeginSceneDrag((FrameworkElement)sender, start);
			}

			_dragPreview?.MoveTo(System.Windows.Forms.Cursor.Position);
		}

		private void Scene_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
		{
			var element = (FrameworkElement)sender;
			var preview = _dragPreview;

			_dragStart = null;
			_dragPreview = null;
			element.ReleaseMouseCapture();

			if (preview is null)
				return;

			// this was no click, so don't switch to the scene
			e.Handled = true;

			preview.MoveTo(System.Windows.Forms.Cursor.Position);
			EndSceneDrag(element, preview, preview.CanDrop).SafeFireAndForget();
		}

		private void Scene_LostMouseCapture(object sender, MouseEventArgs e)
		{
			var preview = _dragPreview;

			_dragStart = null;
			_dragPreview = null;

			// the drag was interrupted, for example because the scene disappeared
			if (preview is object)
				EndSceneDrag((FrameworkElement)sender, preview, false).SafeFireAndForget();
		}

		private void BeginSceneDrag(FrameworkElement element, Point start)
		{
			// that's the one SceneManager.PopWindowFrom() will take
			if (element.DataContext is not SceneModel model || model.Scene.Windows.LastOrDefault() is not { } window)
				return;

			var thumbnail = FindThumbnail(element, window.Handle) ?? element;
			var topLeft = thumbnail.PointToScreen(new Point(0, 0));
			var bottomRight = thumbnail.PointToScreen(new Point(thumbnail.ActualWidth, thumbnail.ActualHeight));
			var origin = System.Drawing.Rectangle.FromLTRB((int)topLeft.X, (int)topLeft.Y, (int)bottomRight.X, (int)bottomRight.Y);

			var cursor = PointToScreen(start);
			var sidebarRight = (int)PointToScreen(new Point(ActualWidth, 0)).X;
			var targets = SceneManager.CurrentScene?.Windows.Select(w => w.Handle).ToArray();

			_dragPreview = new WindowDragPreview(window.Handle, origin, new System.Drawing.Point((int)cursor.X, (int)cursor.Y), sidebarRight, targets);

			AnimateScene(element, scale: 0.88, opacity: 0.3);
		}

		private async Task EndSceneDrag(FrameworkElement element, WindowDragPreview preview, bool drop)
		{
			var scene = (element.DataContext as SceneModel)?.Scene;

			try
			{
				if (drop && scene is object)
					await preview.DropAsync(() => SceneManager.PopWindowFrom(scene));
				else
					await preview.ReturnAsync();
			}
			finally
			{
				// still there if it was not dropped or if there are windows left
				AnimateScene(element, scale: 1, opacity: null);
			}
		}

		private void WindowsManager_WindowUpdated(IWindow window, WindowUpdateType type)
		{
			// Switching scenes minimizes windows, too, but never those of the current scene. As this is notified
			// with a delay, the window might also be visible again.
			if (type == WindowUpdateType.MinimizeStart && EnableMinimizeToSidebar && window.IsMinimized && IsInCurrentScene(window) && !SceneManager.IsMinimizedByManager(window) && !_flyingWindows.Contains(window.Handle))
				MinimizeWindowToSidebar(window).SafeFireAndForget();

			if (!EnableWindowDropToScene)
				return;

			if (type == WindowUpdateType.MoveStart)
			{
				_movingWindow = window;
				_movingWindowStart = window.Location;
			}
			else if (type == WindowUpdateType.Move && window == _movingWindow)
			{
				if (IsOverDropArea(out var target))
				{
					// above the dragged window
					Mode = WindowMode.Flyover;
					_dropHighlight ??= new AreaHighlight();
					_dropHighlight.Show(GetDropBounds(target), _thumbnailHost.Handle);
				}
				else
				{
					_dropHighlight?.Hide();
				}
			}
			else if (type == WindowUpdateType.MoveEnd && window == _movingWindow)
			{
				var drop = IsOverDropArea(out var target);
				EndWindowMove();

				if (drop)
					ReturnWindowToSidebar(window, target).SafeFireAndForget();
			}
		}

		private void WindowsManager_WindowDestroyed(IWindow window)
		{
			_windowOrder.Remove(window.Handle);

			if (window == _movingWindow)
				EndWindowMove();
		}

		private void EndWindowMove()
		{
			_movingWindow = null;
			_movingWindowStart = null;
			_dropHighlight?.Hide();
		}

		/// <param name="target">The scene below the cursor or null if the window will get a scene on its own</param>
		private bool IsOverDropArea(out SceneModel target)
		{
			target = null;

			if (Mode == WindowMode.OffScreen || !IsInCurrentScene(_movingWindow))
				return false;

			// if just one of the sides changed, the window is being resized. If none did, the move was cancelled
			var location = _movingWindow.Location;
			if (location.X == _movingWindowStart.X || location.X + location.Width == _movingWindowStart.X + _movingWindowStart.Width)
				return false;

			var cursor = System.Windows.Forms.Cursor.Position;
			var area = GetDropArea();
			if (cursor.X <= area.Left + SNAP_DISTANCE || cursor.X > area.Right || cursor.Y < area.Top || cursor.Y > area.Bottom)
				return false;

			target = FindSceneByPoint(new Point(cursor.X, cursor.Y));
			return true;
		}

		/// <summary>
		/// The part of the sidebar which is covered by the scenes, in its full height
		/// </summary>
		private System.Drawing.Rectangle GetDropArea() => ToScreen(new Rect(0, 0, Math.Max(MIN_DROP_WIDTH, scenesControl.ActualWidth + scenesControl.Padding.Left), ActualHeight));

		private System.Drawing.Rectangle GetDropBounds(SceneModel target)
		{
			if (target is object && scenesControl.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement container)
				return ToScreen(new Rect(container.TranslatePoint(new Point(-8, -10), this), new Size(container.ActualWidth + 16, container.ActualHeight + 4)));

			var top = scenesControl.TranslatePoint(new Point(0, 0), this).Y;
			var height = Math.Max(200, scenesControl.ActualHeight);
			var center = top + scenesControl.ActualHeight / 2;
			return ToScreen(new Rect(4, center - height / 2 - 16, Math.Max(MIN_DROP_WIDTH, scenesControl.ActualWidth + scenesControl.Padding.Left) - 4, height + 24));
		}

		/// <summary>
		/// Converts to screen pixels, regardless of an animation of the sidebar that is still running
		/// </summary>
		private System.Drawing.Rectangle ToScreen(Rect rect)
		{
			var dpi = VisualTreeHelper.GetDpi(this);

			if (Mode == WindowMode.OffScreen)
				rect.Offset(-Width, 0);

			return System.Drawing.Rectangle.FromLTRB((int)(rect.Left * dpi.DpiScaleX), (int)(rect.Top * dpi.DpiScaleY), (int)(rect.Right * dpi.DpiScaleX), (int)(rect.Bottom * dpi.DpiScaleY));
		}

		private bool IsInCurrentScene(IWindow window) => SceneManager.CurrentScene?.Windows.Any(w => w.Handle == window.Handle) == true;

		private async Task ReturnWindowToSidebar(IWindow window, SceneModel target)
		{
			try
			{
				_flyingWindows.Add(window.Handle);

				using var preview = new WindowDragPreview(window.Handle, Win32Helper.GetVisibleBounds(window.Handle));

				// the preview has to cover the window before it disappears
				await preview.ShownAsync();
				await SceneManager.ReturnWindow(window, target?.Scene);
				await FlyToSidebar(preview, window);
			}
			finally
			{
				_flyingWindows.Remove(window.Handle);
			}
		}

		private async Task MinimizeWindowToSidebar(IWindow window)
		{
			var bounds = (window as WindowsWindow)?.VisibleBounds ?? System.Drawing.Rectangle.Empty;
			if (bounds.IsEmpty)
				return;

			try
			{
				_flyingWindows.Add(window.Handle);

				// let the sidebar come in to catch the window, it will be hidden again if there is no space for it
				Mode = WindowMode.Flyover;

				using var preview = new WindowDragPreview(window.Handle, bounds);
				await preview.ShownAsync();

				if (window.IsMinimized && SceneManager.CurrentScene is Scene current && IsInCurrentScene(window))
				{
					// keep the scene together if everything was minimized at once, for example with Win+D
					if (current.Windows.All(w => w.IsMinimized))
						await SceneManager.SwitchTo(null);
					else
						await SceneManager.ReturnWindow(window, null);
				}

				await FlyToSidebar(preview, window);
			}
			finally
			{
				_flyingWindows.Remove(window.Handle);
			}
		}

		private System.Drawing.Rectangle GetThumbnailBounds(FrameworkElement thumbnail) => ToScreen(new Rect(thumbnail.TranslatePoint(new Point(0, 0), this), thumbnail.RenderSize));

		void ISceneTransition.Prepare(IReadOnlyList<IWindow> incoming, IReadOnlyList<IWindow> outgoing)
		{
			_transition.Clear();

			// create them from bottom to top to keep the order of the windows
			var order = new List<IntPtr>();
			Win32.EnumWindows((handle, _) =>
			{
				order.Add(handle);
				return true;
			}, IntPtr.Zero);

			foreach (var window in outgoing.OrderByDescending(w => order.IndexOf(w.Handle)))
			{
				// to come back in the same order
				_windowOrder.Remove(window.Handle);
				_windowOrder.Add(window.Handle);

				_transition.Add((window, new WindowDragPreview(window.Handle, Win32Helper.GetVisibleBounds(window.Handle)), false));
			}

			foreach (var window in incoming.OrderBy(w => _windowOrder.IndexOf(w.Handle)))
			{
				// without a thumbnail there's no place to come from, so let it just appear
				var restored = GetRestoredBounds(window);
				var origin = FindThumbnail(scenesControl, window.Handle) is { IsVisible: true } thumbnail ? GetThumbnailBounds(thumbnail) : restored;
				_transition.Add((window, new WindowDragPreview(window.Handle, origin, restored), true));
			}

			// the windows are hidden next, so the previews have to be on the screen by now
			NativeMethods.DwmFlush();
		}

		void ISceneTransition.Run(Func<IWindow, bool> show)
		{
			// They all arrive at the same time, but in no particular order. So the first one
			// shows all of them from bottom to top to keep the order of the windows.
			var incoming = _transition.Where(t => t.IsIncoming).ToArray();
			var shown = new Lazy<Task<HashSet<IWindow>>>(async () =>
			{
				await WindowDragPreview.FreezeAsync(incoming.Select(t => t.Preview).ToArray());
				return incoming.Select(t => t.Window).Where(show).ToHashSet();
			});

			foreach (var (window, preview, isIncoming) in _transition.ToArray())
				AnimateTransition(window, preview, isIncoming ? async w => (await shown.Value).Contains(w) : null).SafeFireAndForget();

			_transition.Clear();
		}

		private async Task AnimateTransition(IWindow window, WindowDragPreview preview, Func<IWindow, Task<bool>>? show)
		{
			try
			{
				_flyingWindows.Add(window.Handle);

				if (show is null || !await preview.EnterAsync(() => show(window)))
					await FlyToSidebar(preview, window);
			}
			finally
			{
				preview.Dispose();
				_flyingWindows.Remove(window.Handle);
			}
		}

		private static System.Drawing.Rectangle GetRestoredBounds(IWindow window)
		{
			var restored = WindowDragPreview.GetRestoredBounds(window.Handle);
			var last = (window as WindowsWindow)?.VisibleBounds ?? System.Drawing.Rectangle.Empty;

			// the last bounds are more accurate, as the others include invisible borders and don't respect maximized windows
			return last.IsEmpty ? restored : last;
		}

		private async Task FlyToSidebar(WindowDragPreview preview, IWindow window)
		{
			UpdateLayout();

			if (FindThumbnail(scenesControl, window.Handle) is not { IsVisible: true } thumbnail)
			{
				await preview.FadeAsync();
				return;
			}

			// hidden until the preview arrives
			thumbnail.Opacity = 0;
			DwmThumbnail.SetPreviewOpacity(thumbnail, 0);
			DwmThumbnail.TrackAnimations(SceneAnimationDuration);

			void ShowThumbnail()
			{
				thumbnail.ClearValue(OpacityProperty);
				thumbnail.ClearValue(DwmThumbnail.PreviewOpacityProperty);
				DwmThumbnail.TrackAnimations(TimeSpan.FromSeconds(0.1));
			}

			try
			{
				await preview.FlyToAsync(GetThumbnailBounds(thumbnail), ShowThumbnail);
			}
			finally
			{
				ShowThumbnail();
			}
		}

		/// <summary>
		/// The system starts its animation before we get to know that a window was minimized.
		/// So turn it off as soon as it looks like the user is going to minimize a window.
		/// </summary>
		private void OnMousePressed(object? sender, MouseHookEventArgs e)
		{
			if (!EnableMinimizeToSidebar || e.Data.Button != SharpHook.Native.MouseButton.Button1)
				return;

			var element = Win32.WindowFromPoint(new System.Drawing.Point(e.Data.X, e.Data.Y));
			var window = Win32.GetAncestor(element, Win32.GA.GA_ROOT);

			if (new WindowsWindow(window).Class is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
			{
				// a click on the button of an active window minimizes it
				DisableTransitions(GetCurrentSceneHandles());
				return;
			}

			// some apps like the Windows Terminal have a child window for their title bar
			if (IsMinimizeButton(element, e.Data.X, e.Data.Y) || IsMinimizeButton(window, e.Data.X, e.Data.Y))
				DisableTransitions(window);
		}

		private static bool IsMinimizeButton(IntPtr window, int x, int y)
		{
			var position = new IntPtr((y << 16) | (x & 0xFFFF));
			Win32.SendMessageTimeout(window, Win32.WM_NCHITTEST, IntPtr.Zero, position, Win32.SMTO_ABORTIFHUNG, 100, out var area);
			return area.ToInt64() == Win32.HTMINBUTTON;
		}

		private void OnMouseReleased(object? sender, MouseHookEventArgs e) => EnableTransitionsLater();

		private void OnKeyPressed(object? sender, KeyboardHookEventArgs e)
		{
			// Win + Down
			if (!EnableMinimizeToSidebar || e.Data.KeyCode != KeyCode.VcDown || (e.RawEvent.Mask & ModifierMask.Meta) == 0)
				return;

			DisableTransitions(GetCurrentSceneHandles());
			EnableTransitionsLater();
		}

		private IntPtr[] GetCurrentSceneHandles() => Dispatcher.Invoke(() => SceneManager?.CurrentScene?.Windows.Select(w => w.Handle).ToArray() ?? Array.Empty<IntPtr>());

		private void DisableTransitions(params IntPtr[] windows)
		{
			EnableTransitionsLater();

			_windowsWithoutTransitions = windows;
			foreach (var window in windows)
				Win32Helper.SetTransitions(window, false);
		}

		private void EnableTransitionsLater()
		{
			foreach (var window in _windowsWithoutTransitions)
				_ = Win32Helper.RestoreTransitionsLater(window);

			_windowsWithoutTransitions = Array.Empty<IntPtr>();
		}

		private static DwmThumbnail FindThumbnail(DependencyObject parent, IntPtr handle)
		{
			for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
			{
				var child = VisualTreeHelper.GetChild(parent, i);
				if (child is DwmThumbnail thumbnail && thumbnail.PreviewHandle == handle)
					return thumbnail;

				if (FindThumbnail(child, handle) is { } found)
					return found;
			}

			return null;
		}

		private void Scene_Loaded(object sender, RoutedEventArgs e)
		{
			if (!SystemParameters.ClientAreaAnimation)
				return;

			GetTransform<ScaleTransform>((FrameworkElement)sender).ScaleX = 0.8;
			GetTransform<ScaleTransform>((FrameworkElement)sender).ScaleY = 0.8;
			AnimateScene((FrameworkElement)sender, scale: 1, opacity: null);
		}

		/// <param name="opacity">The opacity to animate to or null to go back to the opacity defined by the style</param>
		private static void AnimateScene(FrameworkElement element, double scale, double? opacity)
		{
			var duration = SystemParameters.ClientAreaAnimation ? SceneAnimationDuration : TimeSpan.Zero;
			var transform = GetTransform<ScaleTransform>(element);
			var scaleAnimation = new DoubleAnimation(scale, duration) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 } };

			transform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
			transform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);

			// without a "To" value, the animations run to the base value
			element.BeginAnimation(OpacityProperty, new DoubleAnimation { To = opacity, Duration = duration, FillBehavior = opacity is null ? FillBehavior.Stop : FillBehavior.HoldEnd });
			element.BeginAnimation(DwmThumbnail.PreviewOpacityProperty, new DoubleAnimation(opacity ?? 1, duration));

			DwmThumbnail.TrackAnimations(duration + TimeSpan.FromSeconds(0.1));
		}

		/// <summary>
		/// Lets the scenes slide to their new positions instead of jumping there
		/// </summary>
		private void ScenesControl_LayoutUpdated(object sender, EventArgs e)
		{
			var positions = new Dictionary<FrameworkElement, double>();

			for (int i = 0; i < scenesControl.Items.Count; i++)
			{
				if (scenesControl.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement { IsVisible: true, ActualHeight: > 0 } container)
					continue;

				var transform = GetTransform<TranslateTransform>(container);
				var offset = transform.Y;
				var position = container.TranslatePoint(new Point(0, 0), this).Y - offset;
				positions[container] = position;

				if (!SystemParameters.ClientAreaAnimation || !_scenePositions.TryGetValue(container, out var previous) || Math.Abs(previous - position) < 0.5)
					continue;

				// the animation starts with the next frame, so go to the start right now to avoid flickering
				var start = previous + offset - position;
				transform.BeginAnimation(TranslateTransform.YProperty, null);
				transform.Y = start;
				DwmThumbnail.RefreshAll();

				transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(start, 0, SceneAnimationDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
				DwmThumbnail.TrackAnimations(SceneAnimationDuration + TimeSpan.FromSeconds(0.1));
			}

			_scenePositions = positions;
		}

		private static T GetTransform<T>(FrameworkElement element) where T : Transform, new()
		{
			if (element.RenderTransform is not T transform || transform.IsFrozen)
				element.RenderTransform = transform = new T();

			return transform;
		}
	}
}
