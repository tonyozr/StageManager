using StageManager.Native.Interop;
using StageManager.Native.PInvoke;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Media;

namespace StageManager
{
	/// <summary>
	/// The visuals for dragging a window out of a sidebar scene: a live, floating preview following the cursor
	/// and a highlight of the windows it is going to be combined with.
	/// All coordinates are physical screen pixels.
	/// </summary>
	internal sealed class WindowDragPreview : IDisposable
	{
		private const double PREVIEW_OPACITY = 0.94;
		private const int PICTURE_DELAY = 70;
		private const double HIGHLIGHT_OPACITY = 0.35;

		// distance behind the sidebar after which the preview has reached its full drag size
		private const double GROW_DISTANCE = 260;

		private readonly IntPtr _source;
		private readonly Rectangle _origin;
		private readonly Rectangle _restored;
		private readonly Rectangle? _dropArea;
		private readonly int _sidebarRight;
		private readonly double _grabX;
		private readonly double _grabY;
		private readonly bool _animate = System.Windows.SystemParameters.ClientAreaAnimation;

		private readonly OverlayForm _preview;
		private readonly OverlayForm? _highlight;
		private readonly SpringRect _previewRect;
		private readonly SpringRect _highlightRect;
		private readonly Spring _previewOpacity = new Spring(0) { Frequency = 45 };
		private readonly Spring _highlightOpacity = new Spring(0);
		private readonly Stopwatch _clock = Stopwatch.StartNew();

		private IntPtr _thumbnail;
		private bool _followSource;
		private bool _frozen;
		private bool _disposed;

		/// <param name="source">The window which is being dragged</param>
		/// <param name="origin">The bounds of the window's thumbnail in the sidebar</param>
		/// <param name="cursor">The position the thumbnail was grabbed at</param>
		/// <param name="sidebarRight">The right edge of the sidebar</param>
		/// <param name="targets">The windows the dragged one can be combined with, null if it cannot be dropped</param>
		public WindowDragPreview(IntPtr source, Rectangle origin, System.Drawing.Point cursor, int sidebarRight, IEnumerable<IntPtr>? targets)
		{
			_source = source;
			_origin = origin;
			_sidebarRight = sidebarRight;
			_restored = GetRestoredBounds(source);
			_grabX = Math.Clamp((cursor.X - origin.X) / (double)Math.Max(1, origin.Width), 0, 1);
			_grabY = Math.Clamp((cursor.Y - origin.Y) / (double)Math.Max(1, origin.Height), 0, 1);

			var targetBounds = targets?.Where(t => Win32.IsWindowVisible(t) && !Win32.IsIconic(t)).Select(Win32Helper.GetVisibleBounds).ToArray();
			if (targets is not null)
				_dropArea = targetBounds!.Length > 0 ? targetBounds.Aggregate(Rectangle.Union) : _restored;

			// created first to be placed below the preview
			if (_dropArea is Rectangle area)
			{
				_highlight = OverlayForm.CreateHighlight();
				_highlightRect = new SpringRect(Rectangle.Inflate(area, -area.Width / 20, -area.Height / 20));
				_highlight.Place(_highlightRect.Value, 0);
			}
			else
			{
				_highlightRect = new SpringRect(Rectangle.Empty);
			}

			_preview = CreatePreview(origin, 0);
			_previewRect = new SpringRect(origin);

			_previewOpacity.Target = PREVIEW_OPACITY;
			MoveTo(cursor);
			CompositionTarget.Rendering += OnRendering;
		}

		/// <summary>
		/// Covers a window (or the place it just disappeared from) with a preview of itself to let it fly somewhere else
		/// </summary>
		/// <param name="restored">The bounds of the window when it is not minimized</param>
		public WindowDragPreview(IntPtr source, Rectangle bounds, Rectangle? restored = null)
		{
			_source = source;
			_origin = bounds;
			_restored = restored ?? bounds;
			_highlightRect = new SpringRect(Rectangle.Empty);
			_previewRect = new SpringRect(_origin);
			_previewOpacity = new Spring(1);
			_preview = CreatePreview(_origin, 1);

			CompositionTarget.Rendering += OnRendering;
		}

		private OverlayForm CreatePreview(Rectangle bounds, double opacity)
		{
			var preview = new OverlayForm(System.Drawing.Color.FromArgb(32, 32, 32));

			if (NativeMethods.DwmRegisterThumbnail(preview.Handle, _source, out _thumbnail) != 0)
				_thumbnail = IntPtr.Zero;

			UpdateThumbnail(bounds.Size);
			preview.Place(bounds, opacity);
			return preview;
		}

		/// <summary>
		/// True if releasing the window now combines it with the current scene
		/// </summary>
		public bool CanDrop { get; private set; }

