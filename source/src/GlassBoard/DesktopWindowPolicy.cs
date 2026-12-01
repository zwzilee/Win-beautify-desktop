using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;

namespace GlassBoard;

public static class DesktopWindowPolicy
{
	[DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
	private static extern int GetWindowLong(IntPtr window, int index);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
	private static extern int SetWindowLong(IntPtr window, int index, int value);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

	public static int ToolStyle(int style)
	{
		return (style | 0x80) & -262145;
	}

	public static void Apply(Window window)
	{
		try
		{
			IntPtr handle = new WindowInteropHelper(window).Handle;
			SetWindowLong(handle, -20, ToolStyle(GetWindowLong(handle, -20)));
			if (!SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 55u))
			{
				Store.Log(new Win32Exception(Marshal.GetLastWin32Error(), "刷新桌面窗口类型失败"));
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr FindWindow(string cls, string title);

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr window, System.Text.StringBuilder buffer, int size);

	private delegate bool EnumWindowsProc(IntPtr window, IntPtr param);

	// FindWindow("Progman") 在本机（Win11 26200）返回 0，而同一次 EnumWindows 明明枚举到
	// class=Progman 的窗口，所以这里改用枚举做兜底，两个都试。
	private static IntPtr DesktopHostWindow()
	{
		IntPtr found = IntPtr.Zero;
		try
		{
			found = FindWindow("Progman", null);
		}
		catch
		{
			found = IntPtr.Zero;
		}
		if (found != IntPtr.Zero)
		{
			return found;
		}
		EnumWindows(delegate(IntPtr h, IntPtr p)
		{
			System.Text.StringBuilder cls = new System.Text.StringBuilder(64);
			if (GetClassName(h, cls, 64) != 0 && cls.ToString() == "Progman")
			{
				found = h;
				return false;
			}
			return true;
		}, IntPtr.Zero);
		return found;
	}

	// 把窗口钉在"桌面层"：壁纸/桌面图标之上、所有普通窗口之下。
	// 两步都必须做，缺一个都不成立：
	//   1) 清 WS_EX_TOPMOST —— WPF 在句柄创建前设置 Topmost=false 并不会真正落盘，
	//      实测 Dock 的 exStyle 一直是 0x80088（LAYERED|TOOLWINDOW|TOPMOST），
	//      所以它会一直盖在别的程序上面。
	//   2) 把 owner 设成 Progman —— 有 owner 的窗口永远紧贴 owner 上方排序，
	//      于是它跟着桌面窗口走，普通窗口最大化就能盖住它（这正是用户要的层级）。
	public static void SinkToDesktopLayer(Window window)
	{
		try
		{
			IntPtr handle = new WindowInteropHelper(window).Handle;
			if (handle == IntPtr.Zero)
			{
				return;
			}
			IntPtr progman = DesktopHostWindow();
			if (progman == IntPtr.Zero)
			{
				Store.Trace("DESKTOP-LAYER no Progman window, skip sinking");
				return;
			}
			int style = GetWindowLong(handle, -20);
			int sank = (style | 0x80) & -9;
			if (sank != style)
			{
				SetWindowLong(handle, -20, sank);
			}
			// GWL_HWNDPARENT(-8) 对顶层窗口就是 owner
			if (GetWindowLong(handle, -8) != (int)progman)
			{
				SetWindowLong(handle, -8, (int)progman);
			}
			// 只刷新框架/样式，不碰 Z 序：owner 关系会自己把它排到 Progman 正上方
			SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 51u);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	public static Rect WorkArea(Window window, bool pointer = false, bool fullScreen = false)
	{
		try
		{
			IntPtr handle = new WindowInteropHelper(window).Handle;
			Screen screen;
			if (pointer)
			{
				screen = Screen.FromPoint(Cursor.Position);
			}
			else if (handle != IntPtr.Zero)
			{
				screen = Screen.FromHandle(handle);
			}
			else if (!double.IsNaN(window.Left) && !double.IsNaN(window.Top))
			{
				PresentationSource presentationSource = PresentationSource.FromVisual(window);
				System.Windows.Point point = ((presentationSource != null && presentationSource.CompositionTarget != null) ? presentationSource.CompositionTarget.TransformToDevice : Matrix.Identity).Transform(new System.Windows.Point(window.Left, window.Top));
				screen = Screen.FromPoint(new System.Drawing.Point((int)point.X, (int)point.Y));
			}
			else
			{
				screen = Screen.PrimaryScreen;
			}
			Rectangle rectangle = (fullScreen ? screen.Bounds : screen.WorkingArea);
			PresentationSource presentationSource2 = PresentationSource.FromVisual(window);
			Matrix matrix = ((presentationSource2 != null && presentationSource2.CompositionTarget != null) ? presentationSource2.CompositionTarget.TransformFromDevice : Matrix.Identity);
			if (presentationSource2 == null)
			{
				using Graphics graphics = Graphics.FromHwnd(IntPtr.Zero);
				matrix = new Matrix(96.0 / (double)graphics.DpiX, 0.0, 0.0, 96.0 / (double)graphics.DpiY, 0.0, 0.0);
			}
			System.Windows.Point point2 = matrix.Transform(new System.Windows.Point(rectangle.Left, rectangle.Top));
			System.Windows.Point point3 = matrix.Transform(new System.Windows.Point(rectangle.Right, rectangle.Bottom));
			return new Rect(point2, point3);
		}
		catch
		{
			return SystemParameters.WorkArea;
		}
	}

	// 按给定 DIP 坐标定位所在屏幕并返回其工作区：用于恢复已保存的窗口位置，
	// 多显示器下不受启动瞬间鼠标所在屏幕影响（WorkArea 的 pointer 模式会按鼠标定位屏幕）。
	public static Rect WorkAreaAt(Window window, double dipX, double dipY, bool fullScreen = false)
	{
		try
		{
			PresentationSource presentationSource = PresentationSource.FromVisual(window);
			if (presentationSource == null && window.IsInitialized)
			{
				new WindowInteropHelper(window).Handle.ToString();
				presentationSource = PresentationSource.FromVisual(window);
			}
			Matrix matrix = ((presentationSource != null && presentationSource.CompositionTarget != null) ? presentationSource.CompositionTarget.TransformToDevice : Matrix.Identity);
			System.Windows.Point point = matrix.Transform(new System.Windows.Point(dipX, dipY));
			Screen screen = Screen.FromPoint(new System.Drawing.Point((int)point.X, (int)point.Y));
			Rectangle rectangle = (fullScreen ? screen.Bounds : screen.WorkingArea);
			Matrix matrix2 = ((presentationSource != null && presentationSource.CompositionTarget != null) ? presentationSource.CompositionTarget.TransformFromDevice : Matrix.Identity);
			if (presentationSource == null)
			{
				using Graphics graphics = Graphics.FromHwnd(IntPtr.Zero);
				matrix2 = new Matrix(96.0 / (double)graphics.DpiX, 0.0, 0.0, 96.0 / (double)graphics.DpiY, 0.0, 0.0);
			}
			System.Windows.Point point2 = matrix2.Transform(new System.Windows.Point(rectangle.Left, rectangle.Top));
			System.Windows.Point point3 = matrix2.Transform(new System.Windows.Point(rectangle.Right, rectangle.Bottom));
			return new Rect(point2, point3);
		}
		catch
		{
			return SystemParameters.WorkArea;
		}
	}
}
