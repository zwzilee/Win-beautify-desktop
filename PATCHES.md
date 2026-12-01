# GlassBoard 修复记录（v0.9.22.5 基线）

本仓库同时保存两样东西：

| 路径 | 内容 |
| --- | --- |
| `/`（根目录） | 官方 v0.9.22.5 便携版原样文件（基线，未改动） |
| `source/` | 上游源码 `llm147369/GlassBoard-Source@ffc91a3`（main），已含本仓库的修复 |
| `dist/GlassBoard.exe` | 用 `source/` 构建出的修复版主程序（可直接覆盖到便携版目录，其余文件不变） |

## 一、先确认：0.9.22.5 官方包已含两处历史修复

上游 issue 仍标 open，但代码与二进制里都已修好，不需要重复改：

1. **issue #2（`IconNormalizer.Prune()` 集合已修改）** —— `source/src/GlassBoard/IconNormalizer.cs:55-77`
   已是「先收集待删 key、枚举结束后统一 Remove」的写法，`Prune()` 只在 `lock (glyphLock)` 内调用，
   不再在 `foreach` 中改 `Dictionary`。原崩溃栈（`IconNormalizer.cs:62` 抛
   `System.InvalidOperationException: 集合已修改`）在源码层已不成立。

2. **issue #5（中文用户名在线更新「假成功」）** —— `source/src/GlassBoard/OnlineUpdate.cs:443-506`
   已改为「脚本只写纯 ASCII，路径经环境变量 `GB_EXTRACT` / `GB_APPDIR` 以 Unicode 传入」：
   ```csharp
   "robocopy \"%GB_EXTRACT%\" \"%GB_APPDIR%\" /E /IS /IT /R:1 /W:1 /NFL /NDL /NJH /NJS >nul",
   ...
   File.WriteAllLines(script, lines, Encoding.ASCII);   // 内容纯 ASCII，路径不在脚本字面量里
   psi.EnvironmentVariables["GB_EXTRACT"] = extractedDir;
   ```
   实测证据：官方 `GlassBoard.exe` 的 UTF-16 字符串表里存在 `GB_EXTRACT`（偏移 577478），
   ASCII 表里不存在——说明发布二进制就是这套逻辑。`Encoding.ASCII` 在这里不再造成中文路径损坏。

## 二、patch 001：修复 issue #1「开机自启后点 Dock 卡死」（诊断 + 缓解）

### 症状与既有观察
- Win11 build 26200、便携版在非系统盘、启用开机自启（`--startup`）→ 登录后点 Dock 无响应；
  手动重开正常。进程属性 `Responding=true`，`session.log` 里没有崩溃或异常，没有调用栈可看。

### 根因分析（代码层）
`source/src/GlassBoard/Controller.cs` 的 `CompleteDeferredServices()`：Dock 首帧之后，
非关键初始化（自动更新、通知监听、微信气泡 Hook、聊天气泡读取、组件、灵动岛、桌面同步、
图标预热）**原先是一整段同步调用**，全部在同一次 UI 线程回调里跑完。

登录风暴期间这些步骤的首次 COM/UIA/WinRT 调用（`NotificationCenter` 的 UIA、`WeChatNotifier`
的 WinEvent Hook、`IslandHub` 的窗口初始化、`SyncDesktop` 的桌面枚举）都可能各阻塞 UI 线程
数百毫秒到数秒。它们叠在一起时，**用户点击 Dock 的输入事件排在整段初始化后面**，
表现就是「Dock 出来了，点它没反应」；手动重开之所以正常，是因为此时系统服务已经是热的。

### 改动
1. `Controller.cs`：`CompleteDeferredServices()` 改成把 10 个步骤装进队列，由新增的
   `RunDeferredStep()` **逐步**以 `DispatcherPriority.Background` 投递，一步一个回调，
   步与步之间 WPF 会先处理 `Input` 优先级的点击/悬停 —— Dock 不再被整段初始化挡住。
   - 每步独立 try/catch（沿用原策略：灵动岛失败不影响 Dock/主界面）。
   - 单步耗时 ≥300ms 记 `START service=<名字> ms=<耗时>`，开机慢步骤可直接定位。
   - 队列首尾记 `START phase=services-queued steps=10` / `START phase=services-done`。
2. `Program.cs`：新增 `internal static volatile string UiBreadcrumb`，记录 UI 线程「当前在干什么」。
   分步器与 Dock 点击路径（`Controller.Toggle`）都会更新它。
3. `HealthMonitor.cs`：新增 `Breadcrumb()`，卡顿上报带上当前 UI 步骤，例如
   ```
   卡顿 UI 线程响应延迟约 4485 ms（高频探针；用户空闲 31766 ms；当前 UI 步骤：dock-toggle:open）
   ```
   下次再「点 Dock 卡死」，`%LocalAppData%\GlassBoard\failures.log` 里能直接看到停在哪一步，
   不必再让用户手工抓堆栈。

### 构建
`source/src/GlassBoard.csproj` 是 SDK 风格 + `LangVersion 14.0` + `net48`，需要 .NET SDK 10：

```powershell
# 一次性：dotnet-install.ps1 -Channel 10.0 -InstallDir <dir>
cd source\src
dotnet build GlassBoard.csproj -c Release -o ..\..\dist
```
`source/lib/WebView2Loader.dll`、`source/lib/NPSMLib.dll`、`source/lib/Interop.UIAutomationClient.dll`
是 csproj 的必需引用，已随仓库提供（`NPSMLib.dll` 为运行时原生媒体库）。

### 实测验证（Windows 11 build 26200，x64，.NET Framework 4.8）
把 `dist/GlassBoard.exe` 覆盖到便携版目录，`--startup` 启动、清空用户配置模拟首次登录：

```
START phase=config-import ms=62
START phase=controller ms=812
START phase=watcher ms=828
START phase=services-queued steps=10 ms=2828
NOTIFY started event=False pollMs=10000
WEIXIN start ... CHAT start hook ret=True
WIDGET SYNC enabled= panels=0
ISLAND start enabled=False
BOARD open total=191ms build=74ms backdrop=1ms
WARM icons done n=32
START phase=services-done ms=4469
```

- 进程存活、`Responding=True`、无 `error.log`（仅历史 `RegisterHotKey: 外观设置 Ctrl + Alt + S`
  告警，程序按设计 fallback 到 `Ctrl + Alt + B`）、`failures.log` 无记录。
- 初始化结束后 Ctrl+Alt+Space 触发面板：`BOARD open total=5ms build=3ms` —— 输入路径正常。
- 诊断自证：对 Dock 的 UI 线程 `SuspendThread` 10 秒，`failures.log` 立即逐秒落盘
  `卡顿 ... 当前 UI 步骤：dock-toggle:open`，恢复后计时归零 —— 面包屑链路有效。

## 三、仍未闭环

