using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MacUI.Core;

/// <summary>
/// 低级键盘钩子(WH_KEYBOARD_LL),用来抢在输入法等软件之前拿到切换热键。
///
/// 为什么需要它:豆包/搜狗等输入法会装 WH_KEYBOARD_LL 钩子并吞掉组合键,
/// 而 RegisterHotKey 的优先级低于低级钩子 —— 热键注册明明成功却收不到 WM_HOTKEY。
/// 系统按「最后安装的钩子最先调用」的顺序派发,本程序启动后安装自己的钩子,
/// 就能稳定拿到按键。
///
/// 关键纪律:回调里只做「认键 + 记账」,真正的开窗口/枚举进程一律异步派发。
/// 系统对低级钩子有超时限制(LowLevelHooksTimeout,默认约 300ms),一旦超时
/// 会静默把钩子摘掉 —— 表现为「用几次就失灵」。在回调里开窗口 + 抽图标正好会踩线。
/// </summary>
public static class KeyboardHook
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;

    private const int VK_TAB = 0x09;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;      // Alt
    private const int VK_LWIN = 0x5B;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static IntPtr _hook;
    private static HookProc? _proc;      // 必须持有委托,否则会被 GC 回收导致崩溃
    private static Dispatcher? _dispatcher;

    /// <summary>切换热键触发。参数 true 表示反向(多加 Shift)。</summary>
    public static event Action<bool>? SwitcherPressed;

    /// <summary>是否启用拦截(与配置项 switcherEnabled 同步)。</summary>
    public static bool Enabled { get; set; }

    public static bool IsInstalled => _hook != IntPtr.Zero;

    // ---- 可配置热键(来自 config.switcherHotkey,默认 Ctrl+Tab)----
    private static uint _mods = Native.MOD_CONTROL;
    private static int _vk = VK_TAB;

    /// <summary>「按住不放」的主修饰键:松开它即提交切换。默认 Ctrl。</summary>
    public static int HoldVk { get; private set; } = VK_CONTROL;

    /// <summary>解析配置里的热键字符串(如 "Ctrl+Tab" / "Alt+Tab"),无效时回落到 Ctrl+Tab。</summary>
    public static void Configure(string hotkey)
    {
        var (mods, vk, ok) = HotkeyHelper.Parse(hotkey);
        if (!ok || vk == 0 || (mods & ~Native.MOD_NOREPEAT) == 0)
        {
            _mods = Native.MOD_CONTROL;
            _vk = VK_TAB;
        }
        else
        {
            _mods = mods & ~Native.MOD_NOREPEAT;
            _vk = (int)vk;
        }
        HoldVk = PrimaryModifierVk(_mods);
    }

    private static int PrimaryModifierVk(uint mods)
    {
        if ((mods & Native.MOD_CONTROL) != 0) return VK_CONTROL;
        if ((mods & Native.MOD_ALT) != 0) return VK_MENU;
        if ((mods & Native.MOD_SHIFT) != 0) return VK_SHIFT;
        if ((mods & Native.MOD_WIN) != 0) return VK_LWIN;
        return VK_CONTROL;
    }

    /// <summary>安装钩子。重复调用无副作用。</summary>
    public static bool Install()
    {
        if (_hook != IntPtr.Zero) return true;
        _dispatcher ??= Dispatcher.CurrentDispatcher;
        _proc = HookCallback;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) _proc = null;
        return _hook != IntPtr.Zero;
    }

    /// <summary>
    /// 重装钩子以夺回最上层优先级。
    /// WH_KEYBOARD_LL 是「后安装者先被调用」:输入法(豆包/搜狗)在自己的窗口激活时
    /// 会重新挂钩,把我们的钩子压到后面 —— 表现为「刚开始能用,切到输入法窗口后就失效」。
    /// 定期重装可稳定拿到按键(与 AutoHotkey 等工具的处理方式一致)。
    /// </summary>
    public static bool Reinstall()
    {
        UninstallKeepHandlers();
        return Install();
    }

    /// <summary>只卸钩子,保留事件订阅(供 Reinstall 使用)。</summary>
    private static void UninstallKeepHandlers()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _proc = null;
    }

    public static void Uninstall()
    {
        UninstallKeepHandlers();
        SwitcherPressed = null;
    }

    private static bool ModsDown()
    {
        if ((_mods & Native.MOD_CONTROL) != 0 && !IsDown(VK_CONTROL)) return false;
        if ((_mods & Native.MOD_ALT) != 0 && !IsDown(VK_MENU)) return false;
        if ((_mods & Native.MOD_SHIFT) != 0 && !IsDown(VK_SHIFT)) return false;
        if ((_mods & Native.MOD_WIN) != 0 && !IsDown(VK_LWIN) && !IsDown(0x5C)) return false;
        return true;
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && Enabled)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (info.vkCode == (uint)_vk && ModsDown())
                {
                    bool reverse = IsDown(VK_SHIFT);

                    // 只记账,立刻返回:在钩子里开窗口/枚举进程会超时被系统摘钩
                    var d = _dispatcher;
                    if (d != null && !d.HasShutdownStarted)
                        d.InvokeAsync(() =>
                        {
                            try { SwitcherPressed?.Invoke(reverse); }
                            catch (Exception ex) { App.LogError(ex); }
                        }, DispatcherPriority.Input);

                    // 吞掉这次按键:不让浏览器/编辑器等前台应用也切标签
                    return new IntPtr(1);
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
