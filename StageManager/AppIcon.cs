using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StageManager
{
	/// <summary>
	/// Loads the icons of store apps. Their windows belong to the ApplicationFrameHost process,
	/// so the icon of the executable is not the one of the app.
	/// </summary>
	internal static class AppIcon
	{
		private const int ICON_SIZE = 64;
		private const int SIIGBF_ICONONLY = 0x4;
		private const ushort VT_LPWSTR = 31;

		private static readonly PropertyKey AppUserModelId = new PropertyKey { FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), PropertyId = 5 };

		/// <returns>The icon or null if the window does not know its app (yet)</returns>
		public static ImageSource? FromWindow(IntPtr window)
		{
			var bitmap = IntPtr.Zero;

			try
			{
				var id = GetAppUserModelId(window);
				if (string.IsNullOrEmpty(id))
					return null;

				var factoryId = typeof(IShellItemImageFactory).GUID;
				if (SHCreateItemFromParsingName(@"shell:AppsFolder\" + id, IntPtr.Zero, ref factoryId, out var factory) != 0)
					return null;

				if (factory.GetImage(new NativeSize { Width = ICON_SIZE, Height = ICON_SIZE }, SIIGBF_ICONONLY, out bitmap) != 0)
					return null;

				var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
				source.Freeze();
				return source;
			}
			catch (COMException)
			{
				return null;
			}
			finally
			{
				if (bitmap != IntPtr.Zero)
					Model.WindowModel.DeleteObject(bitmap);
			}
		}

		private static string? GetAppUserModelId(IntPtr window)
		{
			var storeId = typeof(IPropertyStore).GUID;
			if (SHGetPropertyStoreForWindow(window, ref storeId, out var store) != 0)
				return null;

			var key = AppUserModelId;
			if (store.GetValue(ref key, out var value) != 0)
				return null;

			try
			{
				return value.Type == VT_LPWSTR ? Marshal.PtrToStringUni(value.Pointer) : null;
			}
			finally
			{
				PropVariantClear(ref value);
			}
		}

		[StructLayout(LayoutKind.Sequential, Pack = 4)]
		private struct PropertyKey
		{
			public Guid FormatId;
			public uint PropertyId;
		}

		[StructLayout(LayoutKind.Explicit, Size = 24)]
		private struct PropVariant
		{
			[FieldOffset(0)] public ushort Type;
			[FieldOffset(8)] public IntPtr Pointer;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct NativeSize
		{
			public int Width;
			public int Height;
		}

		[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IPropertyStore
		{
			[PreserveSig] int GetCount(out uint count);
			[PreserveSig] int GetAt(uint index, out PropertyKey key);
			[PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
		}

		[ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IShellItemImageFactory
		{
			[PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr bitmap);
		}

		[DllImport("shell32.dll")]
		private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid id, out IPropertyStore store);

		[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
		private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItemImageFactory factory);

		[DllImport("ole32.dll")]
		private static extern int PropVariantClear(ref PropVariant value);
	}
}
