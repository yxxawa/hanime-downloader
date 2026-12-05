using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// 统一的自绘纤薄标题栏框架：替换系统默认过宽标题栏，同时通过 DWM 保留
/// Windows 11 原生圆角、柔和阴影、边缘缩放与贴靠，并自动处理最大化 7px 溢出边距。
/// </summary>
public static class CustomWindowChrome
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private static readonly Geometry MinimizeGeometry = Geometry.Parse("M 0 5 L 9.5 5");
    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M 1 1 L 8.5 1 L 8.5 8.5 L 1 8.5 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M 1 3 L 6.8 3 L 6.8 8.8 L 1 8.8 Z M 2.8 3 L 2.8 1.2 L 8.6 1.2 L 8.6 7 L 6.8 7");
    private static readonly Geometry CloseGeometry = Geometry.Parse("M 1.5 1.5 L 8.5 8.5 M 8.5 1.5 L 1.5 8.5");

    public static void Attach(
        Window window,
        FrameworkElement rootContainer,
        double captionHeight = 32,
        Button? minimizeButton = null,
        Button? maximizeButton = null,
        Button? closeButton = null,
        Path? maximizeGlyph = null)
    {
        var canResize = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = captionHeight,
            ResizeBorderThickness = canResize ? new Thickness(6) : new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        window.SourceInitialized += (_, _) => EnableNativeFrameShadow(window);

        if (minimizeButton is not null)
        {
            minimizeButton.Click += (_, _) => SystemCommands.MinimizeWindow(window);
        }

        if (maximizeButton is not null)
        {
            maximizeButton.Click += (_, _) =>
            {
                if (window.WindowState == WindowState.Maximized)
                {
                    SystemCommands.RestoreWindow(window);
                }
                else
                {
                    SystemCommands.MaximizeWindow(window);
                }
            };
        }

        if (closeButton is not null)
        {
            closeButton.Click += (_, _) => SystemCommands.CloseWindow(window);
        }

        void SyncWindowState()
        {
            var isMaximizedChrome = window.WindowState == WindowState.Maximized && window.WindowStyle != WindowStyle.None;
            rootContainer.Margin = isMaximizedChrome ? new Thickness(7) : new Thickness(0);
            if (maximizeGlyph is not null)
            {
                maximizeGlyph.Data = window.WindowState == WindowState.Maximized ? RestoreGeometry : MaximizeGeometry;
            }
            if (maximizeButton is not null)
            {
                maximizeButton.ToolTip = window.WindowState == WindowState.Maximized ? "还原" : "最大化";
            }
        }

        window.StateChanged += (_, _) => SyncWindowState();
        window.Loaded += (_, _) => SyncWindowState();
        SyncWindowState();
    }

    /// <summary>
    /// 为代码动态创建的弹窗包装统一的 32px 纤薄自定义标题栏（左侧图标与标题，右侧紧凑窗口控制键）。
    /// </summary>
    public static void WrapWithSlimTitleBar(
        Window window,
        UIElement body,
        string titleText,
        bool darkChrome = false,
        bool showMinMax = false)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerBg = darkChrome
            ? new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x16))
            : AppTheme.GetBrush("ThemeSidebarBackgroundBrush");
        var headerBorder = darkChrome
            ? new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF))
            : AppTheme.GetBrush("ThemeBorderSubtleBrush");
        var titleBrush = darkChrome
            ? new SolidColorBrush(Color.FromRgb(0xE5, 0xE5, 0xEA))
            : AppTheme.GetBrush("ThemeTextSecondaryBrush");

        var titleBar = new Border
        {
            Height = 32,
            Background = headerBg,
            BorderBrush = headerBorder,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0, 6, 0)
        };

        var dock = new DockPanel { LastChildFill = true };

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        DockPanel.SetDock(controls, Dock.Right);

        Button? minBtn = null;
        Button? maxBtn = null;
        Path? maxGlyph = null;
        if (showMinMax)
        {
            minBtn = CreateCaptionButton("最小化", MinimizeGeometry, isClose: false, darkChrome);
            maxGlyph = CreateGlyphPath(MaximizeGeometry);
            maxBtn = CreateCaptionButton("最大化", maxGlyph, isClose: false, darkChrome);
            maxBtn.Margin = new Thickness(2, 0, 0, 0);
            controls.Children.Add(minBtn);
            controls.Children.Add(maxBtn);
        }

        var closeBtn = CreateCaptionButton("关闭", CloseGeometry, isClose: true, darkChrome);
        closeBtn.Margin = showMinMax ? new Thickness(2, 0, 0, 0) : new Thickness(0);
        controls.Children.Add(closeBtn);
        dock.Children.Add(controls);

        var leftPanel = new DockPanel { VerticalAlignment = VerticalAlignment.Center, LastChildFill = true };
        if (Application.Current?.TryFindResource("AppIconImage") is ImageSource appIcon)
        {
            var icon = new Image
            {
                Source = appIcon,
                Width = 14,
                Height = 14,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(icon, Dock.Left);
            leftPanel.Children.Add(icon);
        }

        leftPanel.Children.Add(new TextBlock
        {
            Text = titleText,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = titleBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        dock.Children.Add(leftPanel);
        titleBar.Child = dock;

        Grid.SetRow(titleBar, 0);
        Grid.SetRow(body, 1);
        root.Children.Add(titleBar);
        root.Children.Add(body);

        window.Content = root;
        Attach(window, root, captionHeight: 32, minBtn, maxBtn, closeBtn, maxGlyph);
    }

    private static Button CreateCaptionButton(string toolTip, Geometry geometry, bool isClose, bool darkChrome)
    {
        return CreateCaptionButton(toolTip, CreateGlyphPath(geometry), isClose, darkChrome);
    }

    private static Button CreateCaptionButton(string toolTip, Path glyph, bool isClose, bool darkChrome)
    {
        var styleKey = isClose ? "WindowCaptionCloseButtonStyle" : "WindowCaptionButtonStyle";
        var button = new Button
        {
            ToolTip = toolTip,
            Content = glyph
        };
        if (Application.Current?.TryFindResource(styleKey) is Style style)
        {
            button.Style = style;
        }
        if (darkChrome)
        {
            button.Foreground = new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2));
        }

        return button;
    }

    private static Path CreateGlyphPath(Geometry geometry)
    {
        var path = new Path
        {
            Data = geometry,
            Width = 9.5,
            Height = 9.5,
            StrokeThickness = 1.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        path.SetBinding(Shape.StrokeProperty, new Binding("Foreground")
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });
        return path;
    }

    /// <summary>在 WindowStyle 切换（如播放器退出全屏）后重新应用 Win11 圆角与原生投影。</summary>
    public static void ReapplyNativeFrame(Window window) => EnableNativeFrameShadow(window);

    private static void EnableNativeFrameShadow(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var corner = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

            // 仅向底部延伸 1px DWM 框架：既激活 Windows 11 原生柔和投影与细边框，
            // 又避免在顶部自定义标题栏边缘出现 1px 亮线。
            var margins = new Margins { Left = 0, Right = 0, Top = 0, Bottom = 1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch
        {
            // 非 DWM 环境忽略即可。
        }
    }
}
