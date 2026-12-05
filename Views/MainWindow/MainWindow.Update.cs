using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;
using System.Diagnostics;
using System.Threading;
using System.Windows;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    private string? _pendingUpdateUrl;
    private CancellationTokenSource? _startupUpdateCheckCts;
    private bool _updatePromptShown;

    private bool ShouldSkipStartupUpdateCheck(Version currentVersion)
    {
        var ignored = _settings.IgnoredStartupUpdateVersion?.Trim().TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(ignored))
        {
            return false;
        }

        if (Version.TryParse(ignored, out var ignoredVersion))
        {
            var normalizedIgnored = new Version(ignoredVersion.Major, Math.Max(0, ignoredVersion.Minor), Math.Max(0, ignoredVersion.Build));
            return normalizedIgnored == currentVersion;
        }

        return string.Equals(ignored, currentVersion.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private void CancelStartupUpdateCheck()
    {
        var cts = Interlocked.Exchange(ref _startupUpdateCheckCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    /// <summary>启动时在后台线程异步检查 GitHub Release（不阻塞界面与任何主流程）；检测到新版时弹窗提醒。</summary>
    private async Task CheckForUpdatesOnStartupAsync()
    {
        var current = UpdateChecker.GetCurrentVersion();
        if (ShouldSkipStartupUpdateCheck(current))
        {
            LogInfo("update", $"当前版本 v{current} 已设置启动不再提示更新，跳过启动检测。");
            return;
        }

        CancelStartupUpdateCheck();
        var cts = new CancellationTokenSource();
        _startupUpdateCheckCts = cts;
        var token = cts.Token;

        UpdateChecker.UpdateCheckResult? result;
        try
        {
            result = await Task.Run(() => UpdateChecker.CheckAsync(current, token), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogInfo("update", $"启动更新检测跳过: {ex.Message}");
            return;
        }

        if (_isWindowClosing || token.IsCancellationRequested || result is null || !result.HasUpdate || result.LatestVersion is null)
        {
            return;
        }

        if (!UpdateChecker.IsTrustedReleaseUrl(result.ReleaseUrl))
        {
            LogInfo("update", $"忽略不受信任的更新链接: {result.ReleaseUrl}");
            return;
        }

        _pendingUpdateUrl = result.ReleaseUrl;
        var displayTag = result.TagName.StartsWith('v') || result.TagName.StartsWith('V')
            ? result.TagName
            : "v" + result.TagName;
        UpdateButton.Visibility = Visibility.Visible;
        UpdateButton.ToolTip = "发现新版本 " + displayTag + "（当前 v" + current + "），点击打开下载页面";
        StatusText.Text = "发现新版本 " + displayTag + "（当前 v" + current + "），可点击工具栏「有新版本」下载。";
        LogInfo("update", "发现新版本: " + result.TagName + "（当前 v" + current + "）-> " + result.ReleaseUrl);

        ShowUpdatePromptIfNeeded(current, result.TagName);
    }

    private void ShowUpdatePromptIfNeeded(Version currentVersion, string latestTagName)
    {
        if (_isWindowClosing || _updatePromptShown || ShouldSkipStartupUpdateCheck(currentVersion))
        {
            return;
        }

        _updatePromptShown = true;
        var dialog = new UpdateDialog(currentVersion, latestTagName)
        {
            Owner = this
        };
        dialog.Closed += (_, _) =>
        {
            if (_isWindowClosing)
            {
                return;
            }

            if (dialog.DontRemindForCurrentVersion)
            {
                _settings.IgnoredStartupUpdateVersion = currentVersion.ToString();
                UpdateButton.Visibility = Visibility.Collapsed;
                try
                {
                    SaveSettings();
                    StatusText.Text = "本版本启动时将不再主动检测更新，仍可在「设置 → 关于」中手动检查。";
                }
                catch (Exception ex)
                {
                    LogError("update", "保存不再提示更新设置失败", ex);
                }
                return;
            }

            if (dialog.OpenDownloadRequested)
            {
                OpenPendingUpdatePage();
            }
        };
        // 使用非模态窗口，确保检测与弹窗提示都不会阻塞主界面正常使用。
        dialog.Show();
    }

    private void UpdateButton_OnClick(object sender, RoutedEventArgs e)
    {
        OpenPendingUpdatePage();
    }

    private void OpenPendingUpdatePage()
    {
        if (string.IsNullOrWhiteSpace(_pendingUpdateUrl) || !UpdateChecker.IsTrustedReleaseUrl(_pendingUpdateUrl))
        {
            StatusText.Text = "发布页地址无效。";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_pendingUpdateUrl) { UseShellExecute = true });
            StatusText.Text = "已打开新版本下载页面。";
        }
        catch (Exception ex)
        {
            HandleUiActionError("update", "打开下载页面失败", ex);
        }
    }
}
