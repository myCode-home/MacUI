using System;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MacUI.Core;

namespace MacUI.Windows;

/// <summary>
/// 顶部状态栏(macOS 菜单栏风格,触顶呼出式):
/// 平时完全隐藏;鼠标顶到屏幕上缘时从顶部滑出(全宽毛玻璃),
/// 显示输入法 / 运行中应用图标 / 网络 / 音量 / 电量 / 时间;鼠标离开 2 秒自动收回。
/// </summary>
public partial class StatusBarWindow : Window
{
    private static readonly CultureInfo Zh = new("zh-CN");
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _slowTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _appsTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private double _dpi = 1.0;
    private bool _shown;
    private DateTime? _retractSince;

    public StatusBarWindow()
    {
        InitializeComponent();
        Top = -Height - 8;   // 藏在屏幕上方
        _clockTimer.Tick += (_, _) => { UpdateClock(); UpdateIme(); UpdateVolume(); };
        _slowTimer.Tick += (_, _) => { UpdateBattery(); UpdateNetwork(); };
        _appsTimer.Tick += (_, _) => RefreshAppsRow();
        _pollTimer.Tick += (_, _) => PollCursor();
        // 窗口常驻隐藏(不 Show),轮询必须在构造时就启动
        _clockTimer.Start();
        _slowTimer.Start();
        _appsTimer.Start();
        _pollTimer.Start();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _dpi = (HwndSource.FromHwnd(hwnd)?.CompositionTarget?.TransformToDevice.M11) ?? 1.0;
        // 纯模糊 + XAML 半透明底色:浅色模式下真正透出壁纸(与控制中心一致)
        Native.EnablePlainBlur(hwnd);
        Native.DarkTitle(hwnd, AppTheme.IsDark);
        Native.MakeNoActivate(hwnd);

        ApplyMonitorGeometry();

        UpdateClock();
        UpdateBattery();
        UpdateNetwork();
        UpdateIme();
        UpdateVolume();
        RefreshAppsRow();
    }

    /// <summary>
    /// 把状态栏贴到「鼠标所在显示器」的顶边并铺满该屏宽度。
    /// 多屏时不能再用 SystemParameters.PrimaryScreenWidth —— 副屏可能更宽、位置更靠左/上;
    /// 缩放比也用该屏自己的,否则在 150% 副屏上会整体算小。
    /// </summary>
    private void ApplyMonitorGeometry()
    {
        if (!Native.GetCursorMonitor(out var mon, out _, out double scale))
        {
            // 拿不到显示器信息时退回主屏
            Width = SystemParameters.PrimaryScreenWidth;
            Left = 0;
            Top = -Height - 8;
            return;
        }

        if (scale <= 0) scale = _dpi > 0 ? _dpi : 1.0;
        _monLeft = mon.Left / scale;
        _monTop = mon.Top / scale;
        Width = (mon.Right - mon.Left) / scale;
        Left = _monLeft;
        // 收起时藏到该屏上缘之外(不能写死 -Height,副屏 top 可能不为 0)
        Top = _monTop - Height - 8;
    }

    private double _monLeft;
    private double _monTop;