- **奇安信安盾信任目录 —— 该部署里根本没有这个功能**（已取证，非操作受阻）：
  - 配置项 `D:\QiAnXin\QAXSecurity\config\Values\values.base.xml` 里
    `<Item Key="DIM.AVTrustZone.exe" Value="false"/>`，同时 `app.avtrustzone` 指向的
    `AVTrustZone.exe`、`module.qaxtrust` 的 `QAXTrust.dll`、`module.trustsdk` 的 `trustsdk.dll`
    三个文件在安装目录里**都不存在**（`Test-Path` 全为 False），只剩数据库
    `DB\dstrustedzone.db`（12,288 B，表 `DSTRUSTITEM` 0 行）和两个未被加载的 dll。
    也就是说安盾 OEM/精简部署裁掉了信任区，UI 里没有这个入口，加不进去。
  - 主界面 UI 是 Qt5（`QAXSecurity.exe`，窗口 class `Qt5QWindowIcon`），UIA 子树
    `descendants=0`，无无障碍桥，坐标点击也无处可点。
  - 实际是否需要：全盘检索 `D:\QiAnXin\QAXSecurity` 下所有 `*.log/*.txt/*.json`，
    命中 `GlassBoard` 的记录 **0 条**，本程序多次启动/构建/运行均未被拦截。
    结论是这个信任目录不是必须的，属于预防性设置。
- **WSC 里的 McAfee 残留 provider 键**（`HKLM\SOFTWARE\Microsoft\Security Center\Provider\Av\{0BE13B34-...}`）：
  管理员与 SYSTEM 均被拒（受保护键），不影响功能，仅安全中心可能仍显示一条 McAfee 记录。

## 四、装到本机（已执行，记录一下做法）

1. 备份官方 exe：`_backup\GlassBoard-official-0.9.22.5.exe`（`_backup/` 已加进 `.gitignore`）。
2. 覆盖：`dist\GlassBoard.exe` → 根目录 `GlassBoard.exe`（1802240 B，其余便携文件不动）。
3. 首次运行会弹「GlassBoard-Source · 推荐配置」，选**是**，程序据此写出
   `%LocalAppData%\GlassBoard\layout.json` 并把 `DefaultConfig.json` 改名为 `.done`——
   这个 `.done` 很关键：它保证以后（含开机自启）不再弹这个模态框。
4. 开机自启 = `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 的 `GlassBoard` 值：
   `"D:\Tentern\Downlaod\GlassBoard\GlassBoard.exe" --startup`
   （`StartupService.cs:10-14`；`StartupApproved\Run` 下**不要**留禁用标记，
   `StartupRules.Enabled` 判定 `approved[0]` 为 3 或 7 即视为已禁用）。
5. 实测（直接执行 Run 键里那条命令，等于开机场景）：
   ```
   START phase=enter ... CLR=4.0.30319.42000
   START phase=config-import ms=188   ← .done 生效，不再弹框
   START phase=controller ms=922
   START phase=services-queued steps=10 ms=2969
   START phase=services-done ms=3688
   HOTKEY init done active=7 errors=0
   ```
   启动到全部服务就绪 3.7 s；随后 Ctrl+Alt+Space → `BOARD open total=114ms`，输入路径正常，
   `failures.log` 无记录。

## 五、patch 002：修复面板文字在低透明度下看不清

### 症状
玻璃透明度被推荐配置写成 10%（`GlassMaterials.cs:40` 换算 `color.A = round(percent*255/100)` = alpha 25），
磁贴标签是 12px 白字，背后又是亮壁纸/亮网页，实测完全糊在一起；
且 `LiveBlur=false`、`BlurOverride=0` 时不做虚化，Layered 窗口（exStyle 0x80088）把背后的浏览器窗口直接透出来。

### 改动（`source/src/GlassBoard/BoardWindow.cs`，磁贴标签处）
- 先按列宽算 `captionRoom`，标签 `MaxWidth = max(12, captionRoom-12)`，不再溢出格。
- 标签外包一层 `Border`（`CornerRadius=7`，`Padding=(6,1,6,1)`，深色主题 `ARGB(120,0,0,0)`、浅色主题 `ARGB(152,255,255,255)`），
  文字再加 `DropShadowEffect{BlurRadius=2, ShadowDepth=1, Direction=270, Opacity=0.65}`。
- 只改标签本身，不动用户选定的大面板透明度；**不要**只加 DropShadow（白字+白晕在亮背景上实测无效）。

### 配置侧
- `%LocalAppData%\GlassBoard\layout.json` 是单行 JSON，`GlobalStyle.Unify=true` 时生效值取 `GlobalStyle.OpacityPercent`。
- 该文件由程序启动时重新序列化，用 `ConvertTo-Json` 回写会被重置回 10；必须直接对原文做字符串替换
  `"OpacityPercent":10,`（4 处：顶层 / Dock / GlobalStyle / Widgets）→ 88。
- 采用值：面板 / Dock / Widgets / GlobalStyle 全部 88（10% 几乎全透，88 背光文字不再透出，仍保留玻璃观感）。

### 实测（Windows 11 26200）
- 76%：标签清晰，但仍能看到背后窗口文字（`%TEMP%\gb_chip.png`）。
- 88%：`REFL judge effective=88.0 unify=true`，`BOARD open total=188ms build=64ms`，
  标签黑底白字清晰、背后 DSH 文字不再透出（`%TEMP%\gb_88.png`）；`HOTKEY init done active=7 errors=0`。

## 六、patch 003：Dock 去掉「背景板」+ 无板时图标转深色

### 需求
用户截图圈住 Dock：「先把背景板去掉，白色图标改为黑色」。

### 改动
- `source/src/GlassBoard/GlassWindow.cs`
  - 新增 `protected bool? ForceLightText;`，`DarkSurface` 改为 `ForceLightText ?? GlassMaterials.DarkSurface(CurrentMaterial, LightTheme)`
    （材质 tint/主题判定原样保留，只是允许子窗口强制「深色字形」）。
  - `ConfigureGlass` 改为 `protected virtual`，供 Dock 覆盖。
- `source/src/GlassBoard/DockWindow.cs`
  - 覆盖 `ConfigureGlass`：`DockGlassFullyTransparent()` 为真时 `ForceLightText = false`（图标/文字/标签转深色），否则 `null` 跟随原判定；
    状态切换时记 `DOCK noBoard=true icons=dark`。
  - `RunMarkerColor` 的桌面亮度估计：`t <= 0.005`（无板）时按亮壁纸 0.55 估计，运行指示点由白转黑。
- 配置：`GlobalStyle.Unify` 关掉（`Dock` 与面板解耦），面板/组件 88%，`Dock.OpacityPercent = 0`（100% 全透 = 没有板子）。
  **注意**：`layout.json` 必须写成 **UTF-8 无 BOM**——PowerShell 5.1 的 `Set-Content -Encoding UTF8` 会写 BOM，
  `DataContractJsonSerializer` 直接抛 `遇到意外字符"ï"`，程序会弹「已从安全副本恢复布局」并把改动全部回滚（本机踩过）。

### 实测（Windows 11 26200）
- 日志：`DOCK noBoard=True icons=dark`，`REFL judge effective=0.0 unify=false dock=0.0`，进程 Responding=True。
- 截图核对（DPI 感知捕获，Dock 物理矩形 460,888–1461,1021）：板子完全消失、背后窗口内容直接可见，
  电源/齿轮/显示器/手柄等系统图标与回收站、此电脑全部转成深色，与壁纸对比清楚。

## 七、patch 004：窗口层级回到「桌面层」+ 菜单白底白字 + 网页壁纸

### 1. 层级：Dock 不再置顶
- 现象：Dock 一直骑在别的程序上面（截图里压在 DSH 窗口底部），用户要求「应该在桌面壁纸层之上，而不是顶层」。
- 根因（实测）：`GlassWindow` 构造里先 `Topmost = true`，`DockWindow` 之后设 `Topmost = false`——但窗口句柄创建前设的 WPF 属性并不会真正清掉 Win32 的 `WS_EX_TOPMOST`：实测 Dock 的 exStyle 是 `0x80088`（LAYERED|TOOLWINDOW|TOPMOST），所以它始终是置顶窗口。
- 改动：`DesktopWindowPolicy.SinkToDesktopLayer(Window)`
  - 清 `WS_EX_TOPMOST`（`(style | 0x80) & ~0x8`），并把 owner（`GWL_HWNDPARENT`）指向桌面窗口 `Progman`；
  - `FindWindow("Progman", null)` 在本机（Win11 26200）返回 0（EnumWindows 明明枚举到 class=Progman），所以加了 `DesktopHostWindow()`：先 FindWindow，失败再用 `EnumWindows` + `GetClassName` 兜底。
  - Dock 在 `Loaded`、`Activated`（后台优先级补一次）以及 `ApplyTopmost()` 判定为「非置顶」时都会重新沉一次。
- 实测：`DOCK desktop-layer applied`；Dock exStyle 变 `0x80080`；`WindowFromPoint(960,950)` 在 DSH 窗口激活时返回 Chrome 渲染窗口（= Dock 已在下面）；最小化后截图 Dock 正常显示在壁纸之上。

### 2. 菜单白底白字（选单看不清）
- 根因：`MenuTheme.Colors` 用 `GlassMaterials.IsDarkTint(tint) || !light` 决定字色。用户材质色调是 `#FFFFFF`、主题是深色 → 判成「深色表面」用白字，但底板就是白色 tint（alpha 25%），结果白底白字。
- 改动：改为按**最终底色的亮度**选字色（`0.299R+0.587G+0.114B < 0.5` 才算深色表面），并把菜单最小不透明度从 25% 提到 **82%**（25% 时菜单几乎没有底，壁纸一花就糊）。
- 实测：右键 Dock 菜单白底深字，逐项清晰。

