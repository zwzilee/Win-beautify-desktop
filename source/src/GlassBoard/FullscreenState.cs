using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace GlassBoard;

public static class FullscreenState
{
	private struct RECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	private struct MONITORINFO
	{
		public int Size;

		public RECT Monitor;

		public RECT Work;

		public uint Flags;
	}

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr window, out RECT rect);

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr window, StringBuilder text, int length);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr window, out uint id);

	[DllImport("user32.dll")]
	private static extern int GetWindowLong(IntPtr window, int index);

	// 普通「最大化」的窗口同样会铺满显示器（任务栏自动隐藏时尤其明显），
	// 它带 WS_THICKFRAME（可拖动改变大小）——真全屏（游戏/浏览器 F11）是 WS_POPUP 无边框。
	// 只按矩形判定会把最大化窗口误算成全屏，壁纸就一直静音不回来。
	private static bool LooksFullscreenByStyle(IntPtr window)
	{
		int style = GetWindowLong(window, -16);
		if ((style & 0x00040000) != 0)
		{
			return false;
		}
		return true;
	}

	public static bool Active()
	{
		IntPtr foregroundWindow = GetForegroundWindow();
		if (foregroundWindow == IntPtr.Zero)
		{
			return false;
		}
		GetWindowThreadProcessId(foregroundWindow, out var id);
		if (id == (uint)Process.GetCurrentProcess().Id)
		{
			return false;
		}
		StringBuilder stringBuilder = new StringBuilder(256);
		GetClassName(foregroundWindow, stringBuilder, 256);
		if (new string[4] { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" }.Contains(stringBuilder.ToString()))
		{
			return false;
		}
		MONITORINFO info = new MONITORINFO
		{
			Size = Marshal.SizeOf(typeof(MONITORINFO))
		};
		if (!GetWindowRect(foregroundWindow, out var rect) || !GetMonitorInfo(MonitorFromWindow(foregroundWindow, 2u), ref info))
		{
			return false;
		}
		if (rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top && rect.Right >= info.Monitor.Right)
		{
			return rect.Bottom >= info.Monitor.Bottom && LooksFullscreenByStyle(foregroundWindow);
		}
		return false;
	}
}