		public void MoveTo(System.Drawing.Point cursor)
		{
			var progress = Math.Clamp((cursor.X - _sidebarRight + GROW_DISTANCE / 2) / GROW_DISTANCE, 0, 1);
			progress = progress * progress * (3 - 2 * progress);

			var fullWidth = Math.Min(_restored.Width, Math.Clamp(_restored.Width * 0.35, 320, 640));
			var fullHeight = fullWidth * _restored.Height / Math.Max(1, _restored.Width);

			// slightly lifted as soon as it was grabbed
			var width = Lerp(_origin.Width * 1.08, fullWidth, progress);
			var height = Lerp(_origin.Height * 1.08, fullHeight, progress);

			_previewRect.SetTarget(cursor.X - width * _grabX, cursor.Y - height * _grabY, width, height);

			var canDrop = _dropArea is not null && cursor.X > _sidebarRight;
			if (canDrop == CanDrop)
				return;

			CanDrop = canDrop;

			if (_dropArea is Rectangle area)
			{
				_highlightRect.SetTarget(canDrop ? Rectangle.Inflate(area, 10, 10) : Rectangle.Inflate(area, -area.Width / 20, -area.Height / 20));
				_highlightOpacity.Target = canDrop ? HIGHLIGHT_OPACITY : 0;
			}
		}

		/// <summary>
		/// Lets the preview grow into the place of the real window, runs the given action
		/// which has to show that window and fades into it.
		/// </summary>
		public async Task DropAsync(Func<Task> showWindow)
		{
			await EnterAsync(async () =>
			{
				await FreezeAsync(new[] { this });
				await showWindow();
				return true;
			});
		}

		/// <summary>
		/// Like <see cref="DropAsync"/>, but if the action returns false the window is not shown.
		/// The preview stays where it is in that case and this returns false.
		/// The action has to call <see cref="FreezeAsync"/> before it shows the window.
		/// </summary>
		public async Task<bool> EnterAsync(Func<Task<bool>> showWindow)
		{
			var entered = true;

			try
			{
				_previewRect.Settle();
				_previewRect.SetTarget(_restored);
				_previewOpacity.Target = 1;

				if (_dropArea is Rectangle area)
				{
					// a short pulse
					_highlightRect.SetTarget(Rectangle.Inflate(area, 28, 28));
					_highlightOpacity.Velocity = 6;
					_highlightOpacity.Target = 0;
				}

				await Wait(250);

				// the preview covers the system's own restore animation
				entered = await showWindow();
				if (!entered)
				{
					Unfreeze();
					return false;
				}

				// the window has its own shadow now
				_preview.RemoveShadow();

				_followSource = true;
				await Wait(220);

				_previewOpacity.Target = 0;
				await Wait(140);
				return true;
			}
			finally
			{
				if (entered)
					Dispose();
			}
		}

		/// <summary>
		/// Lets the preview fly back into the sidebar
		/// </summary>
		public Task ReturnAsync() => FlyToAsync(_origin);

		/// <summary>
		/// Lets the preview fly to the given place and disappear
		/// </summary>
		/// <param name="arrived">Called before the preview starts to disappear</param>
		public async Task FlyToAsync(Rectangle target, Action? arrived = null)
		{
			try
			{
				_previewRect.Settle();
				_previewRect.SetTarget(target);
				_highlightOpacity.Target = 0;
				await Wait(240);

				arrived?.Invoke();

				_previewOpacity.Target = 0;
				await Wait(140);
			}
			finally
			{
				Dispose();
			}
		}

		/// <summary>
		/// Replaces live previews which arrived at their target by pictures of them. Apps need a moment to draw their
		/// window after it was restored, and the live previews would show the empty windows until then.
		/// </summary>
		public static async Task FreezeAsync(IReadOnlyCollection<WindowDragPreview> previews)
		{
			foreach (var preview in previews)
				preview.Arrive();

			NativeMethods.DwmFlush();

			var frozen = previews.Where(p => p.TakePicture()).ToArray();

			// The pictures have to be on the screen before the live previews above them disappear. It takes
			// the DWM some frames to pick them up and there's no way to get to know when this happened.
			await Task.Delay(PICTURE_DELAY);

			foreach (var preview in frozen.Where(p => !p._disposed))
			{
				preview.SetThumbnailOpacity(0);
				preview._frozen = true;
			}
		}

		private void Arrive()
		{
			_previewRect.Step(double.PositiveInfinity);
			_previewOpacity.Step(double.PositiveInfinity);
			_preview.Place(_previewRect.Value, _previewOpacity.Value);
			UpdateThumbnail(_previewRect.Value.Size);
		}

		private bool TakePicture()
		{
			// protected windows would be missing on the picture
			if (_thumbnail == IntPtr.Zero || (Win32.GetWindowDisplayAffinity(_source, out var affinity) && affinity != 0))
				return false;

			return _preview.ShowPicture(_previewRect.Value);
		}

