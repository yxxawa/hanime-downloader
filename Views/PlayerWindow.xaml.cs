using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Microsoft.Web.WebView2.Core;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Hanime1Downloader.CSharp.Views;

public partial class PlayerWindow : Window
{
    private static readonly string WebViewUserDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Hanime1Downloader.CSharp",
        "WebView2",
        "player");
    private static readonly Lazy<string> HlsScript = new(LoadHlsScript);

    private readonly AppSettings _settings;
    private readonly Action? _onSettingsChanged;
    private readonly DispatcherTimer _positionSaveTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _isBrowserReady;
    private bool _webResourceHandlerAttached;
    private bool _webMessageHandlerAttached;
    private bool _isFullscreen;
    private bool _isClosed;
    private bool _hasValidPlaybackState;
    private double _lastKnownPosition;
    private double _lastKnownDuration;
    private double? _lastKnownVolume;
    private WindowStyle _preFullscreenStyle = WindowStyle.SingleBorderWindow;
    private WindowState _preFullscreenState = WindowState.Normal;
    private ResizeMode _preFullscreenResizeMode = ResizeMode.CanResize;
    private CancellationTokenSource? _copyFeedbackCts;
    private string _currentVideoUrl = string.Empty;
    private string _videoId = string.Empty;
    private string _referer = string.Empty;
    private Win32Rect _preFullscreenBounds;
    private bool _hasPreFullscreenBounds;

    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTop = IntPtr.Zero;
    private static readonly IntPtr HwndTopMost = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Win32Rect Monitor;
        public Win32Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Win32Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    public PlayerWindow(AppSettings settings, Action? onSettingsChanged = null)
    {
        _settings = settings;
        _onSettingsChanged = onSettingsChanged;
        InitializeComponent();
        CustomWindowChrome.Attach(this, RootLayout, captionHeight: 34, MinimizeButton, MaximizeButton, CloseButton, MaximizeGlyph);
        Browser.DefaultBackgroundColor = System.Drawing.Color.Black;
        _positionSaveTimer.Tick += (_, _) => _ = SavePlaybackPositionAsync();
        ShowActivated = true;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    public async Task OpenAsync(string title, string videoUrl, string type, string? videoId = null)
    {
        if (_isClosed)
        {
            return;
        }

        Title = string.IsNullOrWhiteSpace(title) ? "播放" : $"播放 - {title}";
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "正在加载播放器..." : title;
        var isHls = PlayerPageBuilder.IsHls(type, videoUrl);
        FormatBadgeText.Text = isHls ? "HLS" : "MP4";
        FormatBadge.Visibility = Visibility.Visible;
        _currentVideoUrl = videoUrl;
        _videoId = videoId ?? string.Empty;
        _hasValidPlaybackState = false;
        _lastKnownPosition = 0;
        _lastKnownDuration = 0;
        _lastKnownVolume = null;
        Show();
        Activate();
        Focus();

        if (!_isBrowserReady)
        {
            Directory.CreateDirectory(WebViewUserDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: WebViewUserDataFolder);
            if (_isClosed)
            {
                DisposeBrowserSafely();
                return;
            }

            await Browser.EnsureCoreWebView2Async(environment);
            if (_isClosed || Browser.CoreWebView2 is null)
            {
                DisposeBrowserSafely();
                return;
            }

            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            Browser.CoreWebView2.ContainsFullScreenElementChanged += OnContainsFullScreenElementChanged;
            Browser.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            Browser.CoreWebView2.WebResourceRequested += OnWebResourceRequested;
            _webResourceHandlerAttached = true;
            Browser.CoreWebView2.WebMessageReceived += OnPlayerWebMessageReceived;
            _webMessageHandlerAttached = true;
            _isBrowserReady = true;
            // hls.min.js 只在文档创建时注入一次：旧实现每次播放都把 543KB 脚本 JSON 转义后塞进 HTML 再 eval。
            await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(HlsScript.Value);
            if (_isClosed || Browser.CoreWebView2 is null)
            {
                DisposeBrowserSafely();
                return;
            }

            _referer = $"https://{SiteSessionContext.NormalizeHost(_settings.SiteHost)}/";
        }

        if (_isClosed || Browser.CoreWebView2 is null)
        {
            return;
        }

        double? restoredPosition = null;
        if (!string.IsNullOrWhiteSpace(_videoId) &&
            _settings.PlayerWindow.PlaybackPositions.TryGetValue(_videoId, out var savedPosition) &&
            savedPosition > 3)
        {
            restoredPosition = savedPosition;
        }

        var page = PlayerPageBuilder.Build(title, videoUrl, type, restoredPosition, _settings.PlayerWindow.Volume);
        Browser.NavigateToString(page);
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "播放" : title;
    }

    private void OnPlayerWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_isClosed)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) ||
                !string.Equals(typeProp.GetString(), "state", StringComparison.Ordinal))
            {
                return;
            }

            if (root.TryGetProperty("volume", out var volumeProp) && volumeProp.TryGetDouble(out var vol) && double.IsFinite(vol) && vol >= 0)
            {
                _lastKnownVolume = Math.Clamp(vol, 0d, 1d);
                _settings.PlayerWindow.Volume = _lastKnownVolume.Value;
            }

            var readyState = root.TryGetProperty("readyState", out var readyProp) && readyProp.TryGetInt32(out var rs) ? rs : 0;
            var seekApplied = !root.TryGetProperty("seekApplied", out var seekProp) || seekProp.GetBoolean();
            if (readyState < 1 || !seekApplied)
            {
                return;
            }

            var pos = root.TryGetProperty("position", out var posProp) && posProp.TryGetDouble(out var p) && double.IsFinite(p) ? p : 0d;
            var dur = root.TryGetProperty("duration", out var durProp) && durProp.TryGetDouble(out var d) && double.IsFinite(d) ? d : 0d;
            _lastKnownPosition = pos;
            _lastKnownDuration = dur;
            _hasValidPlaybackState = true;
            ApplyPlaybackPositionSnapshot(pos, dur, _lastKnownVolume);
        }
        catch
        {
            // 忽略异常消息，不影响播放。
        }
    }

    private void OnContainsFullScreenElementChanged(object? sender, object e)
    {
        if (_isClosed || Browser.CoreWebView2 is null)
        {
            return;
        }

        var enterFullscreen = Browser.CoreWebView2.ContainsFullScreenElement;
        if (enterFullscreen == _isFullscreen)
        {
            return;
        }

        _isFullscreen = enterFullscreen;
        if (enterFullscreen)
        {
            _preFullscreenStyle = WindowStyle;
            _preFullscreenState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            _preFullscreenResizeMode = ResizeMode;
            var hwnd = new WindowInteropHelper(this).Handle;
            _hasPreFullscreenBounds = hwnd != IntPtr.Zero && GetWindowRect(hwnd, out _preFullscreenBounds);
            HeaderBar.Visibility = Visibility.Collapsed;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            RootLayout.Margin = new Thickness(0);
            // 直接使用当前显示器的完整边界进入全屏，避免 WPF Maximized 受工作区/任务栏边界影响。
            WindowState = WindowState.Normal;
            if (!SetFullscreenBounds())
            {
                WindowState = WindowState.Maximized;
            }
        }
        else
        {
            WindowStyle = _preFullscreenStyle;
            ResizeMode = _preFullscreenResizeMode;
            RootLayout.Margin = _preFullscreenState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            HeaderBar.Visibility = Visibility.Visible;
            CustomWindowChrome.ReapplyNativeFrame(this);
            WindowState = WindowState.Normal;
            if (_preFullscreenState == WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
            else if (_hasPreFullscreenBounds)
            {
                RestoreWindowBounds(_preFullscreenBounds);
            }
            _hasPreFullscreenBounds = false;
        }
    }

    private bool SetFullscreenBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        var rect = info.Monitor;
        return SetWindowPos(hwnd, Topmost ? HwndTopMost : HwndTop,
            rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            SwpNoActivate | SwpFrameChanged | SwpShowWindow);
    }

    private void RestoreWindowBounds(Win32Rect rect)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        SetWindowPos(hwnd, Topmost ? HwndTopMost : HwndTop,
            rect.Left, rect.Top, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top),
            SwpNoActivate | SwpFrameChanged | SwpShowWindow);
    }

    private void PinButton_OnChanged(object sender, RoutedEventArgs e)
    {
        Topmost = PinButton.IsChecked == true;
        PinButtonLabel.Text = Topmost ? "已置顶" : "置顶";
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentVideoUrl) ||
            !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var requestedUri) ||
            (!string.Equals(requestedUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(requestedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(_referer))
            {
                e.Request.Headers.SetHeader("Referer", _referer);
            }
        }
        catch
        {
        }
    }

    private static string LoadHlsScript()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/hls.min.js", UriKind.Absolute));
            if (resource is null)
            {
                return string.Empty;
            }

            using var stream = resource.Stream;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var state = _settings.PlayerWindow;
        Width = double.IsFinite(state.Width) && state.Width > MinWidth ? state.Width : Width;
        Height = double.IsFinite(state.Height) && state.Height > MinHeight ? state.Height : Height;
        // 恢复位置前做屏幕边界校验：显示器变更后不在可见范围则保持居中。
        if (state.Left.HasValue && state.Top.HasValue && double.IsFinite(state.Left.Value) && double.IsFinite(state.Top.Value))
        {
            var virtualBounds = new Rect(
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight);
            if (virtualBounds.Contains(new Point(state.Left.Value + 50, state.Top.Value + 20)))
            {
                Left = state.Left.Value;
                Top = state.Top.Value;
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
        }

        // ShowInTaskbar="False" 下绝不恢复 Minimized，防止新打开的播放器直接隐身。
        WindowState = state.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        _positionSaveTimer.Start();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosed = true;
        _positionSaveTimer.Stop();
        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        _copyFeedbackCts = null;

        var state = _settings.PlayerWindow;
        var effectiveState = _isFullscreen ? _preFullscreenState : WindowState;
        // 不持久化 Minimized，避免无任务栏图标窗口下次启动直接隐藏。
        state.WindowState = effectiveState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;

        var width = effectiveState == WindowState.Normal && !_isFullscreen ? Width : RestoreBounds.Width;
        var height = effectiveState == WindowState.Normal && !_isFullscreen ? Height : RestoreBounds.Height;
        var left = effectiveState == WindowState.Normal && !_isFullscreen ? Left : RestoreBounds.Left;
        var top = effectiveState == WindowState.Normal && !_isFullscreen ? Top : RestoreBounds.Top;

        state.Width = double.IsFinite(width) && width > 0 ? width : 980;
        state.Height = double.IsFinite(height) && height > 0 ? height : 640;
        state.Left = double.IsFinite(left) ? left : null;
        state.Top = double.IsFinite(top) ? top : null;

        // 同步写入最新已知播放进度与音量（避免异步脚本与 StopPlayback/Dispose 竞争导致误清空进度）。
        if (_hasValidPlaybackState)
        {
            ApplyPlaybackPositionSnapshot(_lastKnownPosition, _lastKnownDuration, _lastKnownVolume);
        }
        else if (_lastKnownVolume.HasValue)
        {
            state.Volume = _lastKnownVolume.Value;
        }

        try
        {
            _onSettingsChanged?.Invoke();
        }
        catch
        {
        }

        StopPlayback();
    }

    /// <summary>兜底定时取回播放位置与音量（仅在视频元数据已就绪且续播跳转完成后写入，绝不因加载慢而误删断点）。</summary>
    private async Task SavePlaybackPositionAsync()
    {
        if (_isClosed || !_isBrowserReady || Browser.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var result = await Browser.CoreWebView2.ExecuteScriptAsync(
                "JSON.stringify((() => { const v = document.querySelector('video'); return { hasVideo: !!v, readyState: v ? v.readyState : 0, seekApplied: window.__hanimeSeekApplied !== false, position: v ? (v.currentTime || 0) : 0, duration: v ? (v.duration || 0) : 0, volume: v ? v.volume : null }; })())");
            if (_isClosed || string.IsNullOrWhiteSpace(result))
            {
                return;
            }

            var payload = result.Trim('"').Replace("\\\"", "\"");
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            double? vol = root.TryGetProperty("volume", out var volume) && volume.TryGetDouble(out var parsedVol) && double.IsFinite(parsedVol) && parsedVol >= 0
                ? Math.Clamp(parsedVol, 0d, 1d)
                : null;
            if (vol.HasValue)
            {
                _lastKnownVolume = vol.Value;
                _settings.PlayerWindow.Volume = vol.Value;
            }

            var hasVideo = root.TryGetProperty("hasVideo", out var hasProp) && hasProp.GetBoolean();
            var readyState = root.TryGetProperty("readyState", out var readyProp) && readyProp.TryGetInt32(out var rs) ? rs : 0;
            var seekApplied = !root.TryGetProperty("seekApplied", out var seekProp) || seekProp.GetBoolean();
            if (!hasVideo || readyState < 1 || !seekApplied)
            {
                return;
            }

            var seconds = root.TryGetProperty("position", out var position) && position.TryGetDouble(out var parsedPosition) && double.IsFinite(parsedPosition)
                ? parsedPosition
                : 0d;
            var duration = root.TryGetProperty("duration", out var durationElement) && durationElement.TryGetDouble(out var parsedDuration) && double.IsFinite(parsedDuration)
                ? parsedDuration
                : 0d;

            _lastKnownPosition = seconds;
            _lastKnownDuration = duration;
            _hasValidPlaybackState = true;
            ApplyPlaybackPositionSnapshot(seconds, duration, vol);
        }
        catch
        {
        }
    }

    private void ApplyPlaybackPositionSnapshot(double seconds, double duration, double? volume)
    {
        var state = _settings.PlayerWindow;
        if (!string.IsNullOrWhiteSpace(_videoId))
        {
            // 播到接近结尾视为已看完：移除记录，下次从头播放；只有 duration 有效或进度 > 3s 时才更新。
            if (seconds > 3 && (duration <= 0 || seconds < duration - 10))
            {
                state.PlaybackPositions[_videoId] = seconds;
                TrimPlaybackPositions(state);
            }
            else if (duration > 0 && seconds >= duration - 10)
            {
                state.PlaybackPositions.Remove(_videoId);
            }
        }

        if (volume is >= 0 and <= 1)
        {
            state.Volume = volume.Value;
        }
    }

    /// <summary>播放进度表只保留最近 500 条，避免无限增长。</summary>
    private static void TrimPlaybackPositions(PlayerWindowSettings state)
    {
        const int maxEntries = 500;
        while (state.PlaybackPositions.Count > maxEntries)
        {
            var oldest = state.PlaybackPositions.Keys.FirstOrDefault();
            if (oldest is null)
            {
                return;
            }

            state.PlaybackPositions.Remove(oldest);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        DisposeBrowserSafely();
    }

    private void DisposeBrowserSafely()
    {
        try
        {
            if (Browser.CoreWebView2 is not null)
            {
                Browser.CoreWebView2.ContainsFullScreenElementChanged -= OnContainsFullScreenElementChanged;
                if (_webResourceHandlerAttached)
                {
                    Browser.CoreWebView2.WebResourceRequested -= OnWebResourceRequested;
                    _webResourceHandlerAttached = false;
                }
                if (_webMessageHandlerAttached)
                {
                    Browser.CoreWebView2.WebMessageReceived -= OnPlayerWebMessageReceived;
                    _webMessageHandlerAttached = false;
                }
            }
        }
        catch
        {
        }

        try
        {
            Browser?.Dispose();
        }
        catch
        {
        }
        _isBrowserReady = false;
    }

    private void StopPlayback()
    {
        if (!_isBrowserReady)
        {
            return;
        }

        try
        {
            if (Browser.CoreWebView2 is not null)
            {
                _ = Browser.CoreWebView2.ExecuteScriptAsync("document.querySelectorAll('video,audio').forEach(el => { try { el.pause(); el.removeAttribute('src'); if (typeof el.load === 'function') { el.load(); } } catch {} }); if (window.__hanimeHls) { try { window.__hanimeHls.destroy(); } catch {} window.__hanimeHls = null; } if (document.body) { document.body.innerHTML = ''; }");
                Browser.CoreWebView2.Stop();
            }

            _currentVideoUrl = string.Empty;
            Browser.NavigateToString("<!DOCTYPE html><html><body style=\"margin:0;background:#000;\"></body></html>");
        }
        catch
        {
        }
    }

    private async void CopyLinkButton_OnClick(object sender, RoutedEventArgs e)
    {
        var url = _currentVideoUrl;
        if (string.IsNullOrWhiteSpace(url) || _isClosed)
        {
            return;
        }

        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        _copyFeedbackCts = new CancellationTokenSource();
        var token = _copyFeedbackCts.Token;

        bool copied;
        try
        {
            copied = await ClipboardHelper.TrySetTextAsync(url, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_isClosed || token.IsCancellationRequested || !copied)
        {
            return;
        }

        CopyLinkLabel.Text = "已复制";
        try
        {
            await Task.Delay(1600, token);
            if (!_isClosed)
            {
                CopyLinkLabel.Text = "复制链接";
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
