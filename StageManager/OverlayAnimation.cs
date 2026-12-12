using StageManager.Native.Interop;
using StageManager.Native.PInvoke;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Media;

namespace StageManager
{
	internal class Spring
	{
		private const double MAX_STEP = 0.004;

		public Spring(double value)
		{
			Value = Target = value;
		}

		public double Value { get; private set; }
		public double Target { get; set; }
		public double Velocity { get; set; }
		public double Frequency { get; set; } = 20;
		public double Damping { get; set; } = 1;

		public void Step(double seconds)
		{
			if (double.IsInfinity(seconds))
			{
				Value = Target;
				Velocity = 0;
				return;
			}

			while (seconds > 0)
			{
				var step = Math.Min(seconds, MAX_STEP);
				Velocity += (Frequency * Frequency * (Target - Value) - 2 * Damping * Frequency * Velocity) * step;
				Value += Velocity * step;
				seconds -= step;
			}
		}
	}

	internal class SpringRect
	{
		// follows the cursor tightly but a bit bouncy
		private readonly Spring[] _springs;

		public SpringRect(Rectangle start)
		{
			_springs = new double[] { start.X, start.Y, start.Width, start.Height }
				.Select(v => new Spring(v) { Frequency = 28, Damping = 0.72 })
				.ToArray();
		}

		public Rectangle Value => new Rectangle(
			(int)Math.Round(_springs[0].Value),
			(int)Math.Round(_springs[1].Value),
			Math.Max(1, (int)Math.Round(_springs[2].Value)),
			Math.Max(1, (int)Math.Round(_springs[3].Value)));

		public void SetTarget(Rectangle target) => SetTarget(target.X, target.Y, target.Width, target.Height);

		public void SetTarget(double x, double y, double width, double height)
		{
			_springs[0].Target = x;
			_springs[1].Target = y;
			_springs[2].Target = width;
			_springs[3].Target = height;
		}

		/// <summary>
		/// Approach the next target without overshooting
		/// </summary>
		public void Settle()
		{
			foreach (var spring in _springs)
			{
				spring.Frequency = 32;
				spring.Damping = 1;
			}
		}

		public void Step(double seconds)
		{
			foreach (var spring in _springs)
				spring.Step(seconds);
		}
	}

	/// <summary>
	/// A click-through window which never gets activated. This is a plain window instead of a transparent WPF window
	/// because those are rendered in software, which is too slow to animate them in the size of real windows.
	/// </summary>
	internal sealed class OverlayForm : System.Windows.Forms.Form
	{
		private const int WS_EX_TOPMOST = 0x8;
		private const int WS_EX_TRANSPARENT = 0x20;
		private const int WS_EX_TOOLWINDOW = 0x80;
		private const int WS_EX_LAYERED = 0x80000;
		private const int WS_EX_NOACTIVATE = 0x8000000;
		private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
		private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
		private const int DWMWCP_ROUND = 2;
		private const int DWMWCP_DONOTROUND = 1;

		/// <summary>
		/// Creates a window to highlight others with the accent color
		/// </summary>
		public static OverlayForm CreateHighlight()
		{
			// brightened, because dark accent colors would make the windows look disabled
			static int Brighten(byte channel) => 255 - (255 - channel) * 2 / 5;

			var accent = System.Windows.SystemParameters.WindowGlassColor;
			return new OverlayForm(System.Drawing.Color.FromArgb(Brighten(accent.R), Brighten(accent.G), Brighten(accent.B)));
		}

		private Bitmap? _picture;

		public OverlayForm(System.Drawing.Color color)
		{
			SetStyle(System.Windows.Forms.ControlStyles.AllPaintingInWmPaint | System.Windows.Forms.ControlStyles.UserPaint | System.Windows.Forms.ControlStyles.ResizeRedraw, true);
			AutoScaleMode = System.Windows.Forms.AutoScaleMode.None;
			FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
			StartPosition = System.Windows.Forms.FormStartPosition.Manual;
			ShowInTaskbar = false;
			BackColor = color;
			Opacity = 0;
		}

		protected override bool ShowWithoutActivation => true;

		protected override System.Windows.Forms.CreateParams CreateParams
		{
			get
			{
				var cp = base.CreateParams;
				cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
				return cp;
			}
		}

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);