		private void Unfreeze()
		{
			_frozen = false;
			SetThumbnailOpacity(255);
		}

		private void SetThumbnailOpacity(byte opacity)
		{
			if (_thumbnail == IntPtr.Zero)
				return;

			var props = new DWM_THUMBNAIL_PROPERTIES { dwFlags = (int)(DWM_TNP.DWM_TNP_VISIBLE | DWM_TNP.DWM_TNP_OPACITY), fVisible = opacity > 0, opacity = opacity };
			NativeMethods.DwmUpdateThumbnailProperties(_thumbnail, ref props);
		}

		public async Task FadeAsync()
		{
			_previewOpacity.Target = 0;
			await Wait(140);
			Dispose();
		}

		/// <summary>
		/// Waits until the preview is on the screen
		/// </summary>
		public Task ShownAsync() => Task.Delay(40);

		private Task Wait(int milliseconds) => _animate ? Task.Delay(milliseconds) : Task.CompletedTask;

		private void OnRendering(object? sender, EventArgs e)
		{
			// avoid big steps if the thread was blocked
			var elapsed = Math.Min(_clock.Elapsed.TotalSeconds, 0.05);
			_clock.Restart();

			if (!_animate)
				elapsed = double.PositiveInfinity;

			if (_followSource && Win32.IsWindowVisible(_source) && !Win32.IsIconic(_source))
			{
				// resizing would redraw the picture, so ignore differences that can't be seen
				var bounds = Win32Helper.GetVisibleBounds(_source);
				var current = _previewRect.Value;
				if (!_frozen || Math.Abs(bounds.X - current.X) > 2 || Math.Abs(bounds.Y - current.Y) > 2 || Math.Abs(bounds.Width - current.Width) > 2 || Math.Abs(bounds.Height - current.Height) > 2)
					_previewRect.SetTarget(bounds);
			}

			_previewRect.Step(elapsed);
			_previewOpacity.Step(elapsed);
			_preview.Place(_previewRect.Value, _previewOpacity.Value);
			UpdateThumbnail(_previewRect.Value.Size);

			if (_highlight is not null)
			{
				_highlightRect.Step(elapsed);
				_highlightOpacity.Step(elapsed);
				_highlight.Place(_highlightRect.Value, _highlightOpacity.Value);
			}
		}

		private void UpdateThumbnail(System.Drawing.Size size)
		{
			if (_thumbnail == IntPtr.Zero || _frozen)
				return;

			var props = new DWM_THUMBNAIL_PROPERTIES
			{
				fVisible = true,
				dwFlags = (int)(DWM_TNP.DWM_TNP_VISIBLE | DWM_TNP.DWM_TNP_OPACITY | DWM_TNP.DWM_TNP_RECTDESTINATION | DWM_TNP.DWM_TNP_SOURCECLIENTAREAONLY),
				opacity = 255,
				rcDestination = new RECT { right = size.Width, bottom = size.Height },
				fSourceClientAreaOnly = false
			};
			NativeMethods.DwmUpdateThumbnailProperties(_thumbnail, ref props);
		}

		public static Rectangle GetRestoredBounds(IntPtr window)
		{
			if (!Win32.IsIconic(window))
				return Win32Helper.GetVisibleBounds(window);

			var placement = new Win32.WindowPlacement { Length = Marshal.SizeOf<Win32.WindowPlacement>() };
			if (!Win32.GetWindowPlacement(window, ref placement))
				return new Rectangle(0, 0, 960, 640);

			var rect = placement.NormalPosition;
			var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);

			// placements are relative to the working area
			var screen = System.Windows.Forms.Screen.FromRectangle(bounds);
			bounds.Offset(screen.WorkingArea.X - screen.Bounds.X, screen.WorkingArea.Y - screen.Bounds.Y);

			if ((placement.Flags & Win32.WPF_RESTORETOMAXIMIZED) != 0)
				return screen.WorkingArea;

			// resizable windows have invisible borders on all sides but the top, just one pixel of them is visible
			if (Win32.GetWindowStyleLongPtr(window).HasFlag(Win32.WS.WS_THICKFRAME))
			{
				var border = Win32.GetSystemMetric(Win32.SM_CXSIZEFRAME) + Win32.GetSystemMetric(Win32.SM_CXPADDEDBORDER) - 1;
				bounds = Rectangle.FromLTRB(bounds.Left + border, bounds.Top, bounds.Right - border, bounds.Bottom - border);
			}

			return bounds;
		}

		private static double Lerp(double from, double to, double progress) => from + (to - from) * progress;

		public void Dispose()
		{
			if (_disposed)
				return;

			_disposed = true;
			CompositionTarget.Rendering -= OnRendering;

			if (_thumbnail != IntPtr.Zero)
				NativeMethods.DwmUnregisterThumbnail(_thumbnail);

			_preview.Dispose();
			_highlight?.Dispose();
		}
	}
}
