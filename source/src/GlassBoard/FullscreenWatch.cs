using System;
using System.Runtime.InteropServices;

namespace GlassBoard;

// 全屏判定（给壁纸音频让位用）：比 FullscreenState 多接一路 shell 的
// SHQueryUserNotificationState —— 独占全屏的 D3D 游戏（DXGI flip / 独占模式）里
// GetForegroundWindow 的矩形常常不是整块显示器，只靠矩形比对会漏判，声音就继续放。
public static class FullscreenWatch
{
	private const int QUNS_BUSY = 2;

	private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;

	private const int QUNS_PRESENTATION_MODE = 4;

	[DllImport("shell32.dll")]
	private static extern int SHQueryUserNotificationState(out int state);

	// shell 在启动期/锁屏切换时也会短暂报 BUSY（2），一次命中就静音会让壁纸「一开机就没声」。
	// 要求连续两次（约 3 秒）才算数；D3D 独占全屏（3）是明确信号，立刻生效。
	private static int busyStreak;

	public static bool Active(out string reason)
	{
		try
		{
			if (SHQueryUserNotificationState(out int state) == 0)
			{
				if (state == QUNS_RUNNING_D3D_FULL_SCREEN)
				{
					busyStreak = 0;
					reason = "d3d-fullscreen";
					return true;
				}
				if (state == QUNS_BUSY || state == QUNS_PRESENTATION_MODE)
				{
					busyStreak++;
					if (busyStreak >= 2)
					{
						reason = "shell-busy:" + state;
						return true;
					}
					reason = "none";
					return false;
				}
			}
			busyStreak = 0;
		}
		catch (Exception ex)
		{
			Store.Trace("FULLSCREENWATCH query failed: " + ex.GetType().Name);
		}
		if (FullscreenState.Active())
		{
			reason = "foreground-rect";
			return true;
		}
		reason = "none";
		return false;
	}

	public static bool Active()
	{
		string _;
		return Active(out _);
	}
}
