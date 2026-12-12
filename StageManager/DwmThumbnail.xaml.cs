using StageManager.Native.Interop;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace StageManager
{
	/// <summary>
	/// Interaction logic for DwmThumbnail.xaml
	/// </summary>
	public partial class DwmThumbnail : UserControl
	{
		public DwmThumbnail()
		{
			InitializeComponent();
			LayoutUpdated += DwmThumbnail_LayoutUpdated;
			SizeChanged += (_, e) => shadow.Clip = new CombinedGeometry(GeometryCombineMode.Exclude,
				new RectangleGeometry(new Rect(-50, -50, e.NewSize.Width + 100, e.NewSize.Height + 100)),
				new RectangleGeometry(new Rect(e.NewSize)));
			Loaded += (_, _) =>
			{
				AnimationFrame -= UpdateThumbnailProperties;
				AnimationFrame += UpdateThumbnailProperties;
			};
			Unloaded += (_, _) => AnimationFrame -= UpdateThumbnailProperties;
		}

		/// <summary>
		/// The window to draw the thumbnails in, which has to have the same bounds as the one containing this element.
		/// Thumbnails are always on top of the content of their window, so they need another one to show something above them.
		/// </summary>
		public static IntPtr HostHandle { get; set; }

		private static event Action? AnimationFrame;
		private static DateTime _trackAnimationsUntil;
		private static bool _isTrackingAnimations;

		/// <summary>
		/// The thumbnails are drawn by the DWM on top of the window, so they don't follow render transforms on their own.
		/// This keeps them in sync with running animations for the given time.
		/// </summary>
		public static void TrackAnimations(TimeSpan duration)
		{
			var until = DateTime.UtcNow + duration;
			if (until > _trackAnimationsUntil)
				_trackAnimationsUntil = until;

			if (_isTrackingAnimations)
				return;

			_isTrackingAnimations = true;
			CompositionTarget.Rendering += OnAnimationFrame;
		}

		public static void RefreshAll() => AnimationFrame?.Invoke();

		private static void OnAnimationFrame(object? sender, EventArgs e)
		{
			AnimationFrame?.Invoke();

			// being subscribed forces WPF to render continuously
			if (DateTime.UtcNow > _trackAnimationsUntil)
			{
				CompositionTarget.Rendering -= OnAnimationFrame;
				_isTrackingAnimations = false;
			}
		}

		/// <summary>
		/// The opacity of the window previews within an element, as they ignore <see cref="UIElement.Opacity"/>
		/// </summary>
		public static readonly DependencyProperty PreviewOpacityProperty = DependencyProperty.RegisterAttached("PreviewOpacity",
			   typeof(double),
			   typeof(DwmThumbnail),
			   new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.Inherits));

		public static double GetPreviewOpacity(DependencyObject element) => (double)element.GetValue(PreviewOpacityProperty);

		public static void SetPreviewOpacity(DependencyObject element, double value) => element.SetValue(PreviewOpacityProperty, value);

		private IntPtr _dwmThumbnail;
		private Window _window;
		private Point? _dpiScaleFactor;

		public static readonly DependencyProperty PreviewHandleProperty = DependencyProperty.Register(nameof(PreviewHandle),
			   typeof(IntPtr),
			   typeof(DwmThumbnail),
			   new PropertyMetadata(IntPtr.Zero));

		public IntPtr PreviewHandle
		{
			get { return (IntPtr)GetValue(PreviewHandleProperty); }
			set { SetValue(PreviewHandleProperty, value); }
		}

		private Point GetDpiScaleFactor()
		{
			if (_dpiScaleFactor is null)
			{
				var source = PresentationSource.FromVisual(this);
				_dpiScaleFactor = source?.CompositionTarget != null ? new Point(source.CompositionTarget.TransformToDevice.M11, source.CompositionTarget.TransformToDevice.M22) : new Point(1.0d, 1.0d);
			}

			return _dpiScaleFactor.Value;
		}

		protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
		{
			_dpiScaleFactor = null;
			base.OnDpiChanged(oldDpi, newDpi);
		}

		protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
		{
			base.OnPropertyChanged(e);

			if (nameof(PreviewHandle).Equals(e.Property.Name))
			{
				if ((IntPtr)e.OldValue == IntPtr.Zero && (IntPtr)e.NewValue != IntPtr.Zero)
					StartCapture();

				UpdateThumbnailProperties();
			}

			if (e.Property == PreviewOpacityProperty)
				UpdateThumbnailProperties();

			if (nameof(IsVisible).Equals(e.Property.Name) && !(bool)e.NewValue && _dwmThumbnail != IntPtr.Zero)
			{
				NativeMethods.DwmUnregisterThumbnail(_dwmThumbnail);
				_dwmThumbnail = IntPtr.Zero;
			}
		}

		private void DwmThumbnail_LayoutUpdated(object? sender, EventArgs e)
		{
			UpdateThumbnailProperties();
		}

		public static Rect BoundsRelativeTo(FrameworkElement element, Visual relativeTo)
		{
			return element.TransformToVisual(relativeTo)
						  .TransformBounds(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(element));
		}

		private void StartCapture()
		{
			var windowHandle = HostHandle != IntPtr.Zero ? HostHandle : new System.Windows.Interop.WindowInteropHelper(FindWindow()).Handle;

			var hr = NativeMethods.DwmRegisterThumbnail(windowHandle, PreviewHandle, out _dwmThumbnail);
			if (hr != 0)
				return;
		}

		private Window FindWindow() => _window ??= Window.GetWindow(this);

		private void UpdateThumbnailProperties()
		{
			// properties also change while the element is being removed from the window
			if (_dwmThumbnail == IntPtr.Zero || FindWindow() is not Window window || !IsDescendantOf(window))
				return;

			var dpi = GetDpiScaleFactor();

			var previewBounds = BoundsRelativeTo(this, window);

			var thumbnailRect = new RECT
			{
				top = (int)(previewBounds.Top * dpi.Y),
				left = (int)(previewBounds.Left * dpi.X),
				bottom = (int)((previewBounds.Bottom - Margin.Top - Margin.Bottom) * dpi.Y) + 1,
				right = (int)((previewBounds.Right - Margin.Left - Margin.Right) * dpi.X) + 1
			};

			var props = new DWM_THUMBNAIL_PROPERTIES
			{
				fVisible = true,
				dwFlags = (int)(DWM_TNP.DWM_TNP_VISIBLE | DWM_TNP.DWM_TNP_OPACITY | DWM_TNP.DWM_TNP_RECTDESTINATION | DWM_TNP.DWM_TNP_SOURCECLIENTAREAONLY),
				opacity = (byte)(255 * Math.Clamp(GetPreviewOpacity(this), 0, 1)),
				rcDestination = thumbnailRect,
				fSourceClientAreaOnly = true
			};
			NativeMethods.DwmUpdateThumbnailProperties(_dwmThumbnail, ref props);
		}
	}
}
