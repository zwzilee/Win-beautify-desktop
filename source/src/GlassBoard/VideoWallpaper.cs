using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace GlassBoard;

// 自定义视频动态壁纸：
// HwndSource 原生 WS_CHILD 窗口（跨进程挂到桌面壁纸 WorkerW 层：图标之下、壁纸之上），
// RootVisual 内嵌 MediaElement 循环播放，与系统静态壁纸互不干扰。
// 说明：WPF 顶层窗口 SetParent 到跨进程 WorkerW 后会被 WPF 自动拉回顶层（GetParent 归零，
// 引发每 2 秒 reattach 死循环）；WinForms Form 宿主则因无 WinForms 消息泵导致 WMP 内核
// 卡在 Opening（MediaOpened 永不触发、白屏）。HwndSource 是 WPF 体系内唯一能原生创建
// WS_CHILD 的宿主：消息由 WPF Dispatcher 派送，MediaElement 正常播放、跨进程挂载稳定。
// 玻璃捕获（Dock/灵动岛）经 GlassCapture 直接打印本窗口拿视频帧，无需特殊适配。
public static class VideoWallpaper
{
	private static VideoWindow window;

	private static bool attached;

	private static double currentVolume = 100.0;

	private static bool currentMuted;

	// 全屏应用（游戏/视频/桌面共享）在前台时壁纸音频让位：WebView2 整体静音，
	// 退出全屏后恢复用户设定的音量/静音状态。见 EnsureAudioGate。
	private static bool audioGated;

	private static System.Windows.Threading.DispatcherTimer audioGate;

	private static System.Windows.Threading.DispatcherTimer watchdog;
	private static int kickedCount;
	private static Action<string> lastStatus;

	public static bool IsActive
	{
		get
		{
			try
			{
				return attached && window != null && !window.IsDisposed;
			}
			catch
			{
				return false;
			}
		}
	}

	public static string CurrentPath { get; private set; }

	// 启动/切换视频壁纸。status 回调（播放器线程经 Dispatcher 回 UI 线程）用于回报加载结果。
	public static void Start(string path, double volume, bool muted, Action<string> status = null)
	{
		Stop();
		lastStatus = status;
		if (string.IsNullOrEmpty(path) || !File.Exists(path))
		{
			return;
		}
		if (IsWallpaperEngineRunning())
		{
			// Wallpaper Engine 持续清理壁纸 WorkerW 内的外来窗口（每帧移出/销毁），
			// 同时运行会导致视频壁纸无法稳定显示——互斥并给出明确提示。
			// 判定以 WorkerW 里的壁纸窗口为准：仅后台服务/残留进程不会误报。
			Store.Trace("VIDEOWALL blocked by Wallpaper Engine");
			PostStatus(status, "检测到 Wallpaper Engine 的壁纸正在运行：两者会争夺壁纸层，请在 WPE 中停止壁纸（托盘图标退出）后再开启。");
			return;
		}
		// Win10/精简系统常见：未装 WebView2 运行时。提前探测并给出明确指引，
		// 避免只报"启动失败、查看日志"而日志里又找不到对应条目。
		try
		{
			Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString();
		}
		catch (Exception rtx)
		{
			Store.Trace("VIDEOWALL runtime missing: " + rtx.GetType().Name + " " + rtx.Message);
			Store.LogError("VIDEOWALL runtime missing: " + rtx.GetType().Name + " " + rtx.Message);
			PostStatus(status, "未检测到 WebView2 运行时（Win10 未安装时为常见原因）：请到 https://developer.microsoft.com/microsoft-edge/webview2/ 下载安装后重启应用。");
			return;
		}
		try
		{
			if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
			{
				return;
			}
			window = new VideoWindow();
			CurrentPath = path;
			currentVolume = Math.Max(0.0, Math.Min(100.0, volume));
			currentMuted = muted;
			window.Load(path, currentVolume, currentMuted, FindWallWorkerW(), status);
			// Load 内部失败会调用 Stop() 把 window 置空（异步 void 的同步段直接抛），
			// 此处必须复查，否则继续解引用 null 产生 NullReferenceException。
			if (window == null || window.IsDisposed || !window.IsHandleCreated)
			{
				return;
			}
			AttachToDesktop(window);
			attached = true;
			EnsureWatchdog();
			EnsureAudioGate();
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL start failed: " + ex.GetType().FullName + " " + ex.Message);
			Store.LogError("VIDEOWALL start failed: " + ex.GetType().FullName + " " + ex.Message);
			try
			{
				if (window != null)
				{
					window.Close();
				}
			}
			catch
			{
			}
			window = null;
			CurrentPath = null;
			PostStatus(status, "动态壁纸启动失败，详见配置目录 session.log 与 error.log。");
		}
	}

	public static void Stop()
	{
		attached = false;
		lastStatus = null;
		if (window != null)
		{
			try
			{
				window.Close();
			}
			catch
			{
			}
			window = null;
		}
		CurrentPath = null;
	}

	// 其他壁纸软件（Folia 等）接管壁纸层时主动让位：发状态消息后停止播放。
	private static void YieldToExternal(string message)
	{
		try
		{
			if (lastStatus != null)
			{
				Action<string> cb = lastStatus;
				PostStatus(cb, message);
			}
		}
		catch
		{
		}
		Stop();
	}

	public static void SetVolume(double volume, bool muted)
	{
		if (window != null)
		{
			window.SetVolume(Math.Max(0.0, Math.Min(100.0, volume)), muted);
		}
	}

