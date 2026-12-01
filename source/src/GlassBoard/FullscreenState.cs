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

	// 判定口径（按用户要求）：普通「最大化」窗口也算全屏——它盖满工作区（任务栏可见时）
	// 或整块显示器（任务栏自动隐藏时）。此外真全屏（游戏独占 / 浏览器 F11）盖满整块显示器。
	// 两者任一成立就返回 true，壁纸让位静音。
	private static bool Covers(RECT rect, RECT target)
	{
		return rect.Left <= target.Left && rect.Top <= target.Top && rect.Right >= target.Right && rect.Bottom >= target.Bottom;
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
		return Covers(rect, info.Monitor) || Covers(rect, info.Work);
	}
}