    /// <summary>主题切换后重涂玻璃。</summary>
    public void RepaintGlass()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.EnablePlainBlur(hwnd);
        Native.DarkTitle(hwnd, AppTheme.IsDark);
    }

    /// <summary>某个模块要求状态栏保持显示(如控制中心展开时)。</summary>
    public void RevealFor(string reason)
    {
        _revealReasons.Add(reason);
        if (!_shown) SlideDown();
        else _retractSince = null;
    }

    public void ReleaseReveal(string reason)
    {
        _revealReasons.Remove(reason);
    }

    private readonly System.Collections.Generic.HashSet<string> _revealReasons = new();

    // ---------------- 触顶呼出 / 离开收回 ----------------

    private void PollCursor()
    {
        if (!Native.GetCursorPos(out var p)) return;

        // 鼠标所在显示器的顶边与缩放比(副屏 top 可能不是 0,缩放也可能不是 100%)
        Native.GetMonitorForPoint(p.X, p.Y, out var mon, out _, out double scale);
        if (scale <= 0) scale = _dpi > 0 ? _dpi : 1.0;

        double cy = p.Y / scale, cx = p.X / scale;
        double monTop = mon.Top / scale;
        double monLeft = mon.Left / scale;
        double monWidth = (mon.Right - mon.Left) / scale;

        // 右上角 10% 屏宽是窗口关闭/最小化/最大化按钮的区域:
        // 仅在「隐藏状态」下阻止呼出(防止贴过去盖住按钮);
        // 已展开时鼠标只要还悬停在状态栏上,面板就一直保持显示
        double excludeFrom = monLeft + monWidth * 0.90;

        if (!_shown)
        {
            // 鼠标顶到「当前屏」最上缘 → 滑出(先按当前屏重定位,再淡入)
            if (cy <= monTop + 4 && cx < excludeFrom)
            {
                ApplyMonitorGeometry();
                SlideDown();
            }
            return;
        }

        // 控制中心展开期间状态栏常显:鼠标从状态栏下移到面板时不能把状态栏收走
        if (App.IsControlCenterOpen || _revealReasons.Count > 0) { _retractSince = null; return; }

        bool inside = cy >= Top - 6 && cy <= Top + Height + 24;   // 全宽,只看纵向
        if (inside) { _retractSince = null; return; }
        _retractSince ??= DateTime.UtcNow;
        int delay = App.Cfg?.StatusBarAutoHideDelay ?? 300;
        if ((DateTime.UtcNow - _retractSince.Value).TotalMilliseconds > delay) SlideUp();
    }

    private void SlideDown()
    {
        _shown = true;
        _retractSince = null;
        Show();
        Visibility = Visibility.Visible;
        Topmost = true;
        // 滑出瞬间强制刷新一轮(隐藏期间所有刷新都是暂停的)
        UpdateClock();
        UpdateBattery();
        UpdateNetwork();
        UpdateIme();
        UpdateVolume();
        RefreshAppsRow();
        var anim = new System.Windows.Media.Animation.DoubleAnimation(_monTop, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
        };
        BeginAnimation(TopProperty, anim);
    }

    private void SlideUp()
    {
        _shown = false;
        var anim = new System.Windows.Media.Animation.DoubleAnimation(_monTop - Height - 8, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn },
        };
        anim.Completed += (_, _) => { if (!_shown) Hide(); };
        BeginAnimation(TopProperty, anim);
    }

    // ---------------- 内容刷新 ----------------

    private void UpdateClock()
    {
        if (!_shown) return;   // 隐藏期间暂停刷新(AttachThreadInput 等会干扰前台应用焦点)
        var now = DateTime.Now;
        TimeText.Text = $"{now:M月d日} {now.ToString("ddd", Zh)}  {now:HH:mm}";
    }

    private void UpdateBattery()
    {
        if (!_shown) return;
        var b = SystemStats.GetBattery();
        if (!b.HasBattery) { BatteryText.Text = "AC"; BatteryIcon.Text = "\uE856"; return; }
        if (b.Percent < 0) { BatteryText.Text = "?"; BatteryIcon.Text = "\uE850"; return; }
        BatteryText.Text = $"{b.Percent}%{(b.AcOnline ? " ⚡" : "")}";
        BatteryIcon.Text = ((char)(0xE850 + Math.Min(b.Percent / 10, 10))).ToString();
    }

    private void UpdateNetwork()
    {
        if (!_shown) return;
        bool online = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
        NetIcon.Text = online ? "\uE701" : "\uE839";
        NetIcon.Foreground = online
            ? (Brush)FindResource("PrimaryTextBrush")
            : (Brush)FindResource("DangerBrush");
    }

    private void UpdateIme()
    {
        if (!_shown) return;   // AttachThreadInput 会干扰前台输入队列,只在滑出时调用
        ImeText.Text = Native.GetForegroundIme();
    }

    private void UpdateVolume()
    {
        if (!_shown) return;
        VolumeIcon.Text = "\uE767";
        int vol = Audio.GetVolumePercent();
        VolumeText.Text = vol >= 0 ? $"{vol}%" : "--";
    }

    private string _appsSignature = "";

    private void RefreshAppsRow()
    {
        if (!_shown) return;   // 隐藏期间不重建(避免无谓开销)

        var apps = RunningApps.GetRunningApps(includeMinimized: true);
        int count = Math.Min(apps.Count, 14);

        // 窗口集合和标题都没变就不重建可视树:每 2 秒清空重加 14 个控件毫无必要
        var sig = new System.Text.StringBuilder(160);
        for (int i = 0; i < count; i++)
            sig.Append(apps[i].Hwnd.ToInt64().ToString("X")).Append('#').Append(apps[i].Title).Append(';');
        string signature = sig.ToString();
        if (signature == _appsSignature && AppsRow.Children.Count == count) return;
        _appsSignature = signature;

        AppsRow.Children.Clear();
        for (int i = 0; i < count; i++)
        {
            var app = apps[i];
            // 图标由 AppIcons 统一取(带缓存、句柄用完即还),取不到给首字母色块
            var visual = AppIcons.MakeVisual(app.Hwnd, app, 22, 6, 11);
            visual.Margin = new Thickness(0, 0, 4, 0);
            visual.Cursor = Cursors.Hand;
            visual.ToolTip = app.Title.Length > 0 ? app.Title : app.Process;
            visual.MouseLeftButtonUp += (_, _) => ActivateApp(app);
            AppsRow.Children.Add(visual);
        }
    }

    private void ActivateApp(RunningApp app)
    {
        try
        {
            if (Native.IsIconic(app.Hwnd)) Native.ShowWindow(app.Hwnd, Native.SW_RESTORE);
            Native.SetForegroundWindow(app.Hwnd);
        }
        catch { /* 目标可能已退出 */ }
    }

    private void Gear_Click(object sender, RoutedEventArgs e)
        => App.ShowSettings();

    private void CcBtn_Click(object sender, RoutedEventArgs e)
        => App.ToggleControlCenter();
}