	// 玻璃捕获用：返回视频壁纸窗口句柄（未激活时 IntPtr.Zero）
	internal static IntPtr CaptureHandle()
	{
		try
		{
			if (!attached || window == null || window.IsDisposed || !window.IsHandleCreated)
			{
				return IntPtr.Zero;
			}
			return window.Handle;
		}
		catch
		{
			return IntPtr.Zero;
		}
	}

	private static void PostStatus(Action<string> status, string msg)
	{
		if (status == null)
		{
			return;
		}
		try
		{
			if (System.Windows.Application.Current != null)
			{
				System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(delegate { status(msg); }));
			}
			else
			{
				status(msg);
			}
		}
		catch
		{
		}
	}

	private static bool IsWallpaperEngineRunning()
	{
		// 只有 WPE 的壁纸窗口真正挂在 WorkerW 里才算"接管壁纸层"。
		// wallpaperservice64/32 是常驻服务（开机自启、退出 WPE 后仍在），
		// wallpaper64.exe 退出后也可能残留——进程存在不等于壁纸被接管，按窗口证据判定。
		try
		{
			IntPtr wall = FindWallWorkerW();
			if (wall == IntPtr.Zero)
			{
				return false;
			}
			bool found = false;
			System.Text.StringBuilder clsBuf = new System.Text.StringBuilder(128);
			EnumChildWindows(wall, delegate (IntPtr h, IntPtr lp)
			{
				clsBuf.Clear();
				if (GetClassName(h, clsBuf, 128) > 0)
				{
					string cls = clsBuf.ToString();
					if (cls.IndexOf("WPEDesktop", StringComparison.OrdinalIgnoreCase) >= 0
						|| cls.IndexOf("WallpaperEngine", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						found = true;
						return false;
					}
				}
				return true;
			}, IntPtr.Zero);
			return found;
		}
		catch
		{
		}
		return false;
	}

	// 全屏让位：前台出现全屏窗口（无边框全屏游戏、全屏视频、远程桌面）时把壁纸音频整体静音，
	// 退出后恢复。用 CoreWebView2.IsMuted（浏览器级）而不是逐个 <video>/<audio> 设 muted：
	// 网页壁纸（Live2D 等）的音频常由 Web Audio / 动态创建的元素播放，逐个元素设置漏得到处都是。
	// 轮询而不是挂事件钩子：FullscreenState.Active() 是句柄快照判断，成本极低（每 1.5 秒一次）。
	private static void EnsureAudioGate()
	{
		if (audioGate != null)
		{
			return;
		}
		audioGate = new System.Windows.Threading.DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(1.5)
		};
		audioGate.Tick += delegate
		{
			try
			{
				if (Program.Exiting)
				{
					return;
				}
				string why;
				bool fullscreen = FullscreenWatch.Active(out why);
				if (fullscreen != audioGated)
				{
					audioGated = fullscreen;
					Store.Trace("VIDEOWALL audio gate fullscreen=" + (audioGated ? "1" : "0") + " reason=" + why);
				}
				VideoWindow current = window;
				if (current != null && !current.IsDisposed)
				{
					// 幂等：页面可能刚重建（网页壁纸音频对象是新建的），每拍都重申一次
					current.SetAudioGated(audioGated);
				}
			}
			catch (Exception ex)
			{
				Store.Trace("VIDEOWALL audio gate error: " + ex.GetType().Name);
			}
		};
		audioGate.Start();
	}

	// 保活看护：Wallpaper Engine 等动态壁纸软件启动/重启时会清理 WorkerW 内的外来窗口
	// （SetParent 移出或直接销毁）。每 2 秒校验窗口句柄与挂载层级：被移出则重挂并置顶，
	// 被销毁则按原路径/音量/静音重建；Wallpaper Engine 启动后主动让位（互斥）。
	private static void EnsureWatchdog()
	{
		if (watchdog != null)
		{
			return;
		}
		watchdog = new System.Windows.Threading.DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(2.0)
		};
		watchdog.Tick += delegate
		{
			try
			{
				if (window == null || Program.Exiting)
				{
					return;
				}
				if (IsWallpaperEngineRunning())
				{
					Store.Trace("VIDEOWALL yield to Wallpaper Engine");
					YieldToExternal("检测到 Wallpaper Engine 正在运行，动态壁纸已暂停。");
					Stop();
					return;
				}
				IntPtr hwnd = window.IsHandleCreated ? window.Handle : IntPtr.Zero;
				if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
				{
					// 窗口被外部销毁（其他壁纸软件接管壁纸层时常见）：连续多次则主动让位
					kickedCount++;
					if (kickedCount >= 3)
					{
						kickedCount = 0;
						Store.Trace("VIDEOWALL yield to external wallpaper host");
						YieldToExternal("检测到其他壁纸软件接管了壁纸层，动态壁纸已暂停。");
						Stop();
						return;
					}
					string path = CurrentPath;
					double vol = currentVolume;
					bool muted = currentMuted;
					Stop();
					if (!string.IsNullOrEmpty(path) && File.Exists(path))
					{
						Store.Trace("VIDEOWALL watchdog rebuild");
						Start(path, vol, muted);
					}
					return;
				}
				IntPtr anchor = FindWallWorkerW();
				if (anchor == IntPtr.Zero)
				{
					return;
				}
				if (GetParent(hwnd) != anchor)
				{
					kickedCount++;
					Store.Trace("VIDEOWALL watchdog reattach");
					AttachToWorkerW(hwnd);
				}
				else
				{
					if (kickedCount > 0)
					{
						kickedCount--;
					}
					if (!IsWindowVisible(hwnd))
					{
						ShowWindow(hwnd, 8);
					}
				}
			}
			catch (Exception ex)
			{
				Store.Trace("VIDEOWALL watchdog error: " + ex.GetType().Name);
				// 句柄访问异常通常意味着窗口已被外部销毁：按原配置重建
				try
				{
					if (window != null)
					{
						string path = CurrentPath;
						double vol = currentVolume;
						bool muted = currentMuted;
						Stop();
						if (!string.IsNullOrEmpty(path) && File.Exists(path))
						{
							Start(path, vol, muted);
						}
					}
				}
				catch
				{
				}
			}
		};
		watchdog.Start();
	}

	internal static IntPtr FindWallWorkerW()
	{
		IntPtr progman = FindWindow("Progman", null);
		if (progman != IntPtr.Zero)
		{
			IntPtr wall = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
			if (wall == IntPtr.Zero)
			{
				// 无 WorkerW 时向 Progman 发送 0x052C 让 explorer 创建（幂等安全）
				SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out IntPtr _);
				wall = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
			}
			if (wall != IntPtr.Zero)
			{
				return wall;
			}
		}
		// 兜底：Win10 某些 shell 主题/第三方桌面工具下 WorkerW 的父窗口不是 Progman。
		// 枚举所有顶层窗口找可见的 WorkerW（取最后一个=z 序最低的壁纸层）。
		IntPtr found = IntPtr.Zero;
		EnumWindows(delegate (IntPtr h, IntPtr lp)
		{
			var cn = new System.Text.StringBuilder(64);
			GetClassName(h, cn, 64);
			if (cn.ToString() == "WorkerW" && IsWindowVisible(h))
			{
				found = h;
			}
			return true;
		}, IntPtr.Zero);
		return found;
	}

	// 挂载到壁纸 WorkerW 层（图标之下、壁纸之上）：
	// 关键：WS_POPUP 样式的窗口被 SetParent 到 WorkerW 后，Win10/11 桌面窗口树会
	// 在数百毫秒内把它拉回顶层（GetParent 归零），导致每 2 秒 reattach 死循环。
	// 必须同时把样式转为 WS_CHILD（去掉 WS_POPUP）才能稳定挂载。
	private static void AttachToWorkerW(IntPtr hwnd)
	{
		if (hwnd == IntPtr.Zero)
		{
			return;
		}
		IntPtr wall = FindWallWorkerW();
		bool bottom = false;
		if (wall == IntPtr.Zero)
		{
			// Win10 精简/自定义 shell 可能没有 WorkerW（或 0x052C 创建失败）。
			// 兜底挂到 Progman 本身并排到 DefView（图标层）之下：视频在壁纸上、
			// 图标之下，效果等效；不可再创建 WS_CHILD 顶层窗口（CreateWindowEx 会
			// 直接失败报「无法创建最上层子窗口」）。
			wall = FindWindow("Progman", null);
			bottom = true;
		}
		if (wall == IntPtr.Zero)
		{
			return;
		}
		SetParent(hwnd, wall);
		SetWindowLong(hwnd, -16, (GetWindowLong(hwnd, -16) & 0x7FFFFFFF) | 0x40000000); // 去 WS_POPUP 加 WS_CHILD
		ShowWindow(hwnd, 8);
		// 置顶：盖过 WorkerW 内其它动态壁纸窗口（Folia 等）。Progman 兜底时排到
		// DefView（图标层）之后=之下、壁纸之上（与 WorkerW 同层语义）；
		// DefView 找不到才用 HWND_BOTTOM。
		IntPtr after = IntPtr.Zero;
		uint zflags = 0x0004u;
		if (bottom)
		{
			after = FindWindowEx(FindWindow("Progman", null), IntPtr.Zero, "SHELLDLL_DefView", null);
			if (after == IntPtr.Zero)
			{
				after = (IntPtr)1;
			}
			zflags = 0u;
		}
		SetWindowPos(hwnd, after, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | zflags);
	}

	private static void AttachToDesktop(VideoWindow w)
	{
		IntPtr hwnd = w.Handle;
		if (hwnd == IntPtr.Zero)
		{
			return;
		}
		AttachToWorkerW(hwnd);
		RECT r;
		GetWindowRect(hwnd, out r);
		Store.Trace("VIDEOWALL attach hwnd=" + hwnd + " parent=" + GetParent(hwnd) + " vis=" + IsWindowVisible(hwnd) +
			" rect=(" + r.Left + "," + r.Top + ")-(" + r.Right + "," + r.Bottom + ") style=0x" + GetWindowLong(hwnd, -16).ToString("X8"));
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct RECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr h, out RECT r);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	internal static extern IntPtr FindWindow(string cls, string title);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

	[DllImport("user32.dll")]
	internal static extern IntPtr SetParent(IntPtr child, IntPtr parent);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool MoveWindow(IntPtr hWnd, int x, int y, int cx, int cy, bool repaint);

	[DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

	[DllImport("user32.dll")]
	private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

	[DllImport("user32.dll")]
	private static extern bool IsWindow(IntPtr h);

	[DllImport("user32.dll")]
	private static extern IntPtr GetParent(IntPtr h);

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(IntPtr h, int cmd);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr h);

	[DllImport("user32.dll")]
	private static extern int GetWindowLong(IntPtr h, int index);

	[DllImport("user32.dll")]
	private static extern int SetWindowLong(IntPtr h, int index, int value);

	[DllImport("user32.dll")]
	private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr lp);

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lp);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);

	[DllImport("user32.dll")]
	internal static extern int GetSystemMetrics(int nIndex);

	private delegate bool EnumChildProc(IntPtr h, IntPtr lp);

	private delegate bool EnumWindowsProc(IntPtr h, IntPtr lp);

	// 点击壁纸层窗口时，WM_MOUSEACTIVATE 会被 WorkerW 转发到被点击的最深子窗口
	// （Chrome_RenderWidgetHostHWND 等，跨进程、不经我们的 HwndSource hook），这些窗口
	// 默认返回 MA_ACTIVATE → WorkerW 被激活 → 系统为壁纸链 SetFocus 失败 → 默认提示音。
	// 给链上所有 Chromium/宿主窗口补 WS_EX_NOACTIVATE：激活在源头被拒绝，无焦点转移无声音。
	internal static void SilenceChromiumChain(IntPtr root)
	{
		try
		{
			WalkSilence(root, 0);
		}
		catch
		{
		}
	}

	private static void WalkSilence(IntPtr parent, int depth)
	{
		if (depth > 8)
		{
			return;
		}
		EnumChildWindows(parent, delegate (IntPtr h, IntPtr lp)
		{
			var cn = new System.Text.StringBuilder(64);
			GetClassName(h, cn, 64);
			string c = cn.ToString();
			if (c.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || c.StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal) || c.StartsWith("WindowsForms10", StringComparison.Ordinal) || c.StartsWith("Intermediate D3D", StringComparison.Ordinal))
			{
				int ex = GetWindowLong(h, -20);
				if ((ex & 0x08000000) == 0)
				{
					SetWindowLong(h, -20, ex | 0x08000000);
				}
			}
			WalkSilence(h, depth + 1);
			return true;
		}, IntPtr.Zero);
	}
}