### 3. 网页壁纸
- `VideoWallpaper.Load`：扩展名为 `.html/.htm` 时不再拼 `<video>`，直接 `Navigate("https://vw.local/<文件名>")`（同目录 css/js/图片按相对路径走同一个虚拟主机），并在 `NavigationCompleted` 回调里回报「网页壁纸已启用／加载失败」。
- `WallpaperSettingsUi`：动态壁纸区新增「选择网页壁纸…」按钮（过滤 `*.html;*.htm`），与视频共用 `Wallpaper.VideoPath/VideoEnabled`，无需改配置结构。
- 实测：造了一张 `D:\Tentern\Downlaod\walls\webtest.html`（渐变 + hue-rotate 动画 + `postMessage('ready')`），启动日志
  `VIDEOWALL loading(web): https://vw.local/webtest.html` → `VIDEOWALL web loaded ok=True`，桌面确实显示该页面并持续动画；测完已把 `VideoEnabled` 复位为 false。
- 仍与 Wallpaper Engine 互斥（`VIDEOWALL blocked by Wallpaper Engine`）；WE 的 web 壁纸依赖 WE 注入的 `wallpaperPropertyListener` 等 API，只能跑通用网页，不能直接跑 WE 场景。

## 八、patch 005：Dock 豆腐块图标 + 运行列表白图标 + 面板沉层

三个症状一起收，都是「图标/窗口颜色没跟着无板状态走」：

1. **Dock 上多出一个空位**（Steam 卸载后 `Dock.ItemOrder` 里仍留着
   `C:\Users\Public\Desktop\Steam.lnk`）。`DockLayoutRules.Merge()` 现在先把
   非 `glassboard://` 的条目按 `File.Exists` 过滤一遍，再算 allowed 集合，
   死链不再在 Dock 上占一个豆腐块。
2. **运行列表入口的白色机柜图标**：`SystemGlyph()` 里 `kind == "running"` 走
   `CustomIcons.Running()` 内嵌 2.5D 图标，自适应用的是 `LightTheme`；
   无板 + 浅色壁纸时 `LightTheme` 仍是 false（深色主题），白色剪影不会被反色。
   两处 `AdaptIcon(..., LightTheme)` 改为 `AdaptIcon(..., !DarkSurface)`
   —— 跟随「实际底色深浅」，和 patch 003 的文字/线条图标同一套判定。
3. **应用启动台还压在所有窗口上**：`GlassWindow` 构造里 `Topmost = true`，
   `BoardWindow` 补 `Topmost = false` + `Loaded`/`Activated` 时
   `DesktopWindowPolicy.SinkToDesktopLayer(this)`。两件都要做：只沉层不改属性，
   WPF 每次 Show 都会按 Topmost=true 重新置顶（实测 exStyle `0x80088` 一直不降）。

实测（本机 Win11 26200）：Dock exStyle `0x80088 → 0x80080`、面板
`0x80088 → 0x80080`；PrintWindow 抓 Dock 只剩 13 个图标、无豆腐块；
运行列表图标变深色线条；按 Ctrl+Alt+Space 开面板时它位于前台普通窗口之下
（Steam 窗口在前、面板透出，说明层级已降到桌面层）。
## 九、patch 006：无板 Dock 在动态壁纸/亮壁纸下的图标与文字可读性

### 症状
`Dock.OpacityPercent = 0`（无背景板）+ 4K 动态视频壁纸时，Dock 直接压在视频帧上：深色线条图标在高亮水面、星空、浅色网页壁纸里轮廓糊成一团，用户截图圈出的「机柜图标」和标签文字几乎读不出来。

### 根因
1. patch 003 把剪影图标改成「深色」（`DarkSurface=false`）后，只有颜色变了，**没有任何背衬**——浅色壁纸上深色细线对比度不足，深色壁纸上又会消失。
2. 标签颜色取 `IconPacks.AccentColor(Dock.Accent)`，用户 Accent 是浅色 → 浅字压在亮壁纸上等于隐形。
3. 图标是 42px 位图 + 倒影，没有「描边/暗角」这类最小可读性保障。

### 改动（`src/GlassBoard/DockWindow.cs`）
- 新增 `private void ApplyGlyphBacklight(FrameworkElement element)`：`!DarkSurface` 时给**单色剪影/线条图标**加一圈白色柔光（`DropShadowEffect{BlurRadius=8, ShadowDepth=0, Direction=0, Color=White, Opacity=0.85}`）；彩色应用图标不受影响。
  调用点 4 处：字形 `TextBlock` 分支、矢量 `Bitmapize` 输出、`SystemGlyph()` 的自定义图标、`SystemGlyph()` 的运行列表 2.5D 图标。
- 每个图标正后方垫一层**极淡径向暗角**（`Border`，`1.34×iconSize`、`RadialGradientBrush` 从 `ARGB(104,0,0,0)` 到全透明、`RadiusX/Y=0.5`、`IsHitTestVisible=false`），只在 `!DarkSurface` 时插入 `grid2.Children.Insert(0, scrim)`；视觉上仍是「无板 Dock」，但轮廓在任何壁纸上立得住。
- 标签：`Foreground = DarkSurface ? AccentColor(Accent) : RGB(20,20,24)`，并同样加白色柔光描边。

