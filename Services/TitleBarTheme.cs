using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// 系统标题栏主题同步：通过 DWM API 将非客户区（标题栏）与当前浅色/深色主题背景无缝融合。
/// </summary>
public static class TitleBarTheme
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DwmwaUseImmersiveDarkMode = 20;       // Windows 11 / 10 20H1+
    private const int DwmwaUseImmersiveDarkModeLegacy = 19; // 旧版 Windows 10
    private const int DwmwaWindowCornerPreference = 33;     // Windows 11 圆角
    private const int DwmwaCaptionColor = 35;               // Windows 11 Build 22000+
    private const int DwmwaTextColor = 36;                  // Windows 11 Build 22000+
    private const int DwmwcpRound = 2;

    private static bool _currentIsDark;

    /// <summary>切换标题栏主题并应用到当前所有窗口；之后新建的窗口由类级事件自动应用。</summary>
    public static void SetDark(bool isDark)
    {
        _currentIsDark = isDark;
        if (Application.Current is null)
        {
            return;
        }

        foreach (Window window in Application.Current.Windows)
        {
            ApplyTo(window);
        }
    }

    /// <summary>为所有窗口（含动态创建的）注册 Loaded 时自动应用主题（Loaded 时 hwnd 已就绪）。</summary>
    public static void RegisterWindowAutoApply()
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => ApplyTo((Window)sender)));
    }

    private static void ApplyTo(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            // 播放器/封面预览等显式黑色背景窗口始终使用深色标题栏，避免在浅色模式下突兀泛白。
            var windowColor = (window.Background as SolidColorBrush)?.Color;
            var useDark = _currentIsDark || (windowColor is { } c && IsDarkColor(c));

            var enabled = useDark ? 1 : 0;
            if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
            }

            // Windows 11 上将标题栏底色同步为窗口画布色，呈现无割裂的 macOS 式一体感。
            var captionColor = windowColor ?? (useDark ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Color.FromRgb(0xF5, 0xF5, 0xF7));
            var captionColorRef = ToColorRef(captionColor);
            DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref captionColorRef, sizeof(int));

            var textColor = useDark ? Color.FromRgb(0xF5, 0xF5, 0xF7) : Color.FromRgb(0x1D, 0x1D, 0x1F);
            var textColorRef = ToColorRef(textColor);
            DwmSetWindowAttribute(handle, DwmwaTextColor, ref textColorRef, sizeof(int));

            var corner = DwmwcpRound;
            DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));
        }
        catch
        {
            // 标题栏美化失败不影响功能。
        }
    }

    private static bool IsDarkColor(Color color)
    {
        var luminance = (0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B);
        return luminance < 96;
    }

    private static int ToColorRef(Color color)
    {
        return color.R | (color.G << 8) | (color.B << 16);
    }
}
