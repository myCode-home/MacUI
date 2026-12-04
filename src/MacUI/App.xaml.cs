using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MacUI.Core;
using MacUI.Windows;
using WinForms = System.Windows.Forms;

namespace MacUI;

/// <summary>
/// MacUI — Spotlight 式全局搜索(默认 Ctrl+Space 呼出)。
/// 其余桌面模块已按需求移除;托盘图标提供设置与退出。
/// </summary>
public partial class App : Application
{
    private const int HotkeyId = 0xB00B;
    private const int HotkeySwitcher = 0xB00C;
    private const int HotkeySwitcherBack = 0xB00D;
    private static Mutex? _mutex;

    public static AppConfig? Cfg { get; private set; }
    private static SpotlightWindow? _spotlight;
    private static SettingsWindow? _settings;
    private static StatusBarWindow? _statusBar;
    private static ControlCenterWindow? _controlCenter;
    private static IntPtr _spotHwnd;
    private static bool _hotkeyOn;
    private static WinForms.NotifyIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, "MacUI_SingleInstance", out bool isNew);
        if (!isNew) { Shutdown(); return; }

        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);
            args.Handled = true;   // 常驻工具,尽量不崩
        };

        Cfg = AppConfig.Load();

        // 清理旧版本遗留的任务栏自动隐藏状态(不再管理任务栏)
        if (Cfg.TaskbarOriginalAutoHide != null)
        {
            try { Native.SetTaskbarAutoHide(Cfg.TaskbarOriginalAutoHide == true); } catch { }
            Cfg.TaskbarOriginalAutoHide = null;
            Cfg.Save();
        }

        AppTheme.SetMode(Cfg.Theme);

        _spotlight = new SpotlightWindow();
        _spotHwnd = new WindowInteropHelper(_spotlight).EnsureHandle();
        HwndSource.FromHwnd(_spotHwnd)!.AddHook(WndProc);
        RegisterHotkey();

        // 低级键盘钩子兜底:输入法(豆包/搜狗等)会用 WH_KEYBOARD_LL 吞掉 Ctrl+Tab,
        // 优先级高于 RegisterHotKey。装自己的钩子抢在前面接住按键。
        // 只在 RegisterSwitcherHotkeys 里装一次 —— 重复安装会把钩子拆了重建。
        RegisterSwitcherHotkeys();
        StartHookKeeper();

        if (Cfg.StatusBarEnabled) { _statusBar = new StatusBarWindow(); }   // 触顶呼出,不主动显示

        InitTray();
    }

    /// <summary>安装切换器低级键盘钩子(热键来自 config.switcherHotkey,默认 Ctrl+Tab)。</summary>
    private static void SetupSwitcherHook()
    {
        KeyboardHook.Configure(Cfg!.SwitcherHotkey);
        KeyboardHook.SwitcherPressed -= OnSwitcherPressed;
        KeyboardHook.SwitcherPressed += OnSwitcherPressed;
        KeyboardHook.Enabled = true;
        if (!KeyboardHook.IsInstalled && !KeyboardHook.Install()) Diag("KeyboardHook: install failed");
    }

    private static DispatcherTimer? _hookKeeper;

    /// <summary>
    /// 定期重装钩子,夺回「最后安装者优先」的最上层位置。
    /// 输入法会在切换前台时重新挂钩;不重装的话表现为「用几次就失灵」。
    /// 真正会让钩子被系统摘掉的是回调超时(见 KeyboardHook 注释),所以回调里已经不再做重活。
    /// </summary>
    private static void StartHookKeeper()
    {
        if (_hookKeeper != null) return;
        _hookKeeper = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hookKeeper.Tick += (_, _) =>
        {
            if (!Cfg!.SwitcherEnabled) return;
            KeyboardHook.Reinstall();
        };
        _hookKeeper.Start();
    }

    private static void OnSwitcherPressed(bool backwards)
    {
        try { AppSwitcherWindow.HandleHotkey(backwards); }
        catch (Exception ex) { LogError(ex); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cfg?.Save();
        if (_hotkeyOn && _spotHwnd != IntPtr.Zero) Native.UnregisterHotKey(_spotHwnd, HotkeyId);
        try { KeyboardHook.Uninstall(); } catch { /* 忽略 */ }
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        try { _mutex?.ReleaseMutex(); } catch { /* 非拥有线程 */ }
        _mutex?.Dispose();
        base.OnExit(e);
    }

    // ---------------- 全局热键 ----------------

    private static void RegisterHotkey()
    {
        if (_hotkeyOn && _spotHwnd != IntPtr.Zero) Native.UnregisterHotKey(_spotHwnd, HotkeyId);
        _hotkeyOn = false;
        if (_spotHwnd == IntPtr.Zero || !Cfg!.SpotlightEnabled) return;

        var (mods, vk, ok) = HotkeyHelper.Parse(Cfg.Hotkey);
        if (!ok) { Diag($"Spotlight hotkey 无法解析: {Cfg.Hotkey}"); return; }
        _hotkeyOn = Native.RegisterHotKey(_spotHwnd, HotkeyId, mods, vk);
        // 注册失败通常是别的程序占了同一个组合键 —— 记下来,不然用户只会觉得「按了没反应」
        if (!_hotkeyOn) Diag($"Spotlight hotkey 注册失败(可能被占用): {Cfg.Hotkey}");
    }

    /// <summary>
    /// 前台调度热键(默认 Ctrl+Tab,前进)与反方向(加 Shift)。
    /// 改走 KeyboardHook(低级键盘钩子)—— RegisterHotKey 会被输入法的同级钩子抢走。
    /// 热键字符串来自 config.switcherHotkey,改键后这里会同步生效。
    /// </summary>
    private static void RegisterSwitcherHotkeys()
    {
        if (!Cfg!.SwitcherEnabled)
        {
            KeyboardHook.Enabled = false;
            return;
        }
        SetupSwitcherHook();
        if (!KeyboardHook.IsInstalled) Diag("SwitcherHotkeys: hook installed=false");
    }

    /// <summary>少量诊断日志(只记启动期/失败,不记录每次按键)。</summary>
    private static void Diag(string msg)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppConfig.Dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppConfig.Dir, "switcher.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\n");
        }
        catch { }
    }

    /// <summary>设置修改后重新应用(热键/主题/状态栏)。</summary>
    public static void ApplyConfig()
    {
        AppTheme.SetMode(Cfg!.Theme);
        RegisterHotkey();
        RegisterSwitcherHotkeys();
        RefreshGlass();

        if (Cfg.StatusBarEnabled && _statusBar == null) { _statusBar = new StatusBarWindow(); }
        else if (!Cfg.StatusBarEnabled && _statusBar != null) { _statusBar.Close(); _statusBar = null; _controlCenter?.SlideIn(); }
    }

    // ---------------- 控制中心 ----------------

    /// <summary>控制中心是否展开(状态栏据此常显,避免鼠标下移时状态栏被收回)。</summary>
    public static bool IsControlCenterOpen { get; private set; }

    public static void SetControlCenterOpen(bool open)
    {
        IsControlCenterOpen = open;
        // 打开面板时确保状态栏在场:macOS 上控制中心不会把菜单栏顶掉
        if (open) _statusBar?.RevealFor("控制中心");
        else _statusBar?.ReleaseReveal("控制中心");
    }

    public static void ToggleControlCenter()
    {
        if (_controlCenter == null)
        {
            _controlCenter = new ControlCenterWindow();
            _controlCenter.Closed += (_, _) => { _controlCenter = null; SetControlCenterOpen(false); };
        }
        _controlCenter.Show();
        _controlCenter.Toggle();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyId) { _spotlight?.Toggle(); handled = true; }
            else if (id == HotkeySwitcher) { AppSwitcherWindow.HandleHotkey(false); handled = true; }
            else if (id == HotkeySwitcherBack) { AppSwitcherWindow.HandleHotkey(true); handled = true; }
        }
        return IntPtr.Zero;
    }

    // ---------------- 启动应用 ----------------

    public static void LaunchOrActivate(AppItem app)
    {
        try
        {
            string exe = System.IO.Path.GetFileNameWithoutExtension(
                app.TargetPath.Length > 0 ? app.TargetPath : app.LaunchPath);

            if (RunningApps.Activate(exe)) return;
            ProcessStart(app.LaunchPath);
        }
        catch (Exception ex) { LogError(ex); }
    }

    public static void ShellOpen(string pathOrUrl)
    {
        try { ProcessStart(pathOrUrl); }
        catch (Exception ex) { LogError(ex); }
    }

    private static void ProcessStart(string path)
        => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });

    // ---------------- 托盘 ----------------

    private void InitTray()
    {
        _tray = new WinForms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "MacUI — Spotlight 搜索 (" + HotkeyHelper.Normalize(Cfg!.Hotkey) + ")",
            Visible = true,
        };
        var menu = new WinForms.ContextMenuStrip();

        var settingsItem = new WinForms.ToolStripMenuItem("设置…");
        settingsItem.Click += (_, _) => ShowSettings();
        menu.Items.Add(settingsItem);

        menu.Items.Add(TrayCheck("顶部状态栏(触顶呼出)", Cfg.StatusBarEnabled, () =>
        {
            Cfg!.StatusBarEnabled = !Cfg.StatusBarEnabled;
            ApplyConfig();
            Cfg.Save();
        }));

        menu.Items.Add(TrayCheck("前台调度 (Ctrl+Tab)", Cfg.SwitcherEnabled, () =>
        {
            Cfg!.SwitcherEnabled = !Cfg.SwitcherEnabled;
            RegisterSwitcherHotkeys();
            Cfg.Save();
        }));

        menu.Items.Add(TrayCheck("开机自启动", Cfg.StartWithWindows, () =>
        {
            Cfg!.StartWithWindows = !Cfg.StartWithWindows;
            SetAutostart(Cfg.StartWithWindows);
            Cfg.Save();
        }));

        menu.Items.Add(new WinForms.ToolStripSeparator());
        var exitItem = new WinForms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Shutdown();
        menu.Items.Add(exitItem);

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowSettings();
    }

    /// <summary>托盘图标:优先用打包进程序的 app.ico,失败回退系统图标。</summary>
    private static System.Drawing.Icon LoadAppIcon()
    {
        try
        {
            var res = GetResourceStream(new Uri("pack://application:,,,/app.ico"));
            if (res?.Stream != null)
                return new System.Drawing.Icon(res.Stream);
        }
        catch { /* 忽略 */ }
        return System.Drawing.SystemIcons.Application;
    }

    private static WinForms.ToolStripMenuItem TrayCheck(string text, bool @checked, Action onClick)
    {
        var item = new WinForms.ToolStripMenuItem(text) { CheckOnClick = true, Checked = @checked };
        item.Click += (_, _) => onClick();
        return item;
    }

    public static void SetAutostart(bool on)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            if (on) key.SetValue("MacUI", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("MacUI", false);
        }
        catch (Exception ex) { LogError(ex); }
    }

    // ---------------- 其他 ----------------

    public static void ShowSettings()
    {
        if (_settings != null) { _settings.Activate(); return; }
        _settings = new SettingsWindow();
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    /// <summary>主题切换后重涂全部玻璃面板(Spotlight / 状态栏 / 控制中心)。</summary>
    public static void RefreshGlass()
    {
        if (_spotlight != null)
        {
            try
            {
                var h = new WindowInteropHelper(_spotlight).Handle;
                if (h != IntPtr.Zero) Native.EnableAcrylic(h, AppTheme.GlassTint(AppTheme.IsDark, 0.85));
            }
            catch { /* 忽略 */ }
        }

        try { _statusBar?.RepaintGlass(); } catch { /* 忽略 */ }
        try { _controlCenter?.RepaintGlass(); } catch { /* 忽略 */ }
    }

    public static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.AppendAllText(Path.Combine(AppConfig.Dir, "error.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}\r\n\r\n");
        }
        catch { /* 忽略 */ }
    }
}