			var disabled = 1;
			NativeMethods.DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref disabled, sizeof(int));

			// ignored before Windows 11
			var round = DWMWCP_ROUND;
			NativeMethods.DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
		}

		/// <summary>
		/// Shows what is currently visible on the screen at the given place, which is where this window is
		/// </summary>
		public bool ShowPicture(Rectangle bounds)
		{
			try
			{
				_picture = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
				using var graphics = Graphics.FromImage(_picture);
				graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
			}
			catch (Win32Exception)
			{
				// not possible while the screen is locked for example
				_picture?.Dispose();
				_picture = null;
				return false;
			}

			Refresh();
			return true;
		}

		public void RemoveShadow()
		{
			// windows without rounded corners don't have a shadow either
			var square = DWMWCP_DONOTROUND;
			NativeMethods.DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref square, sizeof(int));
		}

		protected override void OnPaint(System.Windows.Forms.PaintEventArgs e)
		{
			if (_picture is null)
			{
				e.Graphics.Clear(BackColor);
				return;
			}

			e.Graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
			if (_picture.Size == ClientSize)
				e.Graphics.DrawImageUnscaled(_picture, 0, 0);
			else
				e.Graphics.DrawImage(_picture, ClientRectangle);
		}

		protected override void OnPaintBackground(System.Windows.Forms.PaintEventArgs e)
		{
			// everything is done in OnPaint to avoid flickering
		}

		protected override void Dispose(bool disposing)
		{
			base.Dispose(disposing);

			if (disposing)
				_picture?.Dispose();
		}

		/// <summary>
		/// Moves this window directly below another one
		/// </summary>
		public void PlaceBelow(IntPtr window)
		{
			Win32.SetWindowPos(Handle, window, 0, 0, 0, 0, Win32.SetWindowPosFlags.DoNotActivate | Win32.SetWindowPosFlags.IgnoreMove | Win32.SetWindowPosFlags.IgnoreResize);
		}

		public void Place(Rectangle bounds, double opacity)
		{
			// Windows Forms stops updating the alpha value of the window at full opacity
			Opacity = Math.Clamp(opacity, 0, 254 / 255.0);
			Win32.SetWindowPos(Handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, Win32.SetWindowPosFlags.DoNotActivate | Win32.SetWindowPosFlags.IgnoreZOrder);

			if (!Visible)
				Show();
		}
	}

	/// <summary>
	/// Highlights an area behind another window
	/// </summary>
	internal sealed class AreaHighlight : IDisposable
	{
		private readonly OverlayForm _form = OverlayForm.CreateHighlight();
		private readonly Spring _opacity = new Spring(0);
		private readonly Stopwatch _clock = new Stopwatch();
		private SpringRect _rect;
		private bool _running;

		public AreaHighlight()
		{
			_rect = new SpringRect(Rectangle.Empty);
		}

		public void Show(Rectangle area, IntPtr behind)
		{
			// grow when appearing, slide when already visible
			if (_opacity.Target == 0)
			{
				_rect = new SpringRect(Rectangle.Inflate(area, -area.Width / 12, -area.Height / 12));
				_form.Place(_rect.Value, _opacity.Value);
				_form.PlaceBelow(behind);
			}

			_rect.SetTarget(area);
			_opacity.Target = 0.45;
			Run();
		}

		public void Hide()
		{
			_opacity.Target = 0;
		}

		private void Run()
		{
			if (_running)
				return;

			_running = true;
			_clock.Restart();
			CompositionTarget.Rendering += OnRendering;
		}

		private void OnRendering(object? sender, EventArgs e)
		{
			var elapsed = System.Windows.SystemParameters.ClientAreaAnimation ? Math.Min(_clock.Elapsed.TotalSeconds, 0.05) : double.PositiveInfinity;
			_clock.Restart();

			_rect.Step(elapsed);
			_opacity.Step(elapsed);
			_form.Place(_rect.Value, _opacity.Value);

			if (_opacity.Target == 0 && _opacity.Value < 0.005)
			{
				_running = false;
				CompositionTarget.Rendering -= OnRendering;
				_form.Hide();
			}
		}

		public void Dispose()
		{
			CompositionTarget.Rendering -= OnRendering;
			_form.Dispose();
		}
	}
}
