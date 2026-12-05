# MacUI — Spotlight 搜索 + 前台调度 + 触顶状态栏

轻量的 Windows 桌面增强工具:单进程 WPF(.NET 8)、零第三方依赖。本机实测启动后私有内存约 60MB(工作集约 112MB)。

## 功能

| 功能 | 快捷键 / 触发 | 说明 |
|---|---|---|
| **Spotlight 搜索** | `Ctrl+Space`(可改键) | 居中毛玻璃面板,模糊搜索开始菜单应用(.lnk),↑↓ 选择、回车启动、Esc 关闭 |
| **前台调度** | `Ctrl+Tab`(Shift+Tab / ←→ 反向) | 居中低透明度深色 frost 应用条(按 Z 序=最近使用排序);鼠标悬停也可选中;**松开 Ctrl 即切换**;Esc 取消 |
| **触顶状态栏** | 鼠标顶到屏幕上缘 | 全宽毛玻璃菜单栏滑出:输入法(中/EN)+ 运行中应用图标(单击切换)+ WiFi + 音量 + 电量 + 时间 + 控制中心 + 设置;鼠标离开 0.3 秒自动收回 |
| **控制中心** | 点状态栏三条横线按钮 | iOS 风格 24px 圆角磨砂面板,从顶部「飞出 + 缩放」展开:时钟 / 音量滑条(真实系统主音量,点击轨道即定位)/ 系统深色浅色切换 / 网络适配器设置入口 / 显示桌面 / 电量。面板展开期间状态栏常显,鼠标移出 0.3 秒收回 |

托盘图标:设置 / 功能开关 / 开机自启 / 退出。

## 全局接管说明(重要)

两个快捷键均为**系统级全局接管**:

- `Ctrl+Space` 会覆盖系统中英文输入法切换(可在设置改为 `Alt+Space` 等)
- `Ctrl+Tab` 会覆盖浏览器/编辑器内的"切换标签页"(可在 config 改键)

## 安装(可选目录)

装到哪个盘、哪个目录由你决定,不写死 C 盘。仓库自带安装脚本:

```
powershell -ExecutionPolicy Bypass -File scripts\install.ps1                             # 弹窗选目录
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -InstallDir D:\app\MacUI    # 直接指定
```

不传 `-InstallDir` 会弹出文件夹选择框(默认定位到 `D:\app`,可在其中新建子目录),脚本会在选中位置建一个 `MacUI` 文件夹。

脚本依次做五件事:停掉正在运行的实例 → `dotnet publish` 最新代码 → 写开机自启(`HKCU\...\Run`) → 建开始菜单快捷方式 → 启动新版本。

- 换目录:再执行一次并指定新路径即可,自启与快捷方式会自动跟着改
- 清理旧目录:加 `-RemoveOld`(默认只提示、不删)
- 只装不启动:加 `-NoLaunch`
- 目标目录需要管理员权限时(如 `C:\Program Files`),请用管理员身份运行脚本

卸载:删除安装目录,再删注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下的 `MacUI` 值和开始菜单里的 `MacUI.lnk`。

## 构建

需 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)(Windows):

```
dotnet build src/MacUI/MacUI.csproj -c Release
dotnet run --project src/MacUI -- -c Release   # 或直接运行 bin/Release/net8.0-windows/MacUI.exe
```

仅依赖 Windows 自身组件(Win32 / Core Audio / DWM),无任何 NuGet 包。

## 配置

`%APPDATA%\MacUI\config.json`:

- `hotkey`:Spotlight 热键(默认 `Ctrl+Space`)
- `switcherHotkey`:前台调度热键(默认 `Ctrl+Tab`,可改如 `Alt+Tab`;按住主修饰键即"按住不放"的那颗,松开提交)
- `spotlightEnabled` / `switcherEnabled` / `statusBarEnabled`:功能开关
- `statusBarAutoHideDelay`:状态栏自动收回延迟(毫秒,默认 300)
- `theme`:`system` / `dark` / `light`

## 技术要点

- 全部系统交互走 Win32 P/Invoke 与 DWM:`RegisterHotKey` 全局热键、低级键盘钩子(`WH_KEYBOARD_LL`,抢在输入法之前接住 Ctrl+Tab)、Core Audio(`IAudioEndpointVolume`)、`SHGetFileInfo` 图标提取、`SetWindowRgn` 圆角、`MonitorFromPoint` + `GetDpiForMonitor` 多屏/多 DPI —— 零 NuGet 依赖
- 状态栏/面板为 `WS_EX_NOACTIVATE` + `WS_EX_TOOLWINDOW`:点击不抢焦点、不进任务视图
- 前台调度支持鼠标悬停选中、左右方向键、Shift+Tab 三种选择方式
- **控制中心单层圆角**:毛玻璃需要 `AllowsTransparency=False`(否则 Acrylic 失效),此时 XAML 的 `CornerRadius` 裁不了窗形,会露出 DWM 自带的 8px 圆角形成"双边框"。解法是 `SetWindowRgn` + `CreateRoundRectRgn` 按物理像素裁出 22 DIP 圆角,并关掉 `DWMWA_WINDOW_CORNER_PREFERENCE`,同时用 `DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE` 去掉外描边
- **系统深浅色切换**写 `HKCU\...\Themes\Personalize` 的 `AppsUseLightTheme` / `SystemUsesLightTheme` 并广播 `WM_SETTINGCHANGE("ImmersiveColorSet")`,系统所有应用随之切换
- **展开/收起动画**用原生 `SetWindowPos` 逐帧改窗口真实尺寸(右上缘锚定)+ Viewbox 等比缩放内容,不依赖 WPF 的 `Window.Width/Height` 属性动画 —— 实测在 `WindowChrome` 窗口上逐帧设置这两个属性会被系统/布局回吞,导致动画卡住;每帧同步 `SetWindowRgn` 让 24px 圆角始终贴合窗口
- 控制中心展开时通过 `App.SetControlCenterOpen` → `StatusBarWindow.RevealFor` 登记"常显理由",状态栏的自动收回逻辑据此豁免,避免鼠标从状态栏下移到面板时菜单栏被收走