// 视频壁纸窗口：WinForms 无边框全屏、不抢焦点、不占任务栏，
// ElementHost 内嵌 MediaElement（UniformToFill）循环播放。
// 视频壁纸窗口：HwndSource 原生子窗口（WS_CHILD 直接创建，跨进程 WorkerW 稳定挂载），
// RootVisual 内嵌 MediaElement（UniformToFill）循环播放。
// 说明：WPF 顶层 Window 与 WinForms Form 挂载 WorkerW 均有缺陷（WPF 拉回顶层 /
// WinForms 无消息泵导致 WMP 内核卡 Opening），HwndSource 是 WPF 体系内唯一
// 能原生创建 WS_CHILD 的宿主——消息由 WPF Dispatcher 派送，MediaElement 正常播放。
// 视频壁纸窗口：HwndSource 原生子窗口（WS_CHILD 直接创建，跨进程 WorkerW 稳定挂载）。
// 播放内核用 WebView2（Chromium 硬解）而非 MediaElement——本机 WPF MediaElement 全链路
// 卡 Opening（连 WAV 都不触发 MediaOpened，普通窗口/PS/net10 环境均复现，系统级故障），
// WMP COM 内核却正常；WebView2 走独立渲染进程，绕开 WPF 媒体管线。
public class VideoWindow
{
		// 让网页壁纸的 CSS 像素 = 物理像素（抵消 Windows 显示缩放导致的整体放大）
		private static async void CompensateDpi(Microsoft.Web.WebView2.WinForms.WebView2 view)
		{
			try
			{
				string raw = await view.CoreWebView2.ExecuteScriptAsync("window.devicePixelRatio || 1");
				double dpr;
				if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dpr) || dpr <= 0.0)
				{
					return;
				}
				if (dpr > 1.01)
				{
					view.ZoomFactor = 1.0 / dpr;
					Store.Trace("VIDEOWALL dpi compensat dpr=" + dpr + " zoom=" + view.ZoomFactor.ToString("0.###"));
				}
			}
			catch (Exception ex)
			{
				Store.LogError("VideoWallpaper.CompensateDpi", ex);
			}
		}

	private HwndSource source;

	private Microsoft.Web.WebView2.WinForms.WebView2 web;

	private Action<string> status;

	private bool stopped;

	private double volume = 1.0;

	private bool muted;

	private bool audioGated;

	private object gateAppliedTo;

	// 挂起是异步的：TrySuspendAsync 还没完成就 Resume，两者会互相覆盖，
	// 结果是渲染进程最终停在挂起态、退出全屏后一直没声。用 suspendTask 串起来等它落地再唤醒。
	private System.Threading.Tasks.Task<bool> suspendTask;

	// 门状态代号：进入静音就自增，迟到的异步唤醒发现自己代号过期就放弃，避免把刚静音的页面又叫响。
	private int gateEpoch;

	// 退出全屏后的自愈看门狗：只要「不该静音」却仍处于挂起/不可见，就再补一次 Resume + 唤醒音频。
	private System.Windows.Threading.DispatcherTimer audioWatch;

	public bool IsDisposed
	{
		get
		{
			try
			{
				return source == null || source.IsDisposed;
			}
			catch
			{
				return true;
			}
		}
	}

	public bool IsHandleCreated
	{
		get
		{
			try
			{
				return source != null && source.Handle != IntPtr.Zero;
			}
			catch
			{
				return false;
			}
		}
	}

	public IntPtr Handle
	{
		get
		{
			try
			{
				if (source == null || source.IsDisposed)
				{
					return IntPtr.Zero;
				}
				return source.Handle;
			}
			catch
			{
				return IntPtr.Zero;
			}
		}
	}

	public async void Load(string path, double volumePct, bool mutedFlag, IntPtr wall, Action<string> status)
	{
		this.status = status;
		this.volume = Math.Max(0.0, Math.Min(1.0, volumePct / 100.0));
		this.muted = mutedFlag;
		try
		{
			// WM_MOUSEACTIVATE 由 WorkerW 逐层转发给被点击的子窗口；返回 MA_NOACTIVATE
			// 阻止整条链（含 WorkerW）激活——点击视频壁纸不抢焦点、无系统提示音。
			IntPtr MouseActivateHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
			{
				if (msg == 0x0021)
				{
					handled = true;
					return (IntPtr)3;
				}
				return IntPtr.Zero;
			}

			// 用 GetSystemMetrics 取虚拟屏物理像素（76/77/78/79），不要用 WPF SystemParameters.VirtualScreen*：
			// 后者返回 DIP，在 125%/150% 缩放下与 HwndSource/MoveWindow 期望的物理像素不一致，
			// 窗口会被缩到左上角且盖不满全屏。
			Rect vs = new Rect(VideoWallpaper.GetSystemMetrics(76), VideoWallpaper.GetSystemMetrics(77), VideoWallpaper.GetSystemMetrics(78), VideoWallpaper.GetSystemMetrics(79));
			IntPtr parent = wall;
			// Explorer 重启/桌面刷新时 Progman 与 WorkerW 会短暂消失（日志里表现为
			// watchdog rebuild → no desktop host window）。等一会儿重试，不要一次没找到就放弃：
			// 否则壁纸会被 Stop 掉，用户看到的是「动态壁纸自己没了」。
			for (int hostTry = 0; parent == IntPtr.Zero && hostTry < 8; hostTry++)
			{
				if (hostTry > 0)
				{
					await System.Threading.Tasks.Task.Delay(600);
				}
				parent = VideoWallpaper.FindWallWorkerW();
				if (parent == IntPtr.Zero)
				{
					// Win10 精简/自定义 shell 无 WorkerW：直接挂 Progman（AttachToWorkerW 会排到图标层之下）。
					parent = VideoWallpaper.FindWindow("Progman", null);
				}
				if (parent != IntPtr.Zero && hostTry > 0)
				{
					Store.Trace("VIDEOWALL host window retry ok n=" + hostTry);
				}
			}
			if (parent == IntPtr.Zero)
			{
				Store.Trace("VIDEOWALL no desktop host window");
				if (status != null)
				{
					DispatcherSafe(status, "未找到桌面壁纸层（Progman/WorkerW 缺失），无法创建视频壁纸窗口。");
				}
				VideoWallpaper.Stop();
				return;
			}
			HwndSourceParameters p = new HwndSourceParameters("GlassBoardVideoWallpaper")
			{
				PositionX = (int)vs.Left,
				PositionY = (int)vs.Top,
				Width = (int)vs.Width,
				Height = (int)vs.Height,
				ParentWindow = parent,
				WindowStyle = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000,
				// WS_EX_NOACTIVATE：点击壁纸层窗口时拦截 WM_MOUSEACTIVATE 冒泡，防止
				// WorkerW 被激活后 SetFocus 找不到焦点窗口而触发系统提示音。
				ExtendedWindowStyle = 0x08000000
			};
			source = new HwndSource(p);
			source.AddHook(MouseActivateHook);

			// WebView2 控件不经过 WPF 视觉树（airspace 合成在 WS_CHILD WorkerW 链下会黑屏），
			// 直接 CreateControl 后把控件句柄挂到裸窗口句柄下，纯 Win32 父子链。
			web = new Microsoft.Web.WebView2.WinForms.WebView2
			{
				DefaultBackgroundColor = System.Drawing.Color.Black
			};
			web.CreateControl();
			VideoWallpaper.SetParent(web.Handle, source.Handle);
			VideoWallpaper.MoveWindow(web.Handle, 0, 0, (int)vs.Width, (int)vs.Height, true);
			web.Visible = true;

			// 挂 WorkerW 的窗口链处于桌面 z 序底层，Chromium 的遮挡检测会把渲染进程当后台
			// 处理暂停合成（黑屏）。禁用原生遮挡计算/后台化/节流；保留 GPU 合成——
			// 软件渲染会把每帧位图 blit 到 UI 线程（2560×1440 全屏），持续占用 Dispatcher，
			// 导致全局低级鼠标钩子超时被系统摘除（大面板点击外部收不起来的根因）。
			try
			{
				System.Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling --autoplay-policy=no-user-gesture-required");
			}
			catch
			{
			}

			Store.Trace("VIDEOWALL env init...");
			System.Threading.Tasks.Task<Microsoft.Web.WebView2.Core.CoreWebView2Environment> envTask =
				Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, System.IO.Path.Combine(Store.Folder, "WebView2"));
			if (await System.Threading.Tasks.Task.WhenAny(envTask, System.Threading.Tasks.Task.Delay(20000)) != envTask)
			{
				Store.Trace("VIDEOWALL env init timeout");
				DispatcherSafe(status, "WebView2 初始化超时：运行时可能刚安装未重启电脑，请重启电脑后再开启动态壁纸。");
				VideoWallpaper.Stop();
				return;
			}
			var env = await envTask;
			if (stopped)
			{
				return;
			}
			Store.Trace("VIDEOWALL env ok");
			System.Threading.Tasks.Task ensureTask = web.EnsureCoreWebView2Async(env);
			if (await System.Threading.Tasks.Task.WhenAny(ensureTask, System.Threading.Tasks.Task.Delay(20000)) != ensureTask)
			{
				Store.Trace("VIDEOWALL ensure timeout");
				DispatcherSafe(status, "WebView2 初始化超时：运行时可能刚安装未重启电脑，请重启电脑后再开启动态壁纸。");
				VideoWallpaper.Stop();
				return;
			}
			await ensureTask;
			if (stopped)
			{
				return;
			}
			Store.Trace("VIDEOWALL ensure ok");
			web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
			web.CoreWebView2.Settings.IsStatusBarEnabled = false;
			web.CoreWebView2.Settings.IsZoomControlEnabled = false;
			web.CoreWebView2.WebMessageReceived += delegate (object s, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
			{
				if (stopped)
				{
					return;
				}
				string msg = null;
				try
				{
					msg = e.TryGetWebMessageAsString();
				}
				catch
				{
					msg = e.WebMessageAsJson;
				}
				if (string.IsNullOrEmpty(msg))
				{
					return;
				}
				if (msg.StartsWith("error", StringComparison.Ordinal))
				{
					Store.Trace("VIDEOWALL decode error: " + msg);
					if (status != null)
					{
						Action<string> cb = status;
						DispatcherSafe(cb, "视频无法解码：请换一个 MP4/H.264 编码的视频文件。");
					}
					VideoWallpaper.Stop();
				}
				else if (msg == "ready")
				{
					Store.Trace("VIDEOWALL opened ok(webview2): " + path);
					if (status != null)
					{
						Action<string> cb = status;
						DispatcherSafe(cb, "动态壁纸已启用。");
					}
					ApplyVolume();
				}
				else if (msg == "playing" || msg.StartsWith("playfail", StringComparison.Ordinal))
				{
					Store.Trace("VIDEOWALL playback state: " + msg);
				}
			};
			string dir = System.IO.Path.GetDirectoryName(path);
			string file = System.IO.Path.GetFileName(path);
			web.CoreWebView2.SetVirtualHostNameToFolderMapping("vw.local", dir, Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
			string ext = (System.IO.Path.GetExtension(path) ?? "").ToLowerInvariant();
			if (ext == ".html" || ext == ".htm")
			{
				// 网页壁纸：直接导航到用户选的 HTML，同目录的 css/js/图片/字体按相对路径走
				// vw.local 虚拟主机。页面想回传状态可以 postMessage('ready')，不回传也行——
				// 导航完成就当已启用，否则状态栏会一直停在"正在启动"。
				web.CoreWebView2.NavigationCompleted += delegate (object s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
				{
					if (stopped)
					{
						return;
					}
					Store.Trace("VIDEOWALL web loaded ok=" + e.IsSuccess + " err=" + e.WebErrorStatus + " : " + path);
					if (e.IsSuccess)
					{
						DesktopClickForwarder.Start(web);
					}
					if (status != null)
					{
						Action<string> cb2 = status;
						DispatcherSafe(cb2, e.IsSuccess ? "网页壁纸已启用。" : ("网页壁纸加载失败（" + e.WebErrorStatus + "），请检查 html 与同级资源。")); 
					}
				};
				string pageUrl = "https://vw.local/" + Uri.EscapeDataString(file);
				Store.Trace("VIDEOWALL loading(web): " + pageUrl);
				// 网页壁纸按「物理像素」呈现：Windows 缩放 125%/150% 时 WebView2 的 CSS 像素
				// 比物理像素小，页面里的画布（以及 1920×1080 设计的排版）会被整体放大裁切。
				// 用 ZoomFactor = 1/dpr 把 CSS 像素还原成物理像素，网页壁纸才是「完整铺满」而不是放大。
				CompensateDpi(web);
				web.CoreWebView2.Navigate(pageUrl);
			}
			else
			{
				string videoUrl = "https://vw.local/" + Uri.EscapeDataString(file);
			string html = "<html style='margin:0;background:#000'><body style='margin:0;overflow:hidden'>" +
				"<video id='v' src='" + videoUrl + "' playsinline preload='auto' style='width:100vw;height:100vh;object-fit:cover'></video>" +
				"<script>var v=document.getElementById('v');v.muted=true;v.onerror=function(){window.chrome.webview.postMessage('error:'+(v.error?(v.error.code||0):0));};v.onloadeddata=function(){window.chrome.webview.postMessage('ready');};var reported=false;v.onplaying=function(){if(!reported){reported=true;window.chrome.webview.postMessage('playing');}};v.addEventListener('timeupdate',function(){try{if(v.duration-v.currentTime<=0.25){v.currentTime=0;}}catch(e){}});v.addEventListener('ended',function(){try{v.currentTime=0;v.play();}catch(e){}});var p=v.play();if(p&&p.catch){p.catch(function(e){window.chrome.webview.postMessage('playfail:'+e.name);});}</script></body></html>";
				Store.Trace("VIDEOWALL loading(webview2): " + path);
				web.CoreWebView2.NavigateToString(html);
			}
			// 渲染进程窗口（Chrome_RenderWidgetHostHWND）异步创建，先静音一次，之后
			// 每 2 秒补扫直到窗口关闭，防止 Chromium 重建窗口后样式回退。
			VideoWallpaper.SilenceChromiumChain(source.Handle);
			System.Windows.Threading.DispatcherTimer silencer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.0) };
			silencer.Tick += delegate
			{
				if (stopped || source == null)
				{
					silencer.Stop();
					return;
				}
				VideoWallpaper.SilenceChromiumChain(source.Handle);
			};
			silencer.Start();
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL load failed: " + ex.GetType().FullName + " " + ex.Message);
			Store.LogError("VIDEOWALL load failed: " + ex.GetType().FullName + " " + ex.Message);
			if (status != null)
			{
				Action<string> cb = status;
				DispatcherSafe(cb, "动态壁纸启动失败，详见配置目录 session.log 与 error.log。");
			}
			VideoWallpaper.Stop();
		}
	}

	private void DispatcherSafe(Action<string> cb, string msg)
	{
		try
		{
			// 启动时 VideoWallpaper.Start(...) 不传状态回调（status=null），若调用点漏判就
			// 会在 Dispatcher 里对 null 委托求值 → NullReferenceException 弹「操作失败」窗。
			if (cb == null)
			{
				return;
			}
			if (System.Windows.Application.Current != null)
			{
				System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(delegate { cb(msg); }));
			}
			else
			{
				cb(msg);
			}
		}
		catch
		{
		}
	}

	public void Close()
	{
		stopped = true;
		try
		{
			if (audioWatch != null)
			{
				audioWatch.Stop();
				audioWatch = null;
			}
		}
		catch
		{
		}
		try
		{
			if (web != null)
			{
				web.Dispose();
			}
		}
		catch
		{
		}
		try
		{
			if (source != null)
			{
				source.Dispose();
			}
		}
		catch
		{
		}
		source = null;
		web = null;
	}

	// 全屏让位标志（由 VideoWallpaper.EnsureAudioGate 周期驱动）：命中时静音，与用户静音设置取或
	public void SetAudioGated(bool value)
	{
		if (audioGated == value)
		{
			// 页面重建（网页壁纸重新导航）后 IsMuted/挂起状态会随新 CoreWebView2 复位，需要重新落一次；
			// 用 CoreWebView2 实例比对，避免每秒重复注入脚本。
			if (value && web != null && web.CoreWebView2 != null && !stopped && !object.ReferenceEquals(gateAppliedTo, web.CoreWebView2))
			{
				gateAppliedTo = web.CoreWebView2;
				ApplyGate(true);
			}
			return;
		}
		audioGated = value;
		gateAppliedTo = (web != null) ? web.CoreWebView2 : null;
		Store.Trace("VIDEOWALL audio gate applied=" + (value ? "mute" : "unmute"));
		ApplyGate(value);
	}

	// 页面级静音：IsMuted 与挂起都可能失效（Web Audio 直出 / TrySuspendAsync 抛 AggregateException），
	// 这一层直接操作页面里的 audio/video 元素，暂停并把音量记在 window.__gbSavedVol，恢复时写回。
	private void PageAudio(bool mute)
	{
		try
		{
			if (web == null || web.CoreWebView2 == null || stopped)
			{
				return;
			}
			string js = mute
				? "(()=>{const m=[...document.querySelectorAll('audio,video')];window.__gbSavedVol=m.map(e=>e.volume);m.forEach(e=>{try{e.muted=true;e.pause()}catch(_){}});return m.length})()"
				: "(()=>{const m=[...document.querySelectorAll('audio,video')];const v=window.__gbSavedVol||[];m.forEach((e,i)=>{try{e.muted=false;if(v[i]!=null)e.volume=v[i];const p=e.play();if(p&&p.catch)p.catch(()=>{})}catch(_){}});return m.length})()";
			web.CoreWebView2.ExecuteScriptAsync(js).ContinueWith(delegate(System.Threading.Tasks.Task<string> t)
			{
				Store.Trace("VIDEOWALL page audio " + (mute ? "mute" : "restore") + " n=" + (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? t.Result : ("error:" + t.Exception?.GetType().Name)));
			});
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL page audio failed: " + ex.GetType().Name);
		}
	}
	// 全屏让位：IsMuted 是浏览器级静音，但网页壁纸（Live2D 等）的音频由渲染进程里各自的
	// AudioContext / 动态元素播放，个别页面（含 Web Audio 直出）不受 IsMuted 约束——实测仍有声。
	// 因此再叠一层：把 WebView2 隐藏并挂起（TrySuspendAsync 会停掉渲染与音频），退出全屏再恢复。
	private void ApplyGate(bool gated)
	{
		try
		{
			if (web == null || stopped)
			{
				return;
			}
			if (gated)
			{
				gateEpoch++;
				try
				{
					if (web.CoreWebView2 != null)
					{
						web.CoreWebView2.IsMuted = true;
					}
				}
				catch (Exception muteEx)
				{
					Store.Trace("VIDEOWALL mute failed: " + muteEx.GetType().Name);
				}
				PageAudio(true);
				try
				{
					if (web.CoreWebView2 != null)
					{
						suspendTask = web.CoreWebView2.TrySuspendAsync();
						System.Threading.Tasks.Task<bool> watching = suspendTask;
						watching.ContinueWith(delegate(System.Threading.Tasks.Task<bool> t)
						{
							Store.Trace("VIDEOWALL suspend ok=" + (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? t.Result.ToString() : "failed:" + t.Exception?.GetType().Name));
						});
					}
				}
				catch (Exception suspendEx)
				{
					Store.Trace("VIDEOWALL suspend threw: " + suspendEx.GetType().Name);
				}
			}
			else
			{
				int epoch = ++gateEpoch;
				// 先等挂起真正落地再唤醒，避免 Resume 抢先、挂起随后生效把声音永久掐死
				System.Threading.Tasks.Task<bool> pending = suspendTask;
				if (pending != null && !pending.IsCompleted)
				{
					pending.ContinueWith(delegate
					{
						try
						{
							web.BeginInvoke(new Action(delegate
							{
								if (epoch == gateEpoch)
								{
									ResumeAndWake("after-suspend");
								}
							}));
						}
						catch
						{
						}
					});
				}
				else
				{
					ResumeAndWake("direct");
				}
			}
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL gate error: " + ex.GetType().Name);
		}
	}

	// 取消静音：等挂起落地后由这条路径统一唤醒——Resume → 还原可见 → 解除 IsMuted →
	// 再让页面里的 audio/video 重新 play()，最后探头确认真的在响（paused/currentTime 走没走）。
		// gate 期间不再隐藏控件：WinForms 控件隐藏会销毁句柄，重新显示时按 640x360 默认尺寸重建，
		// 壁纸就缩成屏幕中央一小块。恢复后统一按虚拟屏物理像素把控件重新铺满。
		private void ReassertBounds()
		{
			try
			{
				if (web == null)
				{
					return;
				}
				Rect vs = new Rect(VideoWallpaper.GetSystemMetrics(76), VideoWallpaper.GetSystemMetrics(77), VideoWallpaper.GetSystemMetrics(78), VideoWallpaper.GetSystemMetrics(79));
				VideoWallpaper.MoveWindow(web.Handle, 0, 0, (int)vs.Width, (int)vs.Height, true);
				Store.Trace("VIDEOWALL bounds reassert w=" + ((int)vs.Width) + " h=" + ((int)vs.Height) + " visible=" + web.Visible);
			}
			catch (Exception ex)
			{
				Store.Trace("VIDEOWALL bounds reassert failed: " + ex.GetType().Name);
			}
		}

	private void ResumeAndWake(string stage)
	{
		try
		{
			if (web == null || stopped || web.CoreWebView2 == null)
			{
				return;
			}
			try
			{
				if (web.CoreWebView2.IsSuspended)
				{
					web.CoreWebView2.Resume();
				}
			}
			catch (Exception resumeEx)
			{
				Store.Trace("VIDEOWALL resume failed: " + resumeEx.GetType().Name);
			}
			try
			{
				if (!web.Visible)
				{
					web.Visible = true;
				}
				ReassertBounds();
				PageAudio(false);
			}
			catch
			{
			}
			try
			{
				web.CoreWebView2.IsMuted = muted;
			}
			catch
			{
			}
			ApplyVolume();
			WakeAudio(stage);
			EnsureAudioWatch();
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL resume stage=" + stage + " error: " + ex.GetType().Name);
		}
	}

	private void WakeAudio(string stage)
	{
		try
		{
			if (web == null || web.CoreWebView2 == null || stopped)
			{
				return;
			}
			string js = "(function(){try{window.dispatchEvent(new Event('focus'));document.dispatchEvent(new Event('visibilitychange'));}catch(e0){}var r=[];for(var i=0;i<document.querySelectorAll('audio,video').length;i++){var a=document.querySelectorAll('audio,video')[i];try{a.muted=false;a.volume=" + volume.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";if(a.paused){var p=a.play();if(p&&p.catch){p.catch(function(){})}}r.push((a.paused?'P':'S')+a.tagName[0]+Math.round(a.currentTime*10)/10);}catch(e){r.push('E');}}return r.length?r.join(','):'none';})()";
			System.Threading.Tasks.Task<string> probe = web.CoreWebView2.ExecuteScriptAsync(js);
			probe.ContinueWith(delegate(System.Threading.Tasks.Task<string> t)
			{
				Store.Trace("VIDEOWALL wake stage=" + stage + " audio=" + ((t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion) ? t.Result : "failed"));
			});
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL wake failed: " + ex.GetType().Name);
		}
	}

	// 看门狗：只要当前不该静音，却仍处于挂起或不可见状态，就补一次唤醒。
	// 覆盖「挂起/恢复竞态」「resume 后页面自己又停住」两种真实情况。
	private void EnsureAudioWatch()
	{
		try
		{
			if (audioWatch != null || web == null || stopped)
			{
				return;
			}
			audioWatch = new System.Windows.Threading.DispatcherTimer();
			audioWatch.Interval = TimeSpan.FromMilliseconds(1200.0);
			audioWatch.Tick += delegate
			{
				try
				{
					if (stopped || web == null || web.CoreWebView2 == null)
					{
						if (audioWatch != null)
						{
							audioWatch.Stop();
						}
						return;
					}
					if (audioGated)
					{
						return;
					}
					if (web.CoreWebView2.IsSuspended)
					{
						Store.Trace("VIDEOWALL watchdog resume (was suspended)");
						ResumeAndWake("watchdog");
					}
					else if (!web.Visible)
					{
						Store.Trace("VIDEOWALL watchdog show");
						ResumeAndWake("watchdog-visible");
					}
				}
				catch (Exception tickEx)
				{
					Store.Trace("VIDEOWALL watchdog error: " + tickEx.GetType().Name);
				}
			};
			audioWatch.Start();
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL watchdog start failed: " + ex.GetType().Name);
		}
	}

	public void SetVolume(double volumePct, bool mutedFlag)
	{
		volume = Math.Max(0.0, Math.Min(1.0, volumePct / 100.0));
		muted = mutedFlag;
		ApplyVolume();
	}

	private void ApplyVolume()
	{
		try
		{
			if (web == null || web.CoreWebView2 == null || stopped)
			{
				return;
			}
			bool silent = muted || audioGated;
			// 浏览器级静音：对 Web Audio、动态创建的元素、跨域音频都生效
			try
			{
				web.CoreWebView2.IsMuted = silent;
			}
			catch (Exception muteEx)
			{
				Store.Trace("VIDEOWALL mute failed: " + muteEx.GetType().Name);
			}
			string vol = volume.ToString(System.Globalization.CultureInfo.InvariantCulture);
			string flag = (silent ? "true" : "false");
			web.CoreWebView2.ExecuteScriptAsync("try{var m=" + flag + ";var vol=" + vol + ";var all=document.querySelectorAll('audio,video');for(var i=0;i<all.length;i++){try{all[i].volume=vol;all[i].muted=m;}catch(e2){}}var v=document.getElementById('v');if(v){v.volume=vol;v.muted=m;if(!m&&v.play){v.play();}}}catch(e){}");
		}
		catch
		{
		}
	}
}
