using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacUI.Core;

/// <summary>
/// 窗口图标与占位色块(状态栏图标行 / Ctrl+Tab 切换器共用)。
///
/// 两件事必须同时做对:
/// 1. 句柄所有权 —— WM_GETICON / GetClassLongPtr 拿到的是窗口或类自己持有的 HICON,不能销毁;
///    SHGetFileInfo 拿到的是新分配的,用完必须 DestroyIcon,否则每取一次泄漏一个 GDI 句柄。
/// 2. 缓存 —— 菜单条露出来时每 2 秒重摆一次图标,不缓存就会反复 OpenProcess + 查 shell,
///    既慢又耗句柄(应用越久越容易「图标变白」)。
/// </summary>
public static class AppIcons
{
    private const int MaxCache = 256;

    // 窗口句柄会被系统回收复用,键里带上 PID 才不会把 A 应用的图标挂到 B 应用上;
    // null 也缓存:对「确实没有图标」的应用不再反复查 shell。
    private static readonly Dictionary<(IntPtr Hwnd, uint Pid), ImageSource?> Cache = new();

    /// <summary>取窗口图标(已 Freeze,可复用);取不到返回 null。</summary>
    public static ImageSource? GetForWindow(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        var key = (hwnd, pid);

        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
        }

        var bmp = Load(hwnd);

        lock (Cache)
        {
            if (Cache.Count >= MaxCache) Cache.Clear();
            Cache[key] = bmp;
        }
        return bmp;
    }

    private static ImageSource? Load(IntPtr hwnd)
    {
        IntPtr hIcon = Native.GetWindowIcon(hwnd, out bool owned);
        if (hIcon == IntPtr.Zero) return null;
        try
        {
            var bmp = Imaging.CreateBitmapSourceFromHIcon(
                hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
        finally
        {
            // 只销毁「我们自己借来的」句柄;窗口/类自有的句柄销毁会导致系统图标崩掉
            if (owned) Native.DestroyIcon(hIcon);
        }
    }

    /// <summary>图标;取不到则给「首字母 + 稳定色块」占位,绝不返回空白方块。</summary>
    public static FrameworkElement MakeVisual(
        IntPtr hwnd, RunningApp app, double size, double radius, double fontSize)
    {
        var img = GetForWindow(hwnd);
        if (img != null)
        {
            return new Image
            {
                Width = size,
                Height = size,
                Source = img,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
        }
        return MakePlaceholder(KeyOf(app), size, radius, fontSize);
    }

    private static string KeyOf(RunningApp app)
    {
        if (!string.IsNullOrEmpty(app.Process)) return app.Process;
        if (!string.IsNullOrEmpty(app.Title)) return app.Title;
        return "?";
    }

    /// <summary>占位块:同一个应用每次颜色一致(用键做稳定散列)。</summary>
    private static FrameworkElement MakePlaceholder(string key, double size, double radius, double fontSize)
    {
        int hash = 0;
        foreach (char c in key) hash = (hash * 31 + c) & 0x7FFFFFFF;
        var color = HslToRgb((hash % 360) / 360.0, 0.55, 0.55);

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(radius),
            Background = new SolidColorBrush(color),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = key.Substring(0, 1).ToUpperInvariant(),
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        if (s <= 0) { byte v = (byte)(l * 255); return Color.FromRgb(v, v, v); }
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        return Color.FromRgb(
            (byte)(HueToRgb(p, q, h + 1.0 / 3) * 255),
            (byte)(HueToRgb(p, q, h) * 255),
            (byte)(HueToRgb(p, q, h - 1.0 / 3) * 255));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }
}
