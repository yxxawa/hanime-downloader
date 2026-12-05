using Hanime1Downloader.CSharp.Services;
using System.Windows;

namespace Hanime1Downloader.CSharp.Views;

public partial class UpdateDialog : Window
{
    public bool OpenDownloadRequested { get; private set; }
    public bool DontRemindForCurrentVersion { get; private set; }

    public UpdateDialog(Version currentVersion, string latestTagName)
    {
        InitializeComponent();
        CustomWindowChrome.Attach(this, RootLayout, captionHeight: 32, closeButton: CloseButton);
        var formattedLatest = FormatTag(latestTagName);
        HeadingText.Text = $"发现新版本 {formattedLatest}";
        VersionSummaryText.Text = $"当前版本 v{currentVersion}  →  最新版本 {formattedLatest}";
    }

    private static string FormatTag(string tag)
    {
        var trimmed = tag?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed : "v" + trimmed;
    }

    private void DontRemindButton_OnClick(object sender, RoutedEventArgs e)
    {
        DontRemindForCurrentVersion = true;
        Close();
    }

    private void LaterButton_OnClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void DownloadButton_OnClick(object sender, RoutedEventArgs e)
    {
        OpenDownloadRequested = true;
        Close();
    }
}
