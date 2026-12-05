using Hanime1Downloader.CSharp.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Hanime1Downloader.CSharp.Views;

public partial class MultiSelectDialog : Window
{
    private readonly IReadOnlyList<OptionGroup> _groups;
    private readonly HashSet<string> _selectedKeys;
    private readonly Dictionary<string, List<CheckBox>> _checkBoxesByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _groupCountTexts = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _visibleKeys = [];
    private readonly DispatcherTimer _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _suppressCheckEvents;

    public List<string> SelectedKeys => _selectedKeys.ToList();

    public MultiSelectDialog(string title, string prompt, IReadOnlyList<OptionGroup> groups, IEnumerable<string> selectedKeys)
    {
        InitializeComponent();
        CustomWindowChrome.Attach(this, RootLayout, captionHeight: 32, maximizeButton: MaximizeButton, closeButton: CloseButton, maximizeGlyph: MaximizeGlyph);
        Title = title;
        PromptText.Text = prompt;
        _groups = groups;
        _selectedKeys = selectedKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RenderGroups();
        };
        Closed += (_, _) => _searchDebounceTimer.Stop();
        Loaded += (_, _) =>
        {
            RenderGroups();
            SearchBox.Focus();
            SearchBox.SelectAll();
        };
    }

    private void SearchBox_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        // 每次按键重建 300+ 个控件太贵，改为停止输入 200ms 后再渲染。
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void SearchBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        // 搜索框内按 Enter 立即刷新筛选，不再误提交整个标签选择弹窗。
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _searchDebounceTimer.Stop();
            RenderGroups();
            return;
        }

        if (e.Key == Key.Down && GroupHost.Children.Count > 0)
        {
            if (TryFocusFirstVisibleCheckBox())
            {
                e.Handled = true;
            }
        }
    }

    private bool TryFocusFirstVisibleCheckBox()
    {
        var first = GetAllVisibleCheckBoxes().FirstOrDefault();
        if (first is null) return false;
        first.Focus();
        return true;
    }

    private List<CheckBox> GetAllVisibleCheckBoxes()
    {
        var result = new List<CheckBox>();
        foreach (var container in GroupHost.Children.OfType<Border>())
        {
            if (container.Child is not StackPanel sp) continue;
            var wrap = sp.Children.OfType<WrapPanel>().FirstOrDefault();
            if (wrap is null) continue;
            result.AddRange(wrap.Children.OfType<CheckBox>());
        }
        return result;
    }

    private void CheckBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not CheckBox current) return;
        var all = GetAllVisibleCheckBoxes();
        var idx = all.IndexOf(current);
        if (e.Key == Key.Up)
        {
            if (idx <= 0) SearchBox.Focus();
            else all[idx - 1].Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            if (idx >= 0 && idx < all.Count - 1) all[idx + 1].Focus();
            e.Handled = true;
        }
    }

    private void ResetButton_OnClick(object sender, RoutedEventArgs e)
    {
        _selectedKeys.Clear();
        UpdateVisibleSelections();
    }

    private void SelectVisibleButton_OnClick(object sender, RoutedEventArgs e)
    {
        foreach (var key in _visibleKeys)
        {
            _selectedKeys.Add(key);
        }

        UpdateVisibleSelections();
    }

    private void ClearVisibleButton_OnClick(object sender, RoutedEventArgs e)
    {
        foreach (var key in _visibleKeys)
        {
            _selectedKeys.Remove(key);
        }

        UpdateVisibleSelections();
    }

    private void ConfirmButton_OnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void SelectGroupButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not IEnumerable<string> keys)
        {
            return;
        }

        foreach (var key in keys)
        {
            _selectedKeys.Add(key);
        }

        UpdateVisibleSelections();
    }

    private void ClearGroupButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not IEnumerable<string> keys)
        {
            return;
        }

        foreach (var key in keys)
        {
            _selectedKeys.Remove(key);
        }

        UpdateVisibleSelections();
    }

    private System.Windows.Media.Brush R(string key) =>
        (TryFindResource(key) as System.Windows.Media.Brush) ?? System.Windows.Media.Brushes.Transparent;

    private void RenderGroups()
    {
        GroupHost.Children.Clear();
        _checkBoxesByKey.Clear();
        _groupCountTexts.Clear();
        _visibleKeys = [];
        var visibleKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyword = SearchBox.Text.Trim();
        foreach (var group in _groups)
        {
            var visibleOptions = group.Options
                .Where(option => string.IsNullOrWhiteSpace(keyword) || option.Label.Contains(keyword, StringComparison.OrdinalIgnoreCase) || option.SearchKey.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (visibleOptions.Count == 0)
            {
                continue;
            }

            foreach (var option in visibleOptions)
            {
                if (visibleKeySet.Add(option.SearchKey))
                {
                    _visibleKeys.Add(option.SearchKey);
                }
            }
            var groupKey = group.Title;

            var container = new Border
            {
                Margin = new Thickness(0, 0, 0, 10),
                Padding = new Thickness(14, 12, 14, 10),
                Background = R("ThemeSurfaceBrush"),
                BorderBrush = R("ThemeBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Tag = groupKey
            };

            var stackPanel = new StackPanel();
            var headerPanel = new DockPanel
            {
                LastChildFill = false
            };

            var actionPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal
            };

            var groupKeys = visibleOptions.Select(option => option.SearchKey).ToList();
            var selectGroupButton = new Button
            {
                Content = "全选本组",
                Height = 26,
                MinHeight = 26,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0),
                Tag = groupKeys
            };
            selectGroupButton.Click += SelectGroupButton_OnClick;
            actionPanel.Children.Add(selectGroupButton);

            var clearGroupButton = new Button
            {
                Content = "清空本组",
                Height = 26,
                MinHeight = 26,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                Tag = groupKeys
            };
            clearGroupButton.Click += ClearGroupButton_OnClick;
            actionPanel.Children.Add(clearGroupButton);

            DockPanel.SetDock(actionPanel, Dock.Right);
            headerPanel.Children.Add(actionPanel);
            headerPanel.Children.Add(new TextBlock
            {
                Text = group.Title,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                Foreground = R("ThemeTextPrimaryBrush")
            });

            var countText = new TextBlock
            {
                Foreground = R("ThemeChipForegroundBrush"),
                FontSize = 11
            };
            _groupCountTexts[groupKey] = countText;

            headerPanel.Children.Add(new Border
            {
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = R("ThemeChipBackgroundBrush"),
                BorderBrush = R("ThemeChipBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(99),
                Child = countText
            });
            stackPanel.Children.Add(headerPanel);

            var wrapPanel = new WrapPanel
            {
                Margin = new Thickness(0, 11, 0, 0)
            };

            foreach (var option in visibleOptions)
            {
                var checkBox = new CheckBox
                {
                    Content = option.Label,
                    Margin = new Thickness(0, 0, 14, 8),
                    MinHeight = 22,
                    FontSize = 12.5,
                    IsChecked = _selectedKeys.Contains(option.SearchKey),
                    Tag = option.SearchKey,
                    VerticalAlignment = VerticalAlignment.Center
                };
                checkBox.Checked += OptionCheckBox_OnChanged;
                checkBox.Unchecked += OptionCheckBox_OnChanged;
                checkBox.KeyDown += CheckBox_OnKeyDown;
                if (!_checkBoxesByKey.TryGetValue(option.SearchKey, out var boxList))
                {
                    boxList = [];
                    _checkBoxesByKey[option.SearchKey] = boxList;
                }
                boxList.Add(checkBox);
                wrapPanel.Children.Add(checkBox);
            }

            stackPanel.Children.Add(wrapPanel);
            container.Child = stackPanel;
            GroupHost.Children.Add(container);
        }

        if (GroupHost.Children.Count == 0)
        {
            GroupHost.Children.Add(new Border
            {
                Padding = new Thickness(18, 16, 18, 16),
                Background = R("ThemeSurfaceBrush"),
                BorderBrush = R("ThemeBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = new TextBlock
                {
                    Text = "没有匹配的选项，请尝试其他关键词。",
                    Foreground = R("ThemeTextMutedBrush"),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        UpdateSelectionSummary();
        UpdateGroupCounts();
    }

    private void UpdateVisibleSelections()
    {
        _suppressCheckEvents = true;
        try
        {
            foreach (var (key, checkBoxes) in _checkBoxesByKey)
            {
                var isSelected = _selectedKeys.Contains(key);
                foreach (var checkBox in checkBoxes)
                {
                    if (checkBox.IsChecked != isSelected)
                    {
                        checkBox.IsChecked = isSelected;
                    }
                }
            }
        }
        finally
        {
            _suppressCheckEvents = false;
        }

        UpdateSelectionSummary();
        UpdateGroupCounts();
    }

    private void UpdateSelectionSummary()
    {
        SelectionSummaryText.Text = _selectedKeys.Count == 0
            ? $"当前未选择任何项目，结果 {_visibleKeys.Count} 项"
            : $"总计已选 {_selectedKeys.Count} 项，当前结果 {_visibleKeys.Count} 项";
        SelectVisibleButton.IsEnabled = _visibleKeys.Count > 0;
        ClearVisibleButton.IsEnabled = _visibleKeys.Count > 0;
    }

    private void UpdateGroupCounts()
    {
        foreach (var group in _groups)
        {
            if (!_groupCountTexts.TryGetValue(group.Title, out var textBlock))
            {
                continue;
            }

            var visibleKeysInGroup = group.Options
                .Where(option => _checkBoxesByKey.ContainsKey(option.SearchKey))
                .Select(option => option.SearchKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (visibleKeysInGroup.Count == 0)
            {
                continue;
            }

            var selectedInGroup = visibleKeysInGroup.Count(_selectedKeys.Contains);
            textBlock.Text = selectedInGroup > 0 ? $"已选 {selectedInGroup} / {visibleKeysInGroup.Count}" : $"{visibleKeysInGroup.Count} 项";
        }
    }

    private void OptionCheckBox_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressCheckEvents || sender is not CheckBox checkBox || checkBox.Tag is not string searchKey)
        {
            return;
        }

        var isSelected = checkBox.IsChecked == true;
        if (isSelected)
        {
            _selectedKeys.Add(searchKey);
        }
        else
        {
            _selectedKeys.Remove(searchKey);
        }

        // 同步跨分组出现的同名标签（如 校園 / 教室 等）。
        if (_checkBoxesByKey.TryGetValue(searchKey, out var siblingBoxes) && siblingBoxes.Count > 1)
        {
            _suppressCheckEvents = true;
            try
            {
                foreach (var sibling in siblingBoxes)
                {
                    if (!ReferenceEquals(sibling, checkBox) && sibling.IsChecked != isSelected)
                    {
                        sibling.IsChecked = isSelected;
                    }
                }
            }
            finally
            {
                _suppressCheckEvents = false;
            }
        }

        UpdateSelectionSummary();
        UpdateGroupCounts();
    }

    public sealed class OptionGroup
    {
        public required string Title { get; init; }
        public required IReadOnlyList<OptionItem> Options { get; init; }
    }

    public sealed class OptionItem
    {
        public required string Label { get; init; }
        public required string SearchKey { get; init; }
    }
}
