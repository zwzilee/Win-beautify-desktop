using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GlassBoard
{
	/// <summary>
	/// 桌面层壁纸窗口收不到鼠标的问题：壁纸窗口是 WorkerW 的 WS_CHILD，z 序在
	/// SHELLDLL_DefView（桌面图标列表）之下，点到桌面时空区域的鼠标消息全被 DefView 吃掉，
	/// 网页壁纸（Live2D / Wallpaper Engine 网页壁纸）里的触摸区、对话气泡因此永远不触发。
	/// 这里挂一个 WH_MOUSE_LL 低级鼠标钩子：命中窗口是桌面壳层（SysListView32 / WorkerW /
	/// Progman / SHELLDLL_DefView）时，把点击换算成 WebView2 渲染子窗口的客户区坐标后用
	/// PostMessage 灌进去，等效于"点在壁纸上"。
	/// </summary>
	internal static class DesktopClickForwarder
	{
		private const int WH_MOUSE_LL = 14;
		private const int WM_MOUSEMOVE = 0x0200;
		private const int WM_LBUTTONDOWN = 0x0201;
		private const int WM_LBUTTONUP = 0x0202;

		private static readonly HashSet<string> DesktopClasses = new HashSet<string>(StringComparer.Ordinal)
		{
			"SysListView32",
			"SHELLDLL_DefView",
			"WorkerW",
			"Progman",
			"DirectUIHWND"
		};

		private static readonly LowLevelMouseProc proc = Callback;
		private static IntPtr hook;
		private static Thread thread;
		private static volatile bool quit;
		private static IntPtr target;
		private static int startCount;

		internal static void Start(Microsoft.Web.WebView2.WinForms.WebView2 view)
		{
			if (view == null || !view.IsHandleCreated)
			{
				return;
			}
			try
			{
				target = FindRenderer(view.Handle);
				if (target == IntPtr.Zero)
				{
					target = view.Handle;
				}
				if (thread != null)
				{
					// 换壁纸/重建窗口时只更新目标，钩子线程保持常驻。
					Store.Trace("WALLMOUSE retarget hwnd=" + target);
					return;
				}
				quit = false;
				thread = new Thread(Pump)
				{
					IsBackground = true,
					Name = "glassboard-wallpaper-mouse"
				};
				thread.SetApartmentState(ApartmentState.STA);
				thread.Start();
			}
			catch (Exception ex)
			{
				Store.LogError("DesktopClickForwarder.Start", ex);
			}
		}

		internal static void Stop()
		{
			quit = true;
			target = IntPtr.Zero;
		}

		private static void Pump()
		{
			try
			{
				hook = SetWindowsHookEx(WH_MOUSE_LL, proc, GetModuleHandle(null), 0u);
				if (hook == IntPtr.Zero)
				{
					Store.Trace("WALLMOUSE hook install failed");
					return;
				}
				Store.Trace("WALLMOUSE hook started target=" + target);
				MSG msg;
				while (!quit && !Program.Exiting && GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
				{
					TranslateMessage(ref msg);
					DispatchMessage(ref msg);
				}
			}
			catch (Exception ex)
			{
				Store.Trace("WALLMOUSE thread error: " + ex.Message);
			}
			finally
			{
				if (hook != IntPtr.Zero)
				{
					UnhookWindowsHookEx(hook);
					hook = IntPtr.Zero;
				}
				thread = null;
			}
		}

		private static IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
		{
			try
			{
				if (nCode >= 0 && target != IntPtr.Zero && (wParam == (IntPtr)WM_MOUSEMOVE || wParam == (IntPtr)WM_LBUTTONDOWN || wParam == (IntPtr)WM_LBUTTONUP))
				{
					MSLLHOOKSTRUCT data = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
					IntPtr hit = WindowFromPoint(new POINT { x = data.pt.x, y = data.pt.y });
					if (hit != IntPtr.Zero && IsDesktopShell(hit))
					{
						POINT client = new POINT { x = data.pt.x, y = data.pt.y };
						if (ScreenToClient(target, ref client))
						{
							IntPtr l = (IntPtr)((client.y << 16) | (client.x & 0xFFFF));
							PostMessage(target, (uint)(int)wParam, (IntPtr)1, l);
							if ((int)wParam == WM_MOUSEMOVE)
							{
								// 浏览器输入管线需要"当前位置"才做命中测试：只发按下/抬起时
								// PIXI/Chromium 拿不到指针位置，点击落不到触摸区上。
								return CallNextHookEx(hook, nCode, wParam, lParam);
							}
							startCount++;
							if (startCount <= 4 || startCount % 200 == 0)
							{
								Store.Trace("WALLMOUSE forward click " + ((int)wParam == WM_LBUTTONDOWN ? "down" : "up") + " at " + client.x + "," + client.y);
							}
						}
					}
				}
			}
			catch
			{
			}
			return CallNextHookEx(hook, nCode, wParam, lParam);
		}

		private static bool IsDesktopShell(IntPtr hwnd)
		{
			StringBuilder sb = new StringBuilder(64);
			if (GetClassName(hwnd, sb, sb.Capacity) <= 0)
			{
				return false;
			}
			string name = sb.ToString();
			if (DesktopClasses.Contains(name))
			{
				return true;
			}
			return name.StartsWith("WorkerW", StringComparison.Ordinal) || name.IndexOf("SysListView", StringComparison.Ordinal) >= 0;
		}

		// WebView2 真正吃鼠标的是 WinForms 控件下的 Chromium 渲染子窗口；
		// 直接 PostMessage 给外层控件不会进浏览器输入管线。
		private static IntPtr FindRenderer(IntPtr root)
		{
			IntPtr found = IntPtr.Zero;
			EnumChildWindows(root, delegate (IntPtr h, IntPtr lp)
			{
				StringBuilder sb = new StringBuilder(128);
				if (GetClassName(h, sb, sb.Capacity) > 0)
				{
					string name = sb.ToString();
					if (name.StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal))
					{
						found = h;
						return false;
					}
					if (found == IntPtr.Zero && name.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal))
					{
						found = h;
					}
				}
				return true;
			}, IntPtr.Zero);
			return found;
		}

		private delegate bool EnumChildProc(IntPtr h, IntPtr lp);

		private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

		[StructLayout(LayoutKind.Sequential)]
		private struct POINT
		{
			public int x;
			public int y;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct MSLLHOOKSTRUCT
		{
			public POINT pt;
			public uint mouseData;
			public uint flags;
			public uint time;
			public IntPtr dwExtraInfo;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct MSG
		{
			public IntPtr hwnd;
			public uint message;
			public IntPtr wParam;
			public IntPtr lParam;
			public uint time;
			public POINT pt;
		}

		[DllImport("user32.dll", SetLastError = true)]
		private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

		[DllImport("user32.dll")]
		private static extern bool UnhookWindowsHookEx(IntPtr h);

		[DllImport("user32.dll")]
		private static extern IntPtr CallNextHookEx(IntPtr h, int nCode, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll")]
		private static extern IntPtr WindowFromPoint(POINT pt);

		[DllImport("user32.dll")]
		private static extern bool ScreenToClient(IntPtr h, ref POINT pt);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

		[DllImport("user32.dll")]
		private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc cb, IntPtr lp);

		[DllImport("user32.dll")]
		private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
		private static extern IntPtr GetModuleHandle(string name);

		[DllImport("user32.dll")]
		private static extern int GetMessage(out MSG msg, IntPtr h, uint min, uint max);

		[DllImport("user32.dll")]
		private static extern bool TranslateMessage(ref MSG msg);

		[DllImport("user32.dll")]
		private static extern IntPtr DispatchMessage(ref MSG msg);
	}
}