### 实测
- 构建 0 错误，exe 1,805,824 B，`DOCK noBoard=True icons=dark` → `VIDEOWALL playback state: playing`。
- 桌面截图 `%TEMP%\gb_dock_scrim.png`（1001×140 裁切）：回收站/电源/齿轮/布局/机柜/显示器/手柄/文件夹在 4K 视频帧上轮廓可辨，暗角只在图标周围一小块，没有整条板的观感。
- Steam + Wallpaper Engine 已卸载，壁纸来自 `D:\Tentern\Downlaod\walls\`（尤诺 522.3 MB / 亚托莉 141.5 MB / 爱丽丝 L2D 70.5 MB），与 Steam 解耦。

## 九、patch 007：网页壁纸按物理像素呈现（L2D 壁纸「被放大」的根因）

### 症状
Wallpaper Engine 的网页型壁纸（例：碧蓝档案 爱丽丝 L2D，`3656573240`）在 GlassBoard 里整体被放大：
人物头部顶满屏幕、画面被裁掉，`loadJson.json` 里的 `scale` 无论怎么调都只是「放大多少」，
调不出作者在 WE 里那种「完整铺满 + 人物居中」的构图。

### 根因
Windows 显示缩放 125% 时，WebView2 的 CSS 像素只有物理像素的 1/1.25：
1920×1080 的屏幕拿到的是 1536×864 的 `window.innerWidth/innerHeight`。
而网页壁纸（Live2D/Spine、以及绝大多数 WE 网页壁纸）是按 1920×1080 的 CSS 空间设计的，
于是整张画布被等比放大 1.25×，构图自然溢出。

### 改动（`source/src/GlassBoard/VideoWallpaper.cs`）
- 网页分支导航前调用新增的 `CompensateDpi(WebView2 view)`：读 `window.devicePixelRatio`，
  `dpr > 1.01` 时设 `view.ZoomFactor = 1.0 / dpr`，让 CSS 像素 = 物理像素（125% → zoom 0.8），
  并记 `VIDEOWALL dpi compensat dpr=1.25 zoom=0.8`。网页从此按 1920×1080 排版。

### 顺带发现的第二个坑
`loadJson.json` 的 `startScene: true` 会播一段开场运镜，截图/观察时构图随机变化，
看起来像「调什么参数都偏」。壁纸长期挂桌面时应关掉：
`"startScene": false`、`"showTouch": false`（关掉触摸热区红框）、`"panelDisplay": false`。

### 本机落地值（`D:\Tentern\Downlaod\walls\3656573240_爱丽丝L2D\loadJson.json`）
- `"x": 840`（CSS 960 为屏幕中心，作者值 1282 是偏右构图，改 840 后人物居中）
- `"y": 1433`、`"scale": 0.75`（作者原值，配合 DPI 补偿后正好完整铺满 1920×1080）
- `"startScene": false`、`"showTouch": false`、`"panelDisplay": false`

### 实测
`VIDEOWALL dpi compensat dpr=1.25 zoom=0.8` → `VIDEOWALL web loaded ok=True`；
Win+D 后全屏截图 `docs/patch007-l2d-centered.png`：整幅插画铺满、人物居中、无红框。
## 十、patch 008：网页壁纸的鼠标点击与 BGM

### 症状
网页壁纸（Live2D）在桌面层：人物能显示、能待机动作，但**点不出对话**，**BGM 也没有**。

### 根因
1. 点击：壁纸窗口是 `WorkerW` 的 `WS_CHILD`，z 序在 `SHELLDLL_DefView`（桌面图标列表，SysListView32）
   之下 —— 点桌面空区域时鼠标消息全被 DefView 吃掉，永远到不了 WebView2。
2. BGM：Chromium 的自动播放策略默认拦media 自动播放（无用户手势），页面 `f.play()` 被 reject。

### 改动
- 新增 `source/src/GlassBoard/DesktopClickForwarder.cs`：常驻后台线程装 `WH_MOUSE_LL`（与
  `PanelDismissGuard` 同款消息泵模型）。命中窗口类名属于桌面壳层（`SysListView32` /
  `SHELLDLL_DefView` / `WorkerW` / `Progman` / `DirectUIHWND`）时，把屏幕坐标换成 WebView2
  渲染子窗口（`Chrome_RenderWidgetHostHWND`）的客户区坐标，`PostMessage` 注入
  `WM_LBUTTONDOWN/UP`；日志 `WALLMOUSE forward click down at x,y`。
- `VideoWallpaper.cs`：`WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` 追加
  `--autoplay-policy=no-user-gesture-required`，放开媒体自动播放；网页壁纸
  `NavigationCompleted` 成功后 `DesktopClickForwarder.Start(web)`。

### 实测
用一张自绘测试页 `D:\Tentern\Downlaod\walls\clicktest.html`（记录 mousedown 次数与坐标）当壁纸：
Win+D 后点 (700,500)、(1200,300) → 页面显示 `clicks: 3 @ 1200,300`、粉色标记落在 1200,300 →
点击链路端到端打通。
爱丽丝 L2D 壁纸下点人物亦已能触发动作/对话（日志同上）。

### 备注
`loadJson.json` 的 `bgmVolume` 原为 `0.1`（10%，几乎听不见），本机已调到 `0.45`。
### patch 008 追加：转发鼠标移动
第一版只转发 `WM_LBUTTONDOWN/UP`，页面收不到「指针在哪」，Chromium 的命中测试拿不到位置，
Live2D 的触摸区（PIXI `eventMode="static"` 的 Graphics）因此永远不触发 —— 页面能收到点击
（自绘测试页计数会涨），但点不到人物上。补：同一钩子里同时转发 `WM_MOUSEMOVE`（不记日志），
按下/抬起之前先有位置信息。修好后实测点击头部热区弹出对话「嘿嘿，老师，吓了一跳吗？」。
壁纸的触摸区描边已改为 alpha 0.01（肉眼不可见、命中照常）。
## 九、patch 009：全屏应用时壁纸音频让位

### 症状
像常驻播放器的动态壁纸（视频型、网页型都算）会在用户全屏玩游戏/看全屏视频时继续出声，
戴着耳机时尤其明显：游戏声音被壁纸 BGM 盖住。

### 根因
`VideoWallpaper` 只在启动时按 `Wallpaper.VideoMuted` / `VideoVolume` 落一次音量，
之后没有任何「前台是全屏应用吗」的判断；`FullscreenState.Active()` 这个已有工具只被
灵动岛与玻璃抑制用到，壁纸层没接。另外网页型壁纸的音频常由 Web Audio / 动态创建的元素播放，
逐个 `<video>` 设 `muted` 会漏。

### 改动（`source/src/GlassBoard/VideoWallpaper.cs`）
- 新增静态 `EnsureAudioGate()`：`DispatcherTimer` 每 1.5 秒跑一次 `FullscreenState.Active()`，
  状态变化时记 `VIDEOWALL audio gate fullscreen=1|0` 并驱动 `VideoWindow.SetAudioGated`。
- `VideoWindow` 增加 `audioGated` / `gateAppliedTo` 字段与 `SetAudioGated(bool)`；
  命中时 `ApplyVolume()` 走「浏览器级静音」`CoreWebView2.IsMuted = muted || audioGated`
  ——对 Web Audio、动态元素、跨域音频一律生效，同时保留原有 `#v`/全量媒体元素音量脚本。
