using Hanime1Downloader.CSharp.Models;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Hanime1Downloader.CSharp;

public partial class MainWindow
{
    private bool _isVideoMarqueeSelecting;
    private bool _videoMarqueeAdditive;
    private Point _videoMarqueeStartPoint;
    private readonly List<object> _videoMarqueeInitialItems = [];
    private ListBox? _videoMarqueeList;

    private bool IsLeftVideoGridList(ListBox? listBox) =>
        ReferenceEquals(listBox, ResultsList) ||
        ReferenceEquals(listBox, RelatedList) ||
        ReferenceEquals(listBox, AuthorVideosList);

    private ListBox? GetActiveVideoSelectionList()
    {
        if (ReferenceEquals(LeftTabControl?.SelectedItem, ResultsTab)) return ResultsList;
        if (ReferenceEquals(LeftTabControl?.SelectedItem, RelatedVideosTab)) return RelatedList;
        if (ReferenceEquals(LeftTabControl?.SelectedItem, AuthorVideosTab)) return AuthorVideosList;
        return null;
    }

    private void LeftVideoGridSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isDensityControlReady)
        {
            UpdateVideoSelectionUi();
        }
    }

    private void UpdateVideoSelectionUi()
    {
        if (SelectionCountText is null || SelectAllButton is null ||
            ClearVideoSelectionButton is null || DownloadSelectedVideosButton is null)
        {
            return;
        }

        var list = GetActiveVideoSelectionList();
        var selected = list?.SelectedItems.Count ?? 0;
        var total = list?.Items.Count ?? 0;
        SelectionCountText.Text = $"已选 {selected} 个";
        SelectAllButton.IsEnabled = total > 0 && selected < total;
        ClearVideoSelectionButton.IsEnabled = selected > 0;
        DownloadSelectedVideosButton.IsEnabled = selected > 0;
    }

    private void SelectAllButton_OnClick(object sender, RoutedEventArgs e)
    {
        var list = GetActiveVideoSelectionList();
        if (list is null || list.Items.Count == 0)
        {
            return;
        }

        var previous = _isDragSelecting;
        _isDragSelecting = true;
        try
        {
            list.SelectAll();
        }
        finally
        {
            _isDragSelecting = previous;
        }

        UpdateVideoSelectionUi();
    }

    private void ClearVideoSelectionButton_OnClick(object sender, RoutedEventArgs e)
    {
        var list = GetActiveVideoSelectionList();
        if (list is null)
        {
            return;
        }

        var previous = _isDragSelecting;
        _isDragSelecting = true;
        try
        {
            list.UnselectAll();
        }
        finally
        {
            _isDragSelecting = previous;
        }

        UpdateVideoSelectionUi();
    }

    private async void DownloadSelectedVideosButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var selected = GetActiveVideoSelectionList()?.SelectedItems.OfType<VideoSummary>().ToList() ?? [];
            if (selected.Count == 0)
            {
                StatusText.Text = "请先选择要下载的视频。";
                return;
            }

            StatusText.Text = $"正在按最高可用清晰度处理所选的 {selected.Count} 个视频…";
            await QueueVideosForDownloadAtHighestQualityAsync(selected);
        }
        catch (Exception ex)
        {
            HandleUiActionError("queue", "批量下载所选视频失败", ex);
        }
    }

    /// <summary>右上角复选框：不按 Ctrl 也能连续点选多个视频，且不触发右侧详情重载。</summary>
    private void VideoCardSelectBox_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement box)
        {
            return;
        }

        var item = FindVisualAncestor<ListBoxItem>(box);
        var list = item is null ? null : FindVisualAncestor<ListBox>(item);
        if (item is null || list is null || !IsLeftVideoGridList(list))
        {
            return;
        }

        var previous = _isDragSelecting;
        _isDragSelecting = true;
        try
        {
            item.IsSelected = !item.IsSelected;
        }
        finally
        {
            _isDragSelecting = previous;
        }

        e.Handled = true;
        UpdateVideoSelectionUi();
    }

    private static bool IsVideoSelectBoxElement(DependencyObject source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Name: "SelectBox" })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideScrollBar(DependencyObject source) =>
        FindVisualAncestor<ScrollBar>(source) is not null;

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    private void BeginVideoMarqueeGesture(ListBox listBox, MouseButtonEventArgs e)
    {
        _isVideoMarqueeSelecting = false;
        _videoMarqueeList = listBox;
        _videoMarqueeStartPoint = e.GetPosition(listBox);
        _videoMarqueeAdditive = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        _videoMarqueeInitialItems.Clear();
        if (_videoMarqueeAdditive)
        {
            _videoMarqueeInitialItems.AddRange(listBox.SelectedItems.Cast<object>());
        }

        HideVideoMarqueeBox(listBox);
    }

    private bool UpdateVideoMarqueeGesture(ListBox listBox, MouseEventArgs e)
    {
        if (!ReferenceEquals(listBox, _videoMarqueeList))
        {
            return false;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_isVideoMarqueeSelecting)
            {
                FinishVideoMarqueeGesture(listBox);
                return true;
            }

            ResetVideoMarqueeTracking(listBox);
            return false;
        }

        var current = e.GetPosition(listBox);
        if (!_isVideoMarqueeSelecting)
        {
            if (Math.Abs(current.X - _videoMarqueeStartPoint.X) < 6 &&
                Math.Abs(current.Y - _videoMarqueeStartPoint.Y) < 6)
            {
                return false;
            }

            _isVideoMarqueeSelecting = true;
            _isDragSelecting = true;
            listBox.CaptureMouse();
        }

        UpdateVideoMarqueeSelection(listBox, current);
        return true;
    }

    private void UpdateVideoMarqueeSelection(ListBox listBox, Point current)
    {
        if (ResultsMarqueeBox is null || RelatedMarqueeBox is null || AuthorMarqueeBox is null)
        {
            return;
        }

        var maxX = Math.Max(0, listBox.ActualWidth);
        var maxY = Math.Max(0, listBox.ActualHeight);
        var currentClamped = new Point(Math.Clamp(current.X, 0, maxX), Math.Clamp(current.Y, 0, maxY));
        var startClamped = new Point(
            Math.Clamp(_videoMarqueeStartPoint.X, 0, maxX),
            Math.Clamp(_videoMarqueeStartPoint.Y, 0, maxY));
        var rect = new Rect(startClamped, currentClamped);

        var box = ReferenceEquals(listBox, ResultsList)
            ? ResultsMarqueeBox
            : ReferenceEquals(listBox, RelatedList) ? RelatedMarqueeBox : AuthorMarqueeBox;
        Canvas.SetLeft(box, rect.X);
        Canvas.SetTop(box, rect.Y);
        box.Width = rect.Width;
        box.Height = rect.Height;
        box.Visibility = Visibility.Visible;

        var hits = new List<object>();
        foreach (var data in listBox.Items)
        {
            if (listBox.ItemContainerGenerator.ContainerFromItem(data) is not ListBoxItem container ||
                container.ActualWidth <= 0 || container.ActualHeight <= 0)
            {
                continue;
            }

            try
            {
                var bounds = container.TransformToAncestor(listBox)
                    .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
                if (bounds.IntersectsWith(rect))
                {
                    hits.Add(data);
                }
            }
            catch (InvalidOperationException)
            {
                // Container may be leaving the visual tree during a list refresh; it cannot be inside the current drag box.
            }
        }

        var previous = _isDragSelecting;
        _isDragSelecting = true;
        try
        {
            listBox.SelectedItems.Clear();
            if (_videoMarqueeAdditive)
            {
                foreach (var item in _videoMarqueeInitialItems.Where(listBox.Items.Contains))
                {
                    listBox.SelectedItems.Add(item);
                }
            }

            foreach (var item in hits)
            {
                if (!listBox.SelectedItems.Contains(item))
                {
                    listBox.SelectedItems.Add(item);
                }
            }
        }
        finally
        {
            _isDragSelecting = previous;
        }

        UpdateVideoSelectionUi();
    }

    private void FinishVideoMarqueeGesture(ListBox listBox)
    {
        var hadMarquee = _isVideoMarqueeSelecting;
        ResetVideoMarqueeTracking(listBox);
        if (hadMarquee)
        {
            UpdateVideoSelectionUi();
        }
    }

    private void ResetVideoMarqueeTracking(ListBox listBox)
    {
        _videoMarqueeList = null;
        _isVideoMarqueeSelecting = false;
        _videoMarqueeAdditive = false;
        _videoMarqueeInitialItems.Clear();
        HideVideoMarqueeBox(listBox);
        if (listBox.IsMouseCaptured)
        {
            listBox.ReleaseMouseCapture();
        }

        _isDragSelecting = false;
    }

    private void HideVideoMarqueeBox(ListBox? listBox)
    {
        if (ResultsMarqueeBox is null || RelatedMarqueeBox is null || AuthorMarqueeBox is null)
        {
            return;
        }

        if (listBox is null || ReferenceEquals(listBox, ResultsList))
        {
            ResultsMarqueeBox.Visibility = Visibility.Collapsed;
        }

        if (listBox is null || ReferenceEquals(listBox, RelatedList))
        {
            RelatedMarqueeBox.Visibility = Visibility.Collapsed;
        }

        if (listBox is null || ReferenceEquals(listBox, AuthorVideosList))
        {
            AuthorMarqueeBox.Visibility = Visibility.Collapsed;
        }
    }
}
