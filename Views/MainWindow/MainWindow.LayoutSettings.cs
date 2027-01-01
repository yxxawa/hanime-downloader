using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    private bool _isDensityControlReady;

    /// <summary>启动时恢复左右栏及右栏上下区的比例；运行时拖动分隔条后也调用本方法规范化星号比例。</summary>
    private void ApplySavedPaneRatios()
    {
        var leftRatio = Math.Clamp(_settings.WorkspaceLeftRatio, 0.15, 0.70);
        SearchResultsColumn.Width = new GridLength(leftRatio, GridUnitType.Star);
        InfoColumn.Width = new GridLength(1d - leftRatio, GridUnitType.Star);

        var bottomRatio = Math.Clamp(_settings.RightBottomRatio, 0.05, 0.55);
        RightTopRow.Height = new GridLength(1d - bottomRatio, GridUnitType.Star);
        RightBottomRow.Height = new GridLength(bottomRatio, GridUnitType.Star);
    }

    private void InitializeDensityControls()
    {
        _isDensityControlReady = false;
        DensitySlider.Value = LeftVideoColumns;
        DensityValueText.Text = $"每行 {LeftVideoColumns} 个";
        _isDensityControlReady = true;
        OnPropertyChanged(nameof(LeftVideoColumns));
        UpdateDensityBarVisibility();
        UpdateVideoSelectionUi();
    }

    private void UpdateDensityBarVisibility()
    {
        if (DensityBar is null)
        {
            return;
        }

        DensityBar.Visibility = IsLeftVideoGridTab(LeftTabControl.SelectedItem)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private bool IsLeftVideoGridTab(object? selectedTab) =>
        ReferenceEquals(selectedTab, ResultsTab) ||
        ReferenceEquals(selectedTab, RelatedVideosTab) ||
        ReferenceEquals(selectedTab, AuthorVideosTab);

    private void LeftTabControl_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, LeftTabControl) || !_isDensityControlReady)
        {
            return;
        }

        UpdateDensityBarVisibility();
        UpdateVideoSelectionUi();
        if (ReferenceEquals(LeftTabControl.SelectedItem, AuthorVideosTab))
        {
            _ = EnsureAuthorVideosLoadedAsync();
        }
    }

    /// <summary>底部密度条：鼠标拖动改变每行数量，卡片宽度自动按四列/三列等份缩放，并即时保存。</summary>
    private void DensitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isDensityControlReady)
        {
            return;
        }

        var columns = Math.Clamp((int)Math.Round(e.NewValue), 2, 6);
        if (columns == _settings.LeftVideoColumns)
        {
            return;
        }

        _settings.LeftVideoColumns = columns;
        DensityValueText.Text = $"每行 {columns} 个";
        OnPropertyChanged(nameof(LeftVideoColumns));
        SaveSettings();
        StatusText.Text = $"已调整视频结果显示：每行 {columns} 个，卡片大小已同步变化并保存。";
    }

    private void WorkspaceColumnSplitter_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        var leftWidth = SearchResultsColumn.ActualWidth;
        var rightWidth = InfoColumn.ActualWidth;
        var totalWidth = leftWidth + rightWidth;
        if (!Double.IsFinite(totalWidth) || totalWidth <= 0)
        {
            return;
        }

        _settings.WorkspaceLeftRatio = Math.Clamp(leftWidth / totalWidth, 0.15, 0.70);
        ApplySavedPaneRatios();
        SaveSettings();
        StatusText.Text = $"已保存左右栏比例：左栏 {Math.Round(_settings.WorkspaceLeftRatio * 100):0}%，右栏 {Math.Round((1d - _settings.WorkspaceLeftRatio) * 100):0}%。";
    }

    private void RightRowSplitter_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        var topHeight = RightTopRow.ActualHeight;
        var bottomHeight = RightBottomRow.ActualHeight;
        var totalHeight = topHeight + bottomHeight;
        if (!Double.IsFinite(totalHeight) || totalHeight <= 0)
        {
            return;
        }

        _settings.RightBottomRatio = Math.Clamp(bottomHeight / totalHeight, 0.05, 0.55);
        ApplySavedPaneRatios();
        SaveSettings();
        StatusText.Text = $"已保存右侧上下区比例：上方 {Math.Round((1d - _settings.RightBottomRatio) * 100):0}%，下方 {Math.Round(_settings.RightBottomRatio * 100):0}%。";
    }
}