- 页面重建（网页壁纸重新导航）会生成新的 `CoreWebView2`，`gateAppliedTo` 比对实例后重新落一次静音。

### 实测（Win11 26200）
1. 注入式验证链路：`%TEMP%\gb_force_fullscreen` 哨兵文件（临时 TESTHOOK，验证后已删）→
   `audio gate fullscreen=1` + `applied=mute`；删哨兵 4 秒后 `fullscreen=0` + `applied=unmute`。
2. 真实全屏：`msedge --start-fullscreen --new-window file:///.../webtest.html` →
   `13:06:59 audio gate fullscreen=1 / applied=mute`；F11 退出全屏 →
   `13:07:27 applied=unmute`，再进全屏又 `13:07:30 fullscreen=1 / applied=mute`。
   两个方向都命中，用户设定 `VideoMuted=false` 时恢复出声，`=true` 时保持静音。
## 十、patch 010：删掉「支持创作者」「在线反馈」两页 + 全屏静音改走挂起

### 一、设置侧边栏删两页
- `Controller.cs` 删除 `StackPanel creatorPage = func("支持创作者");` 与 `StackPanel feedbackPage = func("在线反馈");`
  整段（含反馈文案、`feedbackOpen` / `feedbackCopy` 按钮、`bool creatorLoaded` 与 `Action loadCreator`，共 67 行），
  同时删掉 `tabs.SelectionChanged += ... if (tabs.SelectedIndex == 8) loadCreator();`。
- 索引不再写死 8：两处 `Math.Min(8, selectedPage)` 改成 `Math.Min(tabs.Items.Count - 1, selectedPage)`，
  注释更新为「更新(0)/灵动岛(1)/壁纸(2)/面板与主题(3)/Dock DIY(4)/快捷键与开关(5)/桌面组件(6)/通用(7)/使用指南(8)」。
- `BuildCreatorSupport(...)` 保留为死代码（无调用、无编译影响）。
- 实测 UIA 读设置窗口 TabItem：`面板与主题 / 灵动岛 / 壁纸 / Dock DIY / 快捷键与开关 / 桌面组件 / 通用`，
  「支持创作者」「在线反馈」已不存在（截图 `%TEMP%\gb_settings.png`）。

### 二、全屏时壁纸仍有 BGM：IsMuted 不够，改挂起
- patch 009 的 `CoreWebView2.IsMuted` 对网页壁纸（Live2D 的 Web Audio）实测不生效——
  日志确实有 `applied=mute`，用户仍听到 BGM。
- 新增 `source/src/GlassBoard/FullscreenWatch.cs`：`Active(out string reason)` 先问 shell
  `SHQueryUserNotificationState`（3=D3D 全屏、2=BUSY、4=演示），再退回 `FullscreenState.Active()`（前台矩形），
  两者都不中返回 `none`。独占全屏 D3D 游戏里前台矩形常常不是整屏，只靠矩形会漏判。
- `VideoWindow.ApplyGate(bool gated)`：静音时 `IsMuted=true` + `web.Visible=false` +
  `CoreWebView2.TrySuspendAsync()`（挂起渲染进程，Web Audio 一并停掉）；恢复时 `Resume()`（仅 `IsSuspended`）+ 还原可见 + `ApplyVolume()`。
- 日志：`VIDEOWALL audio gate fullscreen=1 reason=<d3d-fullscreen|shell-busy:N|foreground-rect|none>`、
  `VIDEOWALL suspend ok=<True|False|failed:…>`。

### 三、实测（Win11 26200，本机）
1. 哨兵注入（`%TEMP%\gb_force_fullscreen`，临时 TESTHOOK，已删）：`fullscreen=1 reason=none` → `applied=mute` → `suspend ok=True`；
   删哨兵 6 秒后 `fullscreen=0` → `applied=unmute`，`PrintWindow` 抓壁纸层画面完整恢复（`%TEMP%\gb_after_resume.png`）。
2. 最终构建 0 错误，exe 1,812,992 B，已覆盖程序目录并 `--startup` 重启；`services-done ms=5781`，无新增失败记录。
## 十一、patch 011：退出全屏/取消最大化后壁纸没声音

### 症状
全屏游戏或全屏视频结束后（也包括把窗口从最大化还原那一刻），壁纸 BGM 不再响；
重启程序才恢复。

### 两个根因（都是误判/竞态，不是音量没写回）
1. **最大化窗口被当成全屏**：`FullscreenState.Active()` 只比对窗口矩形是否盖满显示器。
   任务栏自动隐藏时，普通「最大化」的窗口同样盖满，于是 gate 一直 `fullscreen=1`，
   壁纸被无限期静音——用户看到的就是「退出最大化声音没回来」。
2. **挂起/恢复竞态**：`TrySuspendAsync()` 是异步的，patch 010 在取消静音时立刻 `Resume()`；
   若 Resume 早于挂起落地，渲染进程最终停在挂起态，之后再也不自己恢复。
   另外 shell 在启动期会短暂报 `QUNS_BUSY(2)`，一次命中就静音会让壁纸「一开机就没声」。

### 改动
- `source/src/GlassBoard/FullscreenState.cs`：新增 `LooksFullscreenByStyle(window)` ——
  读 `GWL_STYLE`，带 `WS_THICKFRAME(0x00040000)` 的窗口（可调整大小的普通最大化窗口）不算全屏；
  真全屏（游戏独占 / 浏览器 F11）是无边框 `WS_POPUP`，照旧命中。
- `source/src/GlassBoard/FullscreenWatch.cs`：`QUNS_BUSY(2)` / `QUNS_PRESENTATION_MODE(4)`
  要求**连续两次**（约 3 秒）才判定，`QUNS_RUNNING_D3D_FULL_SCREEN(3)` 仍立刻生效。
- `source/src/GlassBoard/VideoWallpaper.cs`：
  - 新增 `suspendTask` 字段保存挂起任务；取消静音时若挂起还没完成，`ContinueWith` 等它落地再唤醒。
  - 新增 `gateEpoch`：每次静音自增，迟到的唤醒发现自己过期就放弃，避免把刚静音的页面又叫响。
  - 新增 `ResumeAndWake(stage)`：Resume（仅 `IsSuspended`）→ 还原可见 → 解除 `IsMuted` → `ApplyVolume()` → `WakeAudio()`。
  - 新增 `WakeAudio(stage)`：注入脚本派发 `focus` / `visibilitychange`，再对页面里所有
    `audio`/`video` 置 `muted=false`、写回音量、对 paused 的调用 `play()`，并把结果
    （`S`=playing / `P`=paused / `E`=异常 + 播放进度）打到 `VIDEOWALL wake stage=… audio=…`。
  - 新增 `EnsureAudioWatch()` 看门狗（1.2 秒）：不该静音却仍 `IsSuspended` 或不可见时补一次 `ResumeAndWake`；
    `Close()` 里停表。

