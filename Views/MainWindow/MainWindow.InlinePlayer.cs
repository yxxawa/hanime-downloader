using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;
using Microsoft.Web.WebView2.Core;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    // 与其余应用数据共用 AppPaths：生产环境仍是 %LOCALAPPDATA%\Hanime1Downloader.CSharp\WebView2\inline-player，
    // 离线测试隔离数据目录时也不会碰用户的 WebView2 会话。
    private static readonly string InlinePlayerUserDataFolder = Path.Combine(
        AppPaths.DataDirectory,
        "WebView2",
        "inline-player");
    private static readonly Lazy<string> InlineHlsScript = new(LoadInlineHlsScript);

    private readonly DispatcherTimer _inlinePositionSaveTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _heroCoverCancellation;
    private int _heroCoverRequestVersion;
    private bool _inlineBrowserReady;
    private bool _inlineWebResourceHandlerAttached;
    private bool _inlineWebMessageHandlerAttached;
    private bool _inlineClosing;
    private bool _inlineHasValidPlaybackState;
    private double _inlineLastKnownPosition;
    private double _inlineLastKnownDuration;
    private double? _inlineLastKnownVolume;
    private string _inlineCurrentVideoUrl = string.Empty;
    private string _inlineVideoId = string.Empty;
    private string _inlineReferer = string.Empty;
    private int _inlineOpenVersion;

    private static string LoadInlineHlsScript()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Hanime1Downloader.CSharp;component/Assets/hls.min.js", UriKind.Absolute));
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

    /// <summary>舞台始终横跨右栏全宽，并按原 16:9 比例计算高度；扩大窗口时向下扩展。</summary>
    private void UpdateInlineMediaStageSize()
    {
        var width = InlineMediaStage.ActualWidth;
        if (!Double.IsFinite(width) || width <= 0)
        {
            return;
        }

        var targetHeight = Math.Round(width * 9d / 16d, 2);
        if (!Double.IsFinite(InlineMediaStage.Height) || Math.Abs(InlineMediaStage.Height - targetHeight) > 0.1)
        {
            InlineMediaStage.Height = targetHeight;
        }
    }

    private void ResetHeroCover(string placeholderText)
    {
        Interlocked.Increment(ref _heroCoverRequestVersion);
        _heroCoverCancellation?.Cancel();
        _heroCoverCancellation?.Dispose();
        _heroCoverCancellation = null;
        HeroCoverImage.Source = null;
        HeroCoverPlaceholder.Visibility = Visibility.Visible;
        HeroCoverPlaceholderText.Text = placeholderText;
        HeroMediaBadgeText.Text = "封面预览";
    }

    private async Task LoadHeroCoverAsync(VideoDetails details)
    {
        ResetHeroCover("正在加载封面…");
        if (String.IsNullOrWhiteSpace(details.CoverUrl))
        {
            HeroCoverPlaceholderText.Text = "当前视频暂无封面";
            return;
        }

        var cts = new CancellationTokenSource();
        _heroCoverCancellation = cts;
        var requestVersion = Volatile.Read(ref _heroCoverRequestVersion);
        try
        {
            var image = await ThumbnailCacheService.GetAsync(details.CoverUrl, 1600);
            if (_isWindowClosing ||
                cts.IsCancellationRequested ||
                requestVersion != Volatile.Read(ref _heroCoverRequestVersion) ||
                !String.Equals(_currentDetailsVideoId, details.VideoId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (image is null)
            {
                HeroCoverImage.Source = null;
                HeroCoverPlaceholder.Visibility = Visibility.Visible;
                HeroCoverPlaceholderText.Text = "封面加载失败";
                return;
            }

            HeroCoverImage.Source = image;
            HeroCoverPlaceholder.Visibility = Visibility.Collapsed;
            if (!_inlineBrowserReady || InlinePlayerBrowser.Visibility != Visibility.Visible)
            {
                HeroMediaBadgeText.Text = "封面预览 · 点击播放";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!_isWindowClosing && String.Equals(_currentDetailsVideoId, details.VideoId, StringComparison.OrdinalIgnoreCase))
            {
                HeroCoverPlaceholder.Visibility = Visibility.Visible;
                HeroCoverPlaceholderText.Text = "封面加载失败";
            }
        }
        finally
        {
            if (ReferenceEquals(_heroCoverCancellation, cts))
            {
                _heroCoverCancellation = null;
            }

            cts.Dispose();
        }
    }

    private async void HeroPlayButton_OnClick(object sender, RoutedEventArgs e)
    {
        await PlayCurrentDetailsInlineAsync();
    }

    private async Task PlayCurrentDetailsInlineAsync()
    {
        if (_currentDetails is null || _isLoadingDetails)
        {
            return;
        }

        var source = SourcesList.SelectedItem as VideoSource ?? SelectSourceByQuality(_currentDetails.Sources);
        if (source is null)
        {
            StatusText.Text = "当前详情没有可用视频源。";
            return;
        }

        await PlayInlineSourceAsync(source, _currentDetails.Title, _currentDetails.VideoId);
    }

    private async Task InitializeInlineBrowserAsync()
    {
        if (_inlineBrowserReady)
        {
            return;
        }

        InlinePlayerBrowser.DefaultBackgroundColor = System.Drawing.Color.Black;
        Directory.CreateDirectory(InlinePlayerUserDataFolder);
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: InlinePlayerUserDataFolder);
        if (_isWindowClosing)
        {
            return;
        }

        await InlinePlayerBrowser.EnsureCoreWebView2Async(environment);
        if (_isWindowClosing || InlinePlayerBrowser.CoreWebView2 is null)
        {
            return;
        }

        var core = InlinePlayerBrowser.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        if (!_inlineWebResourceHandlerAttached)
        {
            core.WebResourceRequested += OnInlineWebResourceRequested;
            _inlineWebResourceHandlerAttached = true;
        }

        if (!_inlineWebMessageHandlerAttached)
        {
            core.WebMessageReceived += OnInlineWebMessageReceived;
            _inlineWebMessageHandlerAttached = true;
        }
        await core.AddScriptToExecuteOnDocumentCreatedAsync(InlineHlsScript.Value);
        _inlineBrowserReady = !_isWindowClosing;
    }

    /// <summary>右侧顶部播放：同一舞台由封面切换为 WebView2 视频，封面立即隐藏。</summary>
    private async Task PlayInlineSourceAsync(VideoSource source, string title, string? videoId)
    {
        if (_isWindowClosing)
        {
            return;
        }

        var openVersion = Interlocked.Increment(ref _inlineOpenVersion);
        CommitInlinePlaybackSnapshot();
        StatusText.Text = $"正在内嵌播放: {title} ({source.QualityText})";
        SetInlineStageMode(playing: true);

        try
        {
            await InitializeInlineBrowserAsync();
            if (_isWindowClosing ||
                openVersion != Volatile.Read(ref _inlineOpenVersion) ||
                InlinePlayerBrowser.CoreWebView2 is null ||
                !_inlineBrowserReady)
            {
                return;
            }

            _inlineCurrentVideoUrl = source.Url;
            _inlineVideoId = videoId ?? String.Empty;
            _inlineReferer = $"https://{SiteSessionContext.NormalizeHost(_settings.SiteHost)}/";
            _inlineHasValidPlaybackState = false;
            _inlineLastKnownPosition = 0;
            _inlineLastKnownDuration = 0;
            _inlineLastKnownVolume = null;

            double? restoredPosition = null;
            if (!String.IsNullOrWhiteSpace(_inlineVideoId) &&
                _settings.PlayerWindow.PlaybackPositions.TryGetValue(_inlineVideoId, out var savedPosition) &&
                savedPosition > 3)
            {
                restoredPosition = savedPosition;
            }

            var page = PlayerPageBuilder.Build(
                title,
                source.Url,
                source.Type,
                restoredPosition,
                _settings.PlayerWindow.Volume,
                allowFullscreen: false);
            InlinePlayerBrowser.NavigateToString(page);
            _inlinePositionSaveTimer.Start();
        }
        catch (Exception ex)
        {
            if (_isWindowClosing)
            {
                return;
            }

            SetInlineStageMode(playing: false);
            HeroMediaBadgeText.Text = "封面预览 · 点击重试";
            StatusText.Text = $"内嵌播放失败: {ex.Message}";
            LogError("inline-player", "内嵌播放器初始化失败", ex);
        }
    }

    private void OnInlineWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (String.IsNullOrWhiteSpace(_inlineCurrentVideoUrl) ||
            !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var requestedUri) ||
            (!String.Equals(requestedUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !String.Equals(requestedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        try
        {
            if (!String.IsNullOrWhiteSpace(_inlineReferer))
            {
                e.Request.Headers.SetHeader("Referer", _inlineReferer);
            }
        }
        catch
        {
        }
    }

    private void OnInlineWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_inlineClosing)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) ||
                !String.Equals(typeProp.GetString(), "state", StringComparison.Ordinal))
            {
                return;
            }

            if (root.TryGetProperty("volume", out var volumeProp) &&
                volumeProp.TryGetDouble(out var volume) &&
                Double.IsFinite(volume) && volume >= 0)
            {
                _inlineLastKnownVolume = Math.Clamp(volume, 0d, 1d);
                _settings.PlayerWindow.Volume = _inlineLastKnownVolume.Value;
            }

            var readyState = root.TryGetProperty("readyState", out var readyProp) && readyProp.TryGetInt32(out var state) ? state : 0;
            var seekApplied = !root.TryGetProperty("seekApplied", out var seekProp) || seekProp.GetBoolean();
            if (readyState < 1 || !seekApplied)
            {
                return;
            }

            _inlineLastKnownPosition = root.TryGetProperty("position", out var positionProp) && positionProp.TryGetDouble(out var position) && Double.IsFinite(position) ? position : 0d;
            _inlineLastKnownDuration = root.TryGetProperty("duration", out var durationProp) && durationProp.TryGetDouble(out var duration) && Double.IsFinite(duration) ? duration : 0d;
            _inlineHasValidPlaybackState = true;
            ApplyInlinePlaybackSnapshot(_inlineVideoId, _inlineLastKnownPosition, _inlineLastKnownDuration, _inlineLastKnownVolume);
        }
        catch
        {
            // A malformed playback message must never interrupt the WPF message loop.
        }
    }

    private async Task SaveInlinePlaybackPositionAsync()
    {
        if (_inlineClosing || !_inlineBrowserReady || InlinePlayerBrowser.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var result = await InlinePlayerBrowser.CoreWebView2.ExecuteScriptAsync(
                "JSON.stringify((() => { const v = document.querySelector('video'); return { hasVideo: !!v, readyState: v ? v.readyState : 0, seekApplied: window.__hanimeSeekApplied !== false, position: v ? (v.currentTime || 0) : 0, duration: v ? (v.duration || 0) : 0, volume: v ? v.volume : null }; })())");
            if (_inlineClosing || String.IsNullOrWhiteSpace(result))
            {
                return;
            }

            var payload = result.Trim('"').Replace("\\\"", "\"");
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var volume = root.TryGetProperty("volume", out var volumeProp) && volumeProp.TryGetDouble(out var parsedVolume) && Double.IsFinite(parsedVolume) && parsedVolume >= 0
                ? Math.Clamp(parsedVolume, 0d, 1d)
                : (double?)null;
            if (volume.HasValue)
            {
                _inlineLastKnownVolume = volume.Value;
                _settings.PlayerWindow.Volume = volume.Value;
            }

            var hasVideo = root.TryGetProperty("hasVideo", out var hasProp) && hasProp.GetBoolean();
            var readyState = root.TryGetProperty("readyState", out var readyProp) && readyProp.TryGetInt32(out var state) ? state : 0;
            var seekApplied = !root.TryGetProperty("seekApplied", out var seekProp) || seekProp.GetBoolean();
            if (!hasVideo || readyState < 1 || !seekApplied)
            {
                return;
            }

            _inlineLastKnownPosition = root.TryGetProperty("position", out var posProp) && posProp.TryGetDouble(out var position) && Double.IsFinite(position) ? position : 0d;
            _inlineLastKnownDuration = root.TryGetProperty("duration", out var durProp) && durProp.TryGetDouble(out var duration) && Double.IsFinite(duration) ? duration : 0d;
            _inlineHasValidPlaybackState = true;
            ApplyInlinePlaybackSnapshot(_inlineVideoId, _inlineLastKnownPosition, _inlineLastKnownDuration, volume);
        }
        catch
        {
        }
    }

    private void ApplyInlinePlaybackSnapshot(string videoId, double seconds, double duration, double? volume)
    {
        var state = _settings.PlayerWindow;
        if (!String.IsNullOrWhiteSpace(videoId))
        {
            if (seconds > 3 && (duration <= 0 || seconds < duration - 10))
            {
                state.PlaybackPositions[videoId] = seconds;
                while (state.PlaybackPositions.Count > 500)
                {
                    var oldest = state.PlaybackPositions.Keys.FirstOrDefault();
                    if (oldest is null)
                    {
                        break;
                    }

                    state.PlaybackPositions.Remove(oldest);
                }
            }
            else if (duration > 0 && seconds >= duration - 10)
            {
                state.PlaybackPositions.Remove(videoId);
            }
        }

        if (volume is >= 0 and <= 1)
        {
            state.Volume = volume.Value;
        }
    }

    private void CommitInlinePlaybackSnapshot()
    {
        if (_inlineHasValidPlaybackState)
        {
            ApplyInlinePlaybackSnapshot(_inlineVideoId, _inlineLastKnownPosition, _inlineLastKnownDuration, _inlineLastKnownVolume);
        }
        else if (_inlineLastKnownVolume.HasValue)
        {
            _settings.PlayerWindow.Volume = _inlineLastKnownVolume.Value;
        }
    }

    /// <summary>切到新视频或重新搜索时停止播放器并回到封面区域。</summary>
    private void StopInlinePlayback(bool showCover)
    {
        Interlocked.Increment(ref _inlineOpenVersion);
        if (_inlineClosing)
        {
            return;
        }

        CommitInlinePlaybackSnapshot();
        _inlinePositionSaveTimer.Stop();
        _inlineCurrentVideoUrl = String.Empty;
        _inlineVideoId = String.Empty;
        _inlineHasValidPlaybackState = false;
        _inlineLastKnownPosition = 0;
        _inlineLastKnownDuration = 0;
        _inlineLastKnownVolume = null;

        if (_inlineBrowserReady && InlinePlayerBrowser.CoreWebView2 is not null)
        {
            try
            {
                _ = InlinePlayerBrowser.CoreWebView2.ExecuteScriptAsync(
                    "document.querySelectorAll('video,audio').forEach(el => { try { el.pause(); el.removeAttribute('src'); if (typeof el.load === 'function') { el.load(); } } catch {} }); if (window.__hanimeHls) { try { window.__hanimeHls.destroy(); } catch {} window.__hanimeHls = null; } if (document.body) { document.body.innerHTML = ''; }");
                InlinePlayerBrowser.CoreWebView2.Stop();
                InlinePlayerBrowser.NavigateToString("<!DOCTYPE html><html><body style=\"margin:0;background:#000;\"></body></html>");
            }
            catch
            {
            }
        }

        SetInlineStageMode(playing: false);
        if (showCover)
        {
            CoverOverlay.Visibility = Visibility.Visible;
        }
    }

    /// <summary>封面与内嵌视频共用舞台：播放时只显示 WebView2，停止时只显示封面区。</summary>
    private void SetInlineStageMode(bool playing)
    {
        InlinePlayerBrowser.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        CoverOverlay.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PersistInlinePlaybackStateForClosing()
    {
        _inlineClosing = true;
        _inlinePositionSaveTimer.Stop();
        CommitInlinePlaybackSnapshot();
        Interlocked.Increment(ref _inlineOpenVersion);
        _heroCoverCancellation?.Cancel();
        _heroCoverCancellation?.Dispose();
        _heroCoverCancellation = null;

        try
        {
            if (InlinePlayerBrowser.CoreWebView2 is not null)
            {
                if (_inlineWebResourceHandlerAttached)
                {
                    InlinePlayerBrowser.CoreWebView2.WebResourceRequested -= OnInlineWebResourceRequested;
                    _inlineWebResourceHandlerAttached = false;
                }

                if (_inlineWebMessageHandlerAttached)
                {
                    InlinePlayerBrowser.CoreWebView2.WebMessageReceived -= OnInlineWebMessageReceived;
                    _inlineWebMessageHandlerAttached = false;
                }
            }
        }
        catch
        {
        }

        try
        {
            InlinePlayerBrowser.Dispose();
        }
        catch
        {
        }

        _inlineBrowserReady = false;
    }
}