### 实测（Win11 26200，Live2D 网页壁纸）
1. 启动不再误静音：`13:47:13` 整条启动链路无 `gate=mute`。
2. 真全屏：Edge `--start-fullscreen` → `13:47:55 gate fullscreen=1 reason=shell-busy:2` → `applied=mute` → `suspend ok=True`。
3. 关闭全屏窗口：`13:47:59 fullscreen=0` → `applied=unmute` → `wake stage=direct audio="SA40,SA0"`
   （两个音频元素都在 playing，进度 40 秒），随后 6 秒内无再次静音。
4. 最终构建 0 错误，exe 1,816,064 B，已覆盖程序目录并 `--startup` 重启。
## 十二、patch 012：把「最大化窗口」也按全屏处理（按用户要求）

用户口径：**普通最大化窗口也要算全屏**——壁纸静音让位；退出最大化/退出全屏后声音必须恢复。

### 改动（`source/src/GlassBoard/FullscreenState.cs`）
- 撤销 patch 011 的 `WS_THICKFRAME` 排除（那条会把最大化窗口判成非全屏，与用户要求相反）。
- 新增 `Covers(rect, target)`：前台窗口矩形 **盖满整块显示器**（真全屏 / 任务栏自动隐藏的最大化）
  **或盖满工作区**（任务栏可见时的最大化）都算全屏 → 返回 true。
- 保留 patch 011 的其它修复（挂起落地再唤醒、`gateEpoch`、`WakeAudio`、1.2 秒看门狗），
  以及 `FullscreenWatch` 里 `QUNS_BUSY` 需连续两次才判定。

### 实测（Win11 26200，1920×1080，任务栏可见）
1. 最大化 DSH 窗口：`13:50:49 gate fullscreen=1 reason=foreground-rect` → `applied=mute` → `suspend ok=True`。
2. 还原窗口：`13:51:25 fullscreen=0` → `applied=unmute` → `wake stage=direct audio="SA0,SA0"`（两个音频元素均 playing）。
3. 连续两轮「最大化 → 还原」：`mute 23→24`、`unmute 21→22`，每次还原都跟着一次 `wake … audio="S…"`，没有卡在静音或挂起态。
4. 最终构建 0 错误，exe 1,816,064 B，已覆盖程序目录并 `--startup` 重启。
## 十三、patch 013：修「最大化→还原后壁纸缩成中间一小块」+ 页面级静音兜底

用户给的现象：按前面的口径把最大化当全屏后，退出最大化，壁纸只剩屏幕中央约 640×360 一块，
桌面图标与组件全错位。

### 根因
- `VideoWindow.ApplyGate(true)` 里为了让声音彻底停，做了 `web.Visible = false`。
- WebView2 是 WinForms 控件、且句柄被 `SetParent` 挂到裸 WorkerW 窗口下（不经 WPF 视觉树），
  隐藏会让 `Control` 销毁窗口句柄；恢复时 `Visible = true` 按控件默认尺寸 **640×360** 重建。
- 而尺寸只在创建时设过一次：`VideoWallpaper.MoveWindow(web.Handle, 0, 0, (int)vs.Width, (int)vs.Height, true)`
  （`VideoWallpaper.cs:762`，`vs` 取 `GetSystemMetrics(76..79)`）→ 重建后没人再铺满。

### 改动（`source/src/GlassBoard/VideoWallpaper.cs`）
1. 删掉 gate 里的 `web.Visible = false`（挂起已足够停音频，隐藏是多余的）。
2. 新增 `private void ReassertBounds()`：按虚拟屏物理像素重新 `MoveWindow` 铺满，
   日志 `VIDEOWALL bounds reassert w=1920 h=1080 visible=True`。
3. `ResumeAndWake` 中改为「只有确实被隐藏过才 `Visible = true`」，随后无条件 `ReassertBounds()`。
4. 新增 `private void PageAudio(bool mute)`：直接对页面里所有 `audio`/`video` 暂停并静音，
   音量存 `window.__gbSavedVol`，恢复时写回并 `play()`。理由：实测 `TrySuspendAsync()`
   在网页壁纸下会返回 `failed:AggregateException`，`IsMuted` 对 Web Audio 也不可靠——
   这一层是兜底，日志 `VIDEOWALL page audio mute n=2` / `restore n=2`。

### 实测（最大化 → 还原，两轮）
- 静音：`page audio mute n=2`、`suspend ok=failed:AggregateException`（挂了没成功，但页面已静音）。
- 还原：`bounds reassert w=1920 h=1080 visible=True` → `page audio restore n=2` → `wake … audio="SA19.1,SA0"`。
- `PrintWindow` 抓壁纸层确认整幅 1920×1080 铺满、人物居中（`docs/patch013-wallpaper-full.png`）。
- exe 1,817,600 B，已覆盖程序目录并 `--startup` 重启。
## 十四、v0.9.22.5-fix3 发布

- Release: `v0.9.22.5-fix3`（tag 指向 `0cf427c`）https://github.com/zwzilee/Win-beautify-desktop/releases/tag/v0.9.22.5-fix3
- 资产：`GlassBoard_v0.9.22.5_fix3.zip` 3,132,146 B（35 文件，shipping 便携包，不含 source/dist/docs），
  sha256 `18441CECBEDA4028E4CA9B94FDEDD0CAEE2C57106CB18A03550F803F5ED9D199`；
  `GlassBoard_fix3.exe` 1,817,600 B，sha256 `14B3824683F76EB5A224D35F27AD3EDB6B9EF04AEEBF38CAE3F4D26D9EBE5647`。
- 两个资产 HEAD 请求均 200，可下载。
- 打包要点：zip 里 `DefaultConfig.json.done` 还原成 `DefaultConfig.json`（新装用户走推荐配置引导）；
  排除 `*.pdb`、`source/`、`dist/`、`docs/`、`_backup/`；打包前 exe 若在运行需从 `dist\` 复制一份再上传。
## 十五、patch 014：面板清空 + 深色字 + Dock 文件夹/回收站 + 新增软件自动进面板

用户要求（2026-12-01）：删掉启动台里的所有图标做初始化；右上角白字压白玻璃看不清，改深色字；Dock 上加「文件夹」「回收站」两个入口；新装的软件自动进启动台。

### 改动
- **面板文字颜色按玻璃底色决定**（`BoardWindow.cs`）：新增 `ConfigureGlass` 重写，`ForceLightText = GlassMaterials.IsDarkTint(tint)`。原来 `GlassMaterials.DarkSurface` 是 `IsDarkTint(tint) || !light`，深色主题恒为白字，而 tint 是 `#FFFFFF`、面板 88% 不透明 → 白字压白玻璃。磁贴标签的文字色改成跟「药丸底」配对（黑底白字 / 白底深字），不跟着面板走。
- **Dock 增加文件夹入口**（`DockLayoutRules.cs` / `DockOptions.cs` / `DockWindow.cs`）：
  - 新常量 `Folder = "glassboard://dock/folder"`，`DockOptions.ShowFolder = true`；
  - `DockButton("folder", null, …)` 必须传 `glyphKind: "folder"`，否则 `"folder"` 会被当成文字画出来（第一次就是画出了 fold 四个字母）；
  - 图标 `FolderGlyph(double size)` 用 24 系几何路径自绘，配色沿用 `TextBrush` + `ApplyGlyphBacklight` 柔光，与其它线条图标一致；
  - 不能把 folder 塞进 `DockLayoutRules.SystemKeys`——`ArrangeDockItems()` 里已经有一段「文件夹聚合按钮固定排最后」的 `tail` 逻辑，两处都加会让同一个 Button 被 `Items.Children.Add` 两次，抛 `System.ArgumentException: 指定的 Visual 已经是另一个 Visual 的子级`（第一次构建就是这么崩的）。
- **回收站不再被「收纳整合」吃掉**：`Visible` 里 `recycle` 从 `!folded && o.ShowRecycle` 改成 `o.ShowRecycle`。
- **启动时的桌面补收默认关闭**（`Preferences.cs` / `Controller.cs`）：新增 `public bool DesktopSyncOnStart = false;`，`desktop-sync` 步骤里 `else` 改成 `else if (Prefs.DesktopSyncOnStart)`。原来每次开机都会把桌面上所有文档/文件夹补进面板，用户在面板里删掉的图标下次开机又被加回来（`removed.json` 的墓碑还会被 `RemovalRules.ReconcileActive` 清掉）。关掉后：
  - 面板保持用户删完的样子；
  - 新出现的快捷方式仍由 `DesktopWatcher` 自动收录（`AutoDesktopImport` 默认 true）。

### 实测
- 面板清空后重启 3 次仍为 0 个入口；运行中往桌面放一个 `.lnk`，7 秒内自动出现在面板（`layout.json` 的 `Apps` 从 0 → 1）。
- Dock 现在从右往左：应用面板 / 此电脑 / 控制中心 / 回收站 / 文件夹（`PrintWindow` 抓图 `%TEMP%\gb_dock_v2.png`）。
- 面板截图 `%TEMP%\gb_board_v2.png`：右上角「+ 批量添加 / 多选 / ⚙ / … / ×」与底部状态行都是深色字，白玻璃上清晰。

## 十六、patch 015：Dock 拖入图标「显示不全」

### 症状
从桌面把几个快捷方式拖进 Dock 后，Dock 只显示其中一部分，还多出一个豆腐块 `□`；UIA 里 Dock 只有 6 个 Button，而 `layout.json` 的 `Apps` 里 `Pinned=true` 有 6 条。

### 根因（两处叠加）
1. `DockWindow.ArrangeDockItems()` 按 `LayoutKeys`（= `DockLayoutRules.Common(Prefs)`，由 `Prefs.Dock.ItemOrder` 派生）重排按钮，取不到 key 的按钮**直接丢弃**；而拖动固定只走 `DockPinRules.Apply()`，它写的是 `Prefs.DockOrder` + `Entry.Pinned`，**不写 `Dock.ItemOrder`** → 新拖进去的应用构建出来了却被静默扔掉。
   证据：临时插桩 `DOCK build list=6 num2=6 num3=6 items=7`（6 个应用按钮建好了，Arrange 之后只剩 6 按钮 + 1 分隔条）。
2. 那 4 条 `C:\Users\Public\Desktop\*.lnk`（Edge/QQ/微信/WPS 教育版）**已经是死链**，图标提取返回 null → 画成一团灰色光斑；`□` 是「更多」按钮在缺字体下的豆腐块。

### 改动（`source/src/GlassBoard/`）
- `DockWindow.cs` `ArrangeDockItems()`：`LayoutKeys` 之后把「有 key 但不在 layoutKeys 里、也不是 folder」的按钮补进 `collection`（`stray`），再统一插入到最后一个非系统按钮之后 → 拖动固定立即生效，不再被丢弃。
- `DockWindow.cs` 新增 `private static bool IsLaunchable(Entry a)`（有 `LaunchTarget`，或文件/目录存在，或 `glassboard://` 系统键），`Refresh()` 里过滤死链并记 `DOCK skip missing n=… first=…` → 死链不再画灰块（条目仍留在 `Apps`，文件回来还会显示）。
- 本机数据修正：`layout.json` 里 4 条死链重指向真实快捷方式（`C:\ProgramData\Microsoft\Windows\Start Menu\Programs\...`）。

### 实测
- 修复前：`DOCK build … items=7`，UIA children=6，宽 446。
- 修复后：`items=11`（10 按钮 + 分隔条），UIA children=10，宽 702；截图 `docs/patch015-dock-all.png` 确认 QQ / 微信 / Edge / Folia / WPS / 小幻影视 / 文件夹全部显示，无灰块、无豆腐块。
- exe 1,819,648 B。
## 十七、patch 016：Dock 尾部「运行列表」按钮（替换任务栏）

### 需求
用户截图标注：文件夹之后要有分隔线，再接一个按钮，点击显示当前正在运行的应用（任务栏替代品）。

### 改动（`source/src/GlassBoard/DockWindow.cs`）
- `ArrangeDockItems()`：新增 `private static bool IsTailKey(string key)`，`folder` 与 `running` 两项固定排在 Dock 最右（顺序：文件夹 → 分隔线 → 运行列表），不再参与 `ItemOrder` 顺序；`layoutKeys` 循环里跳过这两项，`stray` 也排除，避免同一 Button 被 `Items.Children.Add` 两次（第一次试装就崩在 `System.ArgumentException: 指定的 Visual 已经是另一个 Visual 的子级`）。
- 分隔线：原先只在 `glassboard://dock/apps` 之后插入，现在 `apps` 与 `folder` 之后都插（`Dock.ShowSeparator` 控制）。
- 运行列表按钮本身复用 `dock.ShowRunningList`（本机 `layout.json` 已置 true），点击走 `AddSystemButton` 的 action → `OpenRunningList()` 弹图标网格，左键切窗口、右键任务栏式菜单。
- **弹层可见性修复**：Dock 沉在桌面层（owner=Progman），它的 `Popup` 会跟着沉到壁纸后面，点开完全看不见（日志有 `RUNNINGLIST popup at …` 但屏幕上没有）。新增 `RaisePopupTopmost(Popup)`：在 `popup.Opened` 回调里取 `PresentationSource.FromVisual(popup.Child) as HwndSource`，`SetWindowLongPtr(handle, -8, IntPtr.Zero)` 清 owner + `SetWindowPos(handle, HWND_TOPMOST, …, 0x0013)` 置顶。
  - 坑一：必须放在 `Opened` 的回调里（HWND 创建之后），紧跟 `popup.IsOpen = true` 同步调用时 `FromVisual` 拿到的还是 Dock 自己的 HwndSource。
  - 坑二：`DockWindow` 里已有 `SetWindowPos` 的 `[DllImport]`（L5758），再加一份会 `CS0111`。

### 实测
- Dock 12 个子元素（10 应用/系统按钮 + 分隔线 + 文件夹 + 运行列表），顺序：应用面板 / 回收站 / 控制中心 ‖ QQ / 微信 / Edge / Folia / 小幻影视 / WPS / 文件夹 ‖ 运行列表。
- 点运行列表：`RUNNINGLIST click open=null` → `RUNNINGLIST popup at 802,604 size=272x96`，截图 `docs/patch016-running-popup.png` 确认弹出 10 个运行程序图标（2 行网格）且浮在壁纸之上。
- 截图 `docs/patch016-dock-running.png`（Dock 尾部顺序与分隔线）。
## 十八、v0.9.22.5-fix4 发布

- tag `v0.9.22.5-fix4` → `0b77f88`；release id 464454162。
- 资产：`GlassBoard_v0.9.22.5_fix4.zip` 3,136,947 B / `C8116054228E6EEDA5D72B07FF81439AB362935E3C8AB916AFF8B98FB4EBA58A`；`GlassBoard_fix4.exe` 1,820,160 B / `A8CA8AFDA314D5765AD13A6DB7AF53350485AE0BEA1E1ACD36F54EA990BF560C`。
- 打包脚本 `D:\Tentern\tmp\mk_release_fix4.ps1`、发布脚本 `D:\Tentern\tmp\pub_release_fix4.ps1`。
- 坑：写 here-string 的 `.ps1` 必须用 **CRLF** 且 `'@` 顶格，否则 PowerShell 5.1 报「字符串缺少终止符」。
## 十九、patch 017：修「未将对象引用设置到对象的实例」弹窗（壁纸启动失败时）

### 症状
开机后弹出 `GlassBoard-Source / 操作失败，详情已记录在配置文件夹 error.log。未将对象引用设置到对象的实例。`
`error.log`：`System.NullReferenceException` at `GlassBoard.VideoWindow.<>c__DisplayClass19_0.<DispatcherSafe>b__0()`。

### 根因（两处）
1. `VideoWallpaper.cs` 的 `Load(path, volume, muted, wall, status)` 里 `DispatcherSafe(status, …)` 三个调用点（L735 未找到桌面壁纸层、L783/L797 WebView2 初始化超时）**没有判 `status != null`**；而启动路径 `Controller.cs:302 VideoWallpaper.Start(path, volume, muted)` 不传状态回调 → `cb` 为 null，Dispatcher 回调里 `cb(msg)` 抛 NRE，被全局异常处理器弹窗。
2. 触发条件：`session.log` 里 `VIDEOWALL watchdog rebuild` → `VIDEOWALL no desktop host window`（Explorer 重启/桌面刷新时 Progman 与 WorkerW 短暂消失），一次找不到就 `Stop()`，壁纸直接被关掉，用户看到「动态壁纸自己没了」。

### 改动（`source/src/GlassBoard/VideoWallpaper.cs`）
- `DispatcherSafe(Action<string> cb, string msg)` 开头加 `if (cb == null) return;`，并在三处调用点补 `if (status != null)`。
- 桌面宿主窗口改为**重试**：`for (int hostTry = 0; parent == IntPtr.Zero && hostTry < 8; hostTry++)`，每次 `Task.Delay(600)` 后重新 `FindWallWorkerW()`（现改为 `internal`，供 `VideoWindow` 调用）→ 再退 `FindWindow("Progman")`；成功且非首轮记 `VIDEOWALL host window retry ok n=…`。
- 另：`D:\Tentern\tools` 被清空（连 dotnet SDK 一起没了），重新用 `dotnet-install.ps1 -Channel 10.0 -InstallDir D:\Tentern\tools\dotnet10` 装回 SDK 10.0.404 才能继续构建。

### 实测
- 重启后 `VIDEOWALL loading(web): https://vw.local/index.html` → `VIDEOWALL web loaded ok=True`，无弹窗，`error.log` 为空；exe 1,820,672 B。
## 二十、v0.9.22.5-fix5 发布

- tag `v0.9.22.5-fix5` → `12d2b5a`（patch 017）；release id 464482955：
  https://github.com/zwzilee/Win-beautify-desktop/releases/tag/v0.9.22.5-fix5
- 资产：`GlassBoard_v0.9.22.5_fix5.zip` 3,138,230 B / `64C9F79BCD5BC42CE5C3D6C15C2C7B8991298DD408281EFDC1A69612763E8607`；
  `GlassBoard_fix5.exe` 1,820,672 B / `8050492937C032D3255DF13C6F5EE1AD8559CB8463CC0B814E211B53AB709081`；HEAD 均 200。
- 脚本 `D:\Tentern\tmp\mk_release_fix5.ps1`、`D:\Tentern\tmp\pub_release_fix5.ps1`。
- 装完实机重启验证：`VIDEOWALL web loaded ok=True`，`error.log` 不存在（无弹窗）。
## 二十一、patch 018：控制中心看不清

用户报：控制中心里按键弹出的选单、以及面板本身「有时候看不清楚」。

### 根因（两处，都要改）
1. `ControlCenterWindow.RefreshStyle()` 里 `GlassPercent = Math.Max(10.0, dock.OpacityPercent);`。
   Dock 用的是全透（`Dock.OpacityPercent = 0`，无背景板），控制中心跟着取 0 之后被 10% 兜底，
   整块面板只有一成底色，Wi-Fi / 蓝牙 / 音量这些字直接糊在动态壁纸上。与右键菜单对齐后改成
   `Math.Max(82.0, dock.OpacityPercent)`（菜单同款 82% 口径）。
2. 白字压白玻璃：`GlassWindow.TextBrush` 由 `DarkSurface => ForceLightText ?? GlassMaterials.DarkSurface(CurrentMaterial, LightTheme)`
   决定，而 `GlassMaterials.DarkSurface` 是 `IsDarkTint(tint) || !light`。用户的 tint 是 `#FFFFFF`、
   主题是深色 → 判成深色面 → 白字，压在白玻璃上等于看不见。

### 改动
- `ControlCenterWindow.cs`
  - 新增 `protected override void ConfigureGlass(DockOptions options, MaterialOptions material = null)`：
    `ForceLightText = GlassMaterials.IsDarkTint((mat == null) ? null : mat.Tint);`（`mat = material ?? C.Prefs.Dock.Material`）。
    与 `BoardWindow`、右键菜单同一套判据：看 tint 亮度，不看主题。
  - `RefreshStyle()`：`GlassPercent = Math.Max(82.0, dock.OpacityPercent);`。
  - 构造函数里在 `BuildUi();` **之前**先调一次 `ConfigureGlass(C.Prefs.Dock);` ——`TextBlock` 在
    创建时就把 `TextBrush` 的实例抓走了，之后再改 `DarkSurface` 不会回头刷新，必须先定字色再建控件。

### 实测
- `PrintWindow` 抓控制中心窗口（384×430，`%TEMP%\gb_cc3.png`）：标题「控制中心」、Wi-Fi、输出设备等
  全部为深色字，压在 82% 白玻璃上清晰可读；`error.log` 无新增。
- exe 1,820,672 B，已部署并 `--startup` 运行。
## 二十二、v0.9.22.5-fix6 发布

- tag `v0.9.22.5-fix6` → `b38266a`（patch 018）；release id 464506792：
  https://github.com/zwzilee/Win-beautify-desktop/releases/tag/v0.9.22.5-fix6
- 资产：`GlassBoard_v0.9.22.5_fix6.zip` 3,139,252 B / `27E266A4E0C13F8F06EC4FEDE5DD726E558BB1137EC5686687E92088B3886EB0`；
  `GlassBoard_fix6.exe` 1,820,672 B / `60C1B89F6D2F74205E172144B2E0C93C00C3242788E846553D301E19770D1974`。
- 脚本 `D:\Tentern\tmp\mk_release_fix6.ps1`、`D:\Tentern\tmp\pub_release_fix6.ps1`（**写 UTF-8 必须带 BOM**，否则 PS 5.1 读成 ANSI，`说明.txt` 变乱码路径直接报 PathNotFound）。