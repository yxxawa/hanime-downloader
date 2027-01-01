using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Hanime1Downloader.CSharp;
using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Hanime1Downloader.CSharp.Views;

internal static class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private static int _passed;
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "hanime-ui-regression-" + Guid.NewGuid().ToString("N"));

    [STAThread]
    private static int Main()
    {
        try
        {
            Directory.CreateDirectory(Root);
            IsolateAppStorage();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            LoadApplicationResources(app);
            RunLayoutChecks();
            app.Shutdown();
            Console.WriteLine($"TOTAL: {_passed} redesigned UI assertions passed (no live site or user profile touched).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(Root) &&
                    string.Equals(Path.GetDirectoryName(Path.GetFullPath(Root)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void IsolateAppStorage()
    {
        var storage = (Lazy<string>)typeof(AppPaths).GetField("DataDirectoryLazy", PrivateStatic)!.GetValue(null)!;
        typeof(Lazy<string>).GetField("_factory", PrivateInstance)!.SetValue(storage, (Func<string>)(() => Root));
        if (AppPaths.DataDirectory != Root)
        {
            throw new InvalidOperationException("UI regression storage was not isolated.");
        }
    }

    private static void LoadApplicationResources(Application app)
    {
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resources = XDocument.Load("App.xaml").Root!.Element(ns + "Application.Resources")!;
        var dictionary = new XElement(ns + "ResourceDictionary",
            new XAttribute(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"),
            new XAttribute(XNamespace.Xmlns + "converters", "clr-namespace:Hanime1Downloader.CSharp.Converters;assembly=Hanime1Downloader.CSharp"),
            resources.Elements());
        foreach (var node in dictionary.Descendants().Where(n => n.Name.NamespaceName == "clr-namespace:Hanime1Downloader.CSharp.Converters"))
        {
            node.Name = XName.Get(node.Name.LocalName, "clr-namespace:Hanime1Downloader.CSharp.Converters;assembly=Hanime1Downloader.CSharp");
        }

        var resourceXaml = dictionary.ToString()
            .Replace("pack://application:,,,/Assets/app.ico", "pack://application:,,,/Hanime1Downloader.CSharp;component/Assets/app.ico");
        app.Resources = (ResourceDictionary)XamlReader.Parse(resourceXaml);
    }

    private static void RunLayoutChecks()
    {
        var window = new MainWindow();
        try
        {
            const double defaultWidth = 1464d;
            const double defaultHeight = 1200d;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            var root = (FrameworkElement)window.Content;

            var workspace = (Grid)((Grid)window.FindName("RootLayout")).Children[2];
            var leftColumn = workspace.ColumnDefinitions[0];
            var splitterColumn = workspace.ColumnDefinitions[1];
            var rightColumn = workspace.ColumnDefinitions[2];
            var columnSplitter = (GridSplitter)window.FindName("WorkspaceColumnSplitter");
            Check(workspace.ColumnDefinitions.Count == 3 && Math.Abs(splitterColumn.ActualWidth - 7) < 0.5,
                "workspace uses left pane, 7px draggable divider, and right pane columns");
            Check(leftColumn.ActualWidth is > 430 and < 500 && rightColumn.ActualWidth > 950,
                "default saved 32/68 ratio gives a narrower left library and a larger right pane");
            Check(columnSplitter.ResizeDirection == GridResizeDirection.Columns &&
                  columnSplitter.ResizeBehavior == GridResizeBehavior.PreviousAndNext &&
                  columnSplitter.Cursor == System.Windows.Input.Cursors.SizeWE,
                "vertical pane divider is mouse-resizable in both directions");
            Check(window.MinWidth >= 1180 && window.Width >= 1480 && window.Height >= 1240 && window.MinHeight >= 1240,
                "window bounds support the enlarged stage, left density bar and resizable right regions");

            var tabs = (TabControl)window.FindName("LeftTabControl");
            var headers = tabs.Items.OfType<TabItem>().Select(item => item.Header as string).ToArray();
            Check(headers.SequenceEqual(["搜索结果", "相关视频", "作者作品", "收藏夹", "下载历史", "下载队列"]),
                "related videos and author works are integrated as left-sidebar subpages only");
            Check(window.FindName("DetailsTabs") is null,
                "the old right-pane related/author tab host has been removed");
            var resultsTab = (TabItem)window.FindName("ResultsTab");
            var relatedTab = (TabItem)window.FindName("RelatedVideosTab");
            var authorTab = (TabItem)window.FindName("AuthorVideosTab");
            var queueTab = (TabItem)tabs.Items[5];
            var queueList = (ListBox)window.FindName("DownloadQueueList");
            var queueCount = (TextBlock)window.FindName("QueueCountText");
            var infoPanel = (FrameworkElement)window.FindName("InfoPanel");
            var densityBar = (FrameworkElement)window.FindName("DensityBar");
            tabs.SelectedItem = queueTab;
            root.UpdateLayout();
            Check(queueTab.Content is DependencyObject queueContent &&
                  IsDescendantOf(queueList, queueContent) && IsDescendantOf(queueCount, queueContent) &&
                  !IsDescendantOf(queueList, infoPanel) && !IsDescendantOf(queueCount, infoPanel),
                "download queue remains entirely inside its left subpage, not the right pane");
            Check(densityBar.Visibility == Visibility.Collapsed,
                "card-density drag bar is hidden for non-video subpages such as the download queue");

            tabs.SelectedItem = resultsTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Check(densityBar.Visibility == Visibility.Visible,
                "card-density drag bar is visible at the bottom of the left video results");
            var results = (ListBox)window.FindName("ResultsList");
            var related = (ListBox)window.FindName("RelatedList");
            var authorList = (ListBox)window.FindName("AuthorVideosList");
            var searchCardTemplate = (DataTemplate)window.Resources["SearchVideoCardItemTemplate"];
            Check(ReferenceEquals(results.ItemTemplate, searchCardTemplate) &&
                  ReferenceEquals(related.ItemTemplate, searchCardTemplate) &&
                  ReferenceEquals(authorList.ItemTemplate, searchCardTemplate),
                "all three left video grids share the adjustable cover-over-title card template");
            Check(ReferenceEquals(results.ItemContainerStyle, window.Resources["SearchCardListBoxItemStyle"]) &&
                  ReferenceEquals(related.ItemContainerStyle, window.Resources["SearchCardListBoxItemStyle"]) &&
                  ReferenceEquals(authorList.ItemContainerStyle, window.Resources["SearchCardListBoxItemStyle"]),
                "all three left video grids use zero-outer-gap equal-width containers");

            var searchItems = (IList)GetField(window, "_searchResults")!;
            for (var index = 1; index <= 12; index++)
            {
                searchItems.Add(NewVideo(index, $"[SampleAuthor] 示例视频 {index}：四列可调封面卡片", index == 2, 500 + index * 37));
            }
            Call(window, "UpdateVideoSelectionUi");
            root.UpdateLayout();
            var searchContainers = Enumerable.Range(0, 5)
                .Select(index => (ListBoxItem?)results.ItemContainerGenerator.ContainerFromIndex(index))
                .ToList();
            var searchPositions = searchContainers
                .Select(container => container?.TranslatePoint(new Point(0, 0), results))
                .ToList();
            Check(searchContainers.All(container => container is not null) &&
                  searchPositions.Take(4).All(position => position is not null) &&
                  searchPositions.Take(4).All(position => Math.Abs(position!.Value.Y - searchPositions[0]!.Value.Y) < 0.5) &&
                  searchPositions[1]!.Value.X > searchPositions[0]!.Value.X &&
                  searchPositions[3]!.Value.X > searchPositions[2]!.Value.X &&
                  searchPositions[4]!.Value.Y > searchPositions[0]!.Value.Y + 10,
                "default density lays out four search videos per row, with the fifth starting the next row");
            var resultsScroll = FindVisualDescendants<ScrollViewer>(results).First();
            var firstCardX = searchPositions[0]!.Value.X;
            var fourthCardRight = searchPositions[3]!.Value.X + searchContainers[3]!.ActualWidth;
            var defaultCardWidth = searchContainers[0]!.ActualWidth;
            Check(Math.Abs(firstCardX) <= 1 &&
                  Math.Abs((fourthCardRight - firstCardX) - resultsScroll.ViewportWidth) < 1.5 &&
                  defaultCardWidth is > 80 and < 130,
                "the four-column search row fills its viewport edge to edge without outer side gaps");

            var slider = (Slider)window.FindName("DensitySlider");
            Check(slider.Minimum == 2 && slider.Maximum == 6 && slider.Value == 4 &&
                  slider.IsSnapToTickEnabled && slider.IsMoveToPointEnabled &&
                  ((TextBlock)window.FindName("DensityValueText")).Text == "每行 4 个",
                "bottom density control is a mouse-draggable slider snapping to 2–6 cards per row");
            Check(FindVisualDescendants<Thumb>(slider).Any(),
                "density slider renders a draggable thumb for mouse resizing");

            var selectBox0 = FindNamedVisualDescendant<Border>(searchContainers[0]!, "SelectBox");
            var selectBox1 = FindNamedVisualDescendant<Border>(searchContainers[1]!, "SelectBox");
            var selectTick0 = selectBox0 is null ? null : FindNamedVisualDescendant<FrameworkElement>(selectBox0, "SelectTick");
            var selectAllButton = (Button)window.FindName("SelectAllButton");
            var clearSelectionButton = (Button)window.FindName("ClearVideoSelectionButton");
            var downloadSelectedButton = (Button)window.FindName("DownloadSelectedVideosButton");
            var selectionCount = (TextBlock)window.FindName("SelectionCountText");
            Check(selectBox0 is not null && selectBox1 is not null && selectTick0 is not null &&
                  selectTick0.Visibility == Visibility.Collapsed &&
                  selectionCount.Text == "已选 0 个" &&
                  !downloadSelectedButton.IsEnabled && !clearSelectionButton.IsEnabled && selectAllButton.IsEnabled,
                "video cards expose an unchecked top-right selection box and bulk buttons start disabled");
            Call(window, "VideoCardSelectBox_OnMouseLeftButtonDown", selectBox0!, NewMouseDownArgs());
            root.UpdateLayout();
            Check(searchContainers[0]!.IsSelected && !searchContainers[1]!.IsSelected &&
                  selectTick0!.Visibility == Visibility.Visible &&
                  selectionCount.Text == "已选 1 个" &&
                  downloadSelectedButton.IsEnabled && clearSelectionButton.IsEnabled &&
                  String.IsNullOrEmpty((string?)GetField(window, "_currentDetailsVideoId")),
                "clicking a card checkbox checks it and enables bulk download without forcing a details reload");
            Call(window, "VideoCardSelectBox_OnMouseLeftButtonDown", selectBox1!, NewMouseDownArgs());
            root.UpdateLayout();
            Check(searchContainers[0]!.IsSelected && searchContainers[1]!.IsSelected &&
                  selectionCount.Text == "已选 2 个",
                "multiple videos can be checked sequentially without holding Ctrl");
            Call(window, "VideoCardSelectBox_OnMouseLeftButtonDown", selectBox0!, NewMouseDownArgs());
            root.UpdateLayout();
            Check(!searchContainers[0]!.IsSelected && searchContainers[1]!.IsSelected &&
                  selectTick0!.Visibility == Visibility.Collapsed && selectionCount.Text == "已选 1 个",
                "clicking a checked card box toggles it off and updates the selected count");
            Call(window, "ClearVideoSelectionButton_OnClick", clearSelectionButton, new RoutedEventArgs());
            Check(results.SelectedItems.Count == 0 && selectionCount.Text == "已选 0 个" && !downloadSelectedButton.IsEnabled,
                "cancel-selection clears checked video cards and disables bulk download");
            Call(window, "SelectAllButton_OnClick", selectAllButton, new RoutedEventArgs());
            root.UpdateLayout();
            Check(results.SelectedItems.Count == 12 && selectionCount.Text == "已选 12 个" &&
                  !selectAllButton.IsEnabled && downloadSelectedButton.IsEnabled &&
                  selectTick0!.Visibility == Visibility.Visible,
                "select-all checks every search result on the current page and updates the selected count");
            Call(window, "ClearVideoSelectionButton_OnClick", clearSelectionButton, new RoutedEventArgs());

            var itemBounds0 = searchContainers[0]!.TransformToAncestor(results).TransformBounds(new Rect(0, 0, searchContainers[0]!.ActualWidth, searchContainers[0]!.ActualHeight));
            var itemBounds1 = searchContainers[1]!.TransformToAncestor(results).TransformBounds(new Rect(0, 0, searchContainers[1]!.ActualWidth, searchContainers[1]!.ActualHeight));
            SetField(window, "_isVideoMarqueeSelecting", true);
            SetField(window, "_isDragSelecting", true);
            SetField(window, "_videoMarqueeList", results);
            SetField(window, "_videoMarqueeAdditive", false);
            SetField(window, "_videoMarqueeStartPoint", new Point(itemBounds0.Left + 2, itemBounds0.Top + 2));
            Call(window, "UpdateVideoMarqueeSelection", results, new Point(itemBounds1.Right - 2, itemBounds1.Bottom - 2));
            root.UpdateLayout();
            var marqueeBox = (FrameworkElement)window.FindName("ResultsMarqueeBox");
            Check(results.SelectedItems.Count == 2 && marqueeBox.Visibility == Visibility.Visible &&
                  marqueeBox.ActualWidth > 0 && marqueeBox.ActualHeight > 0 &&
                  selectionCount.Text == "已选 2 个",
                "dragging a selection rectangle selects every video card intersecting the box and shows the marquee overlay");
            Call(window, "FinishVideoMarqueeGesture", results);
            root.UpdateLayout();
            Check(marqueeBox.Visibility == Visibility.Collapsed &&
                  !(bool)GetField(window, "_isDragSelecting")! &&
                  selectionCount.Text == "已选 2 个",
                "finishing marquee selection hides the overlay but keeps the selected videos checked");
            Call(window, "ClearVideoSelectionButton_OnClick", clearSelectionButton, new RoutedEventArgs());

            var relatedItems = Enumerable.Range(21, 40)
                .Select(index => NewVideo(index, $"[OtherAuthor] 相关推荐 {index - 20}：左侧可调封面卡片", index == 22, index * 23))
                .ToList();
            var authorItems = Enumerable.Range(31, 48)
                .Select(index => NewVideo(index, $"[SampleAuthor] 作者作品 {index - 30}：左侧可调封面卡片", index == 33, index * 19))
                .ToList();
            var details = new VideoDetails
            {
                VideoId = "1001",
                Title = "[SampleAuthor] 示例视频：作者作品与内嵌播放器",
                Url = "https://example.invalid/watch?v=1001",
                CoverUrl = String.Empty,
                UploadDate = "2026-12-19",
                Duration = "24:36",
                Views = "1.2万",
                Likes = "98% (368)",
                AuthorName = "SampleAuthor",
                Tags = ["中文字幕", "60FPS", "無碼"],
                RelatedVideos = relatedItems,
                Sources =
                [
                    new VideoSource { Quality = 1080, Type = "video/mp4", Url = "https://example.invalid/sample-1080.mp4" },
                    new VideoSource { Quality = 720, Type = "video/mp4", Url = "https://example.invalid/sample-720.mp4" }
                ],
                LoadOptions = VideoDetailsLoadOptions.All
            };
            var settingsForQuality = (AppSettings)GetField(window, "_settings")!;
            var savedDefaultQuality = settingsForQuality.DefaultQuality;
            settingsForQuality.DefaultQuality = "lowest";
            var lowestByPreference = (VideoSource)Call(window, "SelectSourceByQuality", details.Sources, false)!;
            var forcedHighest = (VideoSource)Call(window, "SelectSourceByQuality", details.Sources, true)!;
            settingsForQuality.DefaultQuality = savedDefaultQuality;
            Check(lowestByPreference.Quality == 720 && forcedHighest.Quality == 1080,
                "bulk-download source selection overrides the normal preference and chooses the highest available quality");
            Call(window, "ApplyVideoDetails", details);
            Call(window, "UpdateInlineMediaStageSize");
            root.UpdateLayout();

            var mediaStage = (FrameworkElement)window.FindName("InlineMediaStage");
            var topRegion = (DependencyObject)window.FindName("DetailTopRegion");
            var infoRegion = (DependencyObject)window.FindName("DetailInfoRegion");
            var topScroll = (ScrollViewer)window.FindName("DetailTopScrollViewer");
            var bottomRegion = (FrameworkElement)window.FindName("DetailBottomRegion");
            var rowSplitter = (GridSplitter)window.FindName("RightRowSplitter");
            var infoGrid = (Grid)window.FindName("InfoLayoutGrid");
            var topRow = infoGrid.RowDefinitions[0];
            var bottomRow = infoGrid.RowDefinitions[2];
            var metaPanel = (DependencyObject)window.FindName("DetailsMetaPanel");
            var tagsSection = (DependencyObject)window.FindName("TagsSection");
            var authorButtonVisual = (DependencyObject)window.FindName("AuthorNameButton");
            var titleVisual = (DependencyObject)window.FindName("TitleText");
            var sourcesList = (DependencyObject)window.FindName("SourcesList");
            var copyUrlButton = (DependencyObject)window.FindName("CopyUrlButton");
            var mediaOrigin = mediaStage.TranslatePoint(new Point(0, 0), infoPanel);
            Check(Math.Abs(mediaOrigin.X) < 0.75 &&
                  Math.Abs(mediaStage.ActualWidth - infoPanel.ActualWidth) < 0.75,
                "right-top video/cover stage spans the full right-pane width with no side gaps");
            Check(mediaStage.ActualWidth > 900 && mediaStage.ActualHeight > 520 &&
                  Math.Abs(mediaStage.ActualWidth / mediaStage.ActualHeight - 16d / 9d) < 0.01,
                "right-top stage is enlarged and preserves the original 16:9 aspect ratio");
            Check(IsDescendantOf(mediaStage, topRegion) && IsDescendantOf(infoRegion, topRegion) &&
                  IsDescendantOf(authorButtonVisual, topRegion) && IsDescendantOf(titleVisual, topRegion) &&
                  IsDescendantOf(metaPanel, topRegion) && IsDescendantOf(tagsSection, topRegion),
                "top-right region binds the full-width stage with author, title, metadata and tags");
            Check(Grid.GetRow(topScroll) == 0 && Grid.GetRow(rowSplitter) == 1 && Grid.GetRow(bottomRegion) == 2 &&
                  rowSplitter.ResizeDirection == GridResizeDirection.Rows &&
                  rowSplitter.ResizeBehavior == GridResizeBehavior.PreviousAndNext &&
                  rowSplitter.Cursor == System.Windows.Input.Cursors.SizeNS,
                "right pane consists of mouse-resizable top and bottom regions separated by a horizontal divider");
            Check(IsDescendantOf(sourcesList, bottomRegion) && IsDescendantOf(copyUrlButton, bottomRegion) &&
                  FindAncestor<ScrollViewer>((DependencyObject)bottomRegion) is null &&
                  !IsDescendantOf(sourcesList, topScroll) && !IsDescendantOf(copyUrlButton, topScroll),
                "video sources and link/download controls stay in the separate bottom region, outside top scrolling");

            Check(((TextBlock)window.FindName("AuthorNameText")).Text == "SampleAuthor" &&
                  ((Button)window.FindName("AuthorNameButton")).IsEnabled &&
                  ((TextBlock)window.FindName("AuthorHintText")).Visibility == Visibility.Visible,
                "author name remains below the stage and is an interactive entry to author works");
            Check(((TabControl)window.FindName("LeftTabControl")).SelectedItem == resultsTab,
                "loading video details keeps the user on the current left subpage instead of forcing a tab switch");

            var tags = (ItemsControl)window.FindName("TagsItems");
            var tagItems = tags.Items.OfType<TagLink>().ToList();
            Check(tagItems.Count == 3 &&
                  tagItems[0].Query == "中文字幕" && tagItems[1].Query == "60FPS" &&
                  tagItems[2].Query == "無碼" && tagItems[2].Display == "无码",
                "video tags keep original site query keys while displaying simplified clickable labels");
            Check(FindVisualDescendants<Button>(tags).Any(button => Equals(button.Tag, "60FPS")),
                "clickable tag button exposes the direct-search keyword");
            var quickTags = FindVisualDescendants<Button>((DependencyObject)window.FindName("QuickTagsBar")).ToList();
            Check(quickTags.Count == 7 &&
                  quickTags.Any(button => Equals(button.Content, "中文字幕")) &&
                  quickTags.Any(button => Equals(button.Tag, "1080p")),
                "seven clickable quick-tag buttons sit in the top search toolbar");
            var filters = (SearchFilterOptions)GetField(window, "_searchFilters")!;
            filters.Genre = "old-genre";
            filters.Tags.Add("old-tag");
            Call(window, "UpdateFilterSummaryUi");
            Call(window, "PrepareTagSearch", "中文配音");
            Check(Equals(((TextBox)window.FindName("SearchBox")).Text, "中文配音") &&
                  String.IsNullOrEmpty(filters.Genre) && filters.Tags.Count == 0 &&
                  ((TabControl)window.FindName("LeftTabControl")).SelectedIndex == 0 &&
                  ((TextBlock)window.FindName("StatusText")).Text.Contains("中文配音"),
                "clicking a tag stages a clean keyword search and returns to the search-results subpage");
            Check(PlayerPageBuilder.Build("t", "https://example.invalid/v.mp4", "video/mp4", allowFullscreen: false)
                    .Contains("const allowFullscreen = false;") &&
                  PlayerPageBuilder.Build("t", "https://example.invalid/v.mp4", "video/mp4")
                    .Contains("const allowFullscreen = true;"),
                "inline player page hides fullscreen while the standalone player keeps it");
            ((TextBox)window.FindName("SearchBox")).Text = String.Empty;
            typeof(MainWindow).GetField("_currentSearchKeyword", PrivateInstance)!.SetValue(window, String.Empty);
            Call(window, "UpdateFilterSummaryUi");
            ((TextBlock)window.FindName("StatusText")).Text = "请先完成 Cloudflare 验证。";

            tabs.SelectedItem = relatedTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Check(densityBar.Visibility == Visibility.Visible &&
                  relatedTab.Content is DependencyObject relatedContent &&
                  IsDescendantOf(related, relatedContent) && !IsDescendantOf(related, infoPanel),
                "related videos now live only inside the left sidebar and show the density bar");
            var relatedGrid = FindVisualDescendants<UniformGrid>(related).First();
            var relatedScroll = FindVisualDescendants<ScrollViewer>(related).First();
            Check(relatedGrid.Columns == 4 && relatedScroll.ScrollableHeight > 0,
                "left related-videos grid uses four adjustable columns and scrolls independently");
            var bottomYBefore = bottomRegion.TranslatePoint(new Point(0, 0), root).Y;
            relatedScroll.ScrollToVerticalOffset(90);
            root.UpdateLayout();
            Check(relatedScroll.VerticalOffset > 0 &&
                  Math.Abs(bottomRegion.TranslatePoint(new Point(0, 0), root).Y - bottomYBefore) < 0.5,
                "scrolling the left related grid cannot move the right-bottom sources/download region");
            relatedScroll.ScrollToTop();
            root.UpdateLayout();
            Call(window, "SelectAllButton_OnClick", selectAllButton, new RoutedEventArgs());
            root.UpdateLayout();
            Check(related.SelectedItems.Count == 40 && selectionCount.Text == "已选 40 个" &&
                  downloadSelectedButton.IsEnabled && !selectAllButton.IsEnabled,
                "select-all applies to the current related-video page and enables batch download");
            var relatedFirstContainer = (ListBoxItem?)related.ItemContainerGenerator.ContainerFromIndex(0);
            var relatedTick = relatedFirstContainer is null ? null : FindNamedVisualDescendant<FrameworkElement>(relatedFirstContainer, "SelectTick");
            Check(relatedTick?.Visibility == Visibility.Visible,
                "related-video cards show checked boxes after select-all");
            Call(window, "ClearVideoSelectionButton_OnClick", clearSelectionButton, new RoutedEventArgs());

            Check(!(bool)GetField(window, "_hasAuthorVideosLoaded")! && authorList.Items.Count == 0,
                "author works stay lazy until the left author-works subpage is opened");
            Call(window, "ApplyAuthorVideosPage", "SampleAuthor",
                new SearchPageResult { CurrentPage = 1, TotalPages = 3, Results = authorItems });
            tabs.SelectedItem = authorTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Check(densityBar.Visibility == Visibility.Visible &&
                  authorTab.Content is DependencyObject authorContent &&
                  IsDescendantOf(authorList, authorContent) && !IsDescendantOf(authorList, infoPanel),
                "author works now live only inside the left sidebar instead of the right detail pane");
            var authorGrid = FindVisualDescendants<UniformGrid>(authorList).First();
            var authorScroll = FindVisualDescendants<ScrollViewer>(authorList).First();
            Check(authorList.Items.Count == 48 && authorGrid.Columns == 4 && authorScroll.ScrollableHeight > 0,
                "author-works grid uses the same four-column adjustable cards and scrolls independently");
            Check(((TextBlock)window.FindName("AuthorPageLabel")).Text == "1 / 3" &&
                  ((Button)window.FindName("AuthorNextPageButton")).IsEnabled &&
                  ((Button)window.FindName("AuthorLastPageButton")).IsEnabled &&
                  !((Button)window.FindName("AuthorFirstPageButton")).IsEnabled &&
                  ((TextBlock)window.FindName("AuthorVideosSummaryText")).Text.Contains("本页 48 部"),
                "author pagination remains available above its left-sidebar grid");
            var authorPagerBefore = ((FrameworkElement)window.FindName("AuthorPageLabel")).TranslatePoint(new Point(0, 0), root).Y;
            var authorBottomBefore = bottomRegion.TranslatePoint(new Point(0, 0), root).Y;
            authorScroll.ScrollToVerticalOffset(90);
            root.UpdateLayout();
            Check(authorScroll.VerticalOffset > 0 &&
                  Math.Abs(((FrameworkElement)window.FindName("AuthorPageLabel")).TranslatePoint(new Point(0, 0), root).Y - authorPagerBefore) < 0.5 &&
                  Math.Abs(bottomRegion.TranslatePoint(new Point(0, 0), root).Y - authorBottomBefore) < 0.5,
                "author scrolling moves only the left card grid; its pager and right-bottom tools stay fixed");
            authorScroll.ScrollToTop();
            root.UpdateLayout();
            Call(window, "SelectAllButton_OnClick", selectAllButton, new RoutedEventArgs());
            root.UpdateLayout();
            Check(authorList.SelectedItems.Count == 48 && selectionCount.Text == "已选 48 个" &&
                  downloadSelectedButton.IsEnabled,
                "select-all applies to the current author-works page without switching away or loading another detail");
            Call(window, "ClearVideoSelectionButton_OnClick", clearSelectionButton, new RoutedEventArgs());

            var browser = (UIElement)(window.FindName("InlinePlayerBrowser") ?? throw new InvalidOperationException("Inline WebView2 is missing."));
            var coverOverlay = (UIElement)window.FindName("CoverOverlay");
            var playButton = (Button)window.FindName("HeroPlayButton");
            Check(browser.GetType().Name == "WebView2" &&
                  browser.Visibility == Visibility.Collapsed &&
                  coverOverlay.Visibility == Visibility.Visible && playButton.IsEnabled,
                "right-top stage starts with cover/play affordance and collapsed inline WebView2");
            Call(window, "SetInlineStageMode", true);
            Check(browser.Visibility == Visibility.Visible && coverOverlay.Visibility == Visibility.Collapsed,
                "starting inline playback reveals the video and automatically hides the cover");
            Call(window, "StopInlinePlayback", false);
            Check(browser.Visibility == Visibility.Collapsed && coverOverlay.Visibility == Visibility.Visible,
                "stopping inline playback restores the cover to the shared stage");
            Call(window, "SetInlineStageMode", false);

            var heroCover = (Image)window.FindName("HeroCoverImage");
            heroCover.Source = MakeArtwork(1201, 1280, 720);
            ((UIElement)window.FindName("HeroCoverPlaceholder")).Visibility = Visibility.Collapsed;
            ((TextBlock)window.FindName("HeroMediaBadgeText")).Text = "封面预览 · 点击播放";
            tabs.SelectedItem = resultsTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            var previewSelectBox2 = FindNamedVisualDescendant<Border>(searchContainers[2]!, "SelectBox");
            Call(window, "VideoCardSelectBox_OnMouseLeftButtonDown", selectBox0!, NewMouseDownArgs());
            Call(window, "VideoCardSelectBox_OnMouseLeftButtonDown", previewSelectBox2!, NewMouseDownArgs());
            root.UpdateLayout();
            Check(searchContainers[0]!.IsSelected && searchContainers[2]!.IsSelected &&
                  selectionCount.Text == "已选 2 个" &&
                  selectTick0!.Visibility == Visibility.Visible,
                "preview fixture shows checked boxes and an active bulk-download button for two selected videos");
            Render(root, "artifacts/ui-redesign-related-light.png", 1464, 1200, () => Call(window, "UpdateInlineMediaStageSize"));
            Call(window, "ClearVideoSelectionButton_OnClick", clearSelectionButton, new RoutedEventArgs());

            AppTheme.Apply(Application.Current, "dark");
            tabs.SelectedItem = authorTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Render(root, "artifacts/ui-redesign-author-dark.png", 1464, 1200, () => Call(window, "UpdateInlineMediaStageSize"));

            AppTheme.Apply(Application.Current, "light");
            tabs.SelectedItem = resultsTab;
            ArrangeRoot(window, 1164, 1200);
            var minCards = Enumerable.Range(0, 4)
                .Select(index => (ListBoxItem?)results.ItemContainerGenerator.ContainerFromIndex(index))
                .ToList();
            var minPositions = minCards.Select(card => card?.TranslatePoint(new Point(0, 0), results)).ToList();
            var minResultsScroll = FindVisualDescendants<ScrollViewer>(results).First();
            Check(minCards.All(card => card is not null) &&
                  minPositions.All(position => position is not null) &&
                  minPositions.All(position => Math.Abs(position!.Value.Y - minPositions[0]!.Value.Y) < 0.5) &&
                  minPositions[3]!.Value.X > minPositions[2]!.Value.X &&
                  Math.Abs(minPositions[0]!.Value.X) <= 1 &&
                  Math.Abs((minPositions[3]!.Value.X + minCards[3]!.ActualWidth - minPositions[0]!.Value.X) - minResultsScroll.ViewportWidth) < 1.5,
                "minimum window width still shows four edge-to-edge search cards per row");
            Check(mediaStage.ActualWidth > 700 &&
                  Math.Abs(mediaStage.ActualWidth / mediaStage.ActualHeight - 16d / 9d) < 0.01,
                "minimum window size keeps the enlarged right-top stage at full width and 16:9");
            Render(root, "artifacts/ui-redesign-minimum-light.png", 1164, 1200, () => Call(window, "UpdateInlineMediaStageSize"));

            ArrangeRoot(window, defaultWidth, defaultHeight);
            slider.Value = 3;
            root.UpdateLayout();
            var resizedCard = (ListBoxItem)results.ItemContainerGenerator.ContainerFromIndex(0);
            var resizedGrid = FindVisualDescendants<UniformGrid>(results).First();
            Check(window.LeftVideoColumns == 3 &&
                  ((TextBlock)window.FindName("DensityValueText")).Text == "每行 3 个" &&
                  resizedGrid.Columns == 3 && resizedCard.ActualWidth > defaultCardWidth + 20,
                "dragging the bottom density value to three columns enlarges the cards and changes cards per row");
            Check(ReadSavedSettings().LeftVideoColumns == 3,
                "chosen card density is written automatically to persisted settings");
            tabs.SelectedItem = relatedTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Check(FindVisualDescendants<UniformGrid>(related).First().Columns == 3,
                "related-video cards in the left sidebar follow the same density adjustment");
            tabs.SelectedItem = authorTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Check(FindVisualDescendants<UniformGrid>(authorList).First().Columns == 3,
                "author-works cards in the left sidebar follow the same density adjustment");
            tabs.SelectedItem = resultsTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);

            leftColumn.Width = new GridLength(0.42, GridUnitType.Star);
            rightColumn.Width = new GridLength(0.58, GridUnitType.Star);
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Call(window, "WorkspaceColumnSplitter_OnDragCompleted", columnSplitter, new DragCompletedEventArgs(0, 0, false));
            root.UpdateLayout();
            var savedAfterColumns = ReadSavedSettings();
            Check(Math.Abs(savedAfterColumns.WorkspaceLeftRatio - 0.42) < 0.02,
                "finishing a left/right divider drag records the new width ratio automatically");

            topRow.Height = new GridLength(0.46, GridUnitType.Star);
            bottomRow.Height = new GridLength(0.54, GridUnitType.Star);
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Call(window, "RightRowSplitter_OnDragCompleted", rowSplitter, new DragCompletedEventArgs(0, 0, false));
            Call(window, "UpdateInlineMediaStageSize");
            root.UpdateLayout();
            var savedAfterRows = ReadSavedSettings();
            Check(Math.Abs(savedAfterRows.RightBottomRatio - 0.54) < 0.02,
                "finishing a top/bottom divider drag records the new height ratio automatically");
            Check(topScroll.ScrollableHeight > 0 &&
                  Math.Abs(mediaStage.ActualWidth / mediaStage.ActualHeight - 16d / 9d) < 0.01,
                "shrinking the top region enables its own scroll while the stage keeps its aspect ratio");
            var shrunkBottomY = bottomRegion.TranslatePoint(new Point(0, 0), root).Y;
            topScroll.ScrollToVerticalOffset(40);
            root.UpdateLayout();
            Check(topScroll.VerticalOffset > 0 &&
                  Math.Abs(bottomRegion.TranslatePoint(new Point(0, 0), root).Y - shrunkBottomY) < 0.5,
                "scrolling the resized top media/info region does not move the bottom sources/download region");
            topScroll.ScrollToTop();

            var reopened = new MainWindow();
            try
            {
                var reopenedSettings = (AppSettings)GetField(reopened, "_settings")!;
                var reopenedWorkspace = (Grid)((Grid)reopened.FindName("RootLayout")).Children[2];
                var reopenedLeftColumn = reopenedWorkspace.ColumnDefinitions[0];
                var reopenedBottomRow = ((Grid)reopened.FindName("InfoLayoutGrid")).RowDefinitions[2];
                Check(Math.Abs(reopenedSettings.WorkspaceLeftRatio - 0.42) < 0.02 &&
                      Math.Abs(reopenedSettings.RightBottomRatio - 0.54) < 0.02 &&
                      reopenedSettings.LeftVideoColumns == 3 &&
                      Math.Abs(reopenedLeftColumn.Width.Value - 0.42) < 0.02 &&
                      Math.Abs(reopenedBottomRow.Height.Value - 0.54) < 0.02 &&
                      ((Slider)reopened.FindName("DensitySlider")).Value == 3,
                    "a new window/startup restores column ratio, right-row ratio and card density from saved settings");
                ((IList)GetField(reopened, "_searchResults")!).Add(NewVideo(99, "[Reopen] 三列记忆", false, 77));
                ArrangeRoot(reopened, defaultWidth, defaultHeight);
                Check(FindVisualDescendants<UniformGrid>((ListBox)reopened.FindName("ResultsList")).First().Columns == 3,
                    "restored density is applied to the rendered search grid on the next startup");
            }
            finally
            {
                reopened.Close();
            }

            // Restore defaults in the fixture after verifying persistence; closing saves them for subsequent runs.
            slider.Value = 4;
            leftColumn.Width = new GridLength(0.32, GridUnitType.Star);
            rightColumn.Width = new GridLength(0.68, GridUnitType.Star);
            topRow.Height = new GridLength(0.84, GridUnitType.Star);
            bottomRow.Height = new GridLength(0.16, GridUnitType.Star);
            ArrangeRoot(window, defaultWidth, defaultHeight);
            Call(window, "WorkspaceColumnSplitter_OnDragCompleted", columnSplitter, new DragCompletedEventArgs(0, 0, false));
            Call(window, "RightRowSplitter_OnDragCompleted", rowSplitter, new DragCompletedEventArgs(0, 0, false));
            root.UpdateLayout();

            tabs.SelectedItem = authorTab;
            ArrangeRoot(window, defaultWidth, defaultHeight);
            SetField(window, "_preserveAuthorPageForCurrentLoad", true);
            Call(window, "ResetDetailsView", "正在加载视频信息...");
            Check(authorList.Items.Count == 48 && ReferenceEquals(tabs.SelectedItem, authorTab),
                "opening another work from the author grid keeps the left author subpage and its cards");
            var nextWork = new VideoDetails
            {
                VideoId = "1031",
                Title = authorItems[0].Title,
                Url = authorItems[0].Url,
                AuthorName = "SampleAuthor",
                AuthorQueryName = "SampleAuthor",
                RelatedVideos = relatedItems,
                Sources = [new VideoSource { Quality = 1080, Type = "video/mp4", Url = "https://example.invalid/next.mp4" }]
            };
            Call(window, "ApplyVideoDetails", nextWork);
            Check(ReferenceEquals(tabs.SelectedItem, authorTab) && authorList.Items.Count == 48,
                "new details from an author work preserve the active left author page");
        }
        finally
        {
            window.Close();
        }
    }

    private static void ArrangeRoot(MainWindow window, double width, double height)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        Call(window, "UpdateInlineMediaStageSize");
        root.UpdateLayout();
    }

    private static AppSettings ReadSavedSettings() =>
        System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(Root, "settings.json")))!;

    private static MouseButtonEventArgs NewMouseDownArgs() =>
        new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent };

    private static VideoSummary NewVideo(int index, string title, bool downloaded, int hueOffset)
    {
        return new VideoSummary
        {
            VideoId = (1000 + index).ToString(),
            Title = title,
            Url = $"https://example.invalid/watch?v={1000 + index}",
            CoverUrl = String.Empty,
            Duration = $"{12 + index % 20}:{(index * 7) % 60:00}",
            IsDownloaded = downloaded,
            CoverImage = MakeArtwork(index, 408, 230, hueOffset)
        };
    }

    private static BitmapSource MakeArtwork(int seed, int width, int height, int hueOffset = 0)
    {
        var hue = (seed * 47 + hueOffset) % 360;
        var first = HsvToColor(hue, 0.52, 0.74);
        var second = HsvToColor((hue + 42) % 360, 0.66, 0.38);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var brush = new LinearGradientBrush(first, second, new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), null,
                new Point(width * (0.2 + (seed % 5) * 0.12), height * 0.38), width * 0.18, width * 0.18);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(45, 0, 0, 0)), null,
                new Point(width * 0.78, height * 0.68), width * 0.33, width * 0.26);
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)), null,
                Geometry.Parse($"M0,{height * 0.74} L{width * 0.34},{height * (0.42 + seed % 4 * 0.04)} L{width * 0.62},{height * 0.8} L{width},{height * 0.5} L{width},{height} L0,{height} Z"));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color HsvToColor(double hue, double saturation, double value)
    {
        var c = value * saturation;
        var x = c * (1 - Math.Abs((hue / 60d) % 2 - 1));
        var m = value - c;
        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x)
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    private static void Render(FrameworkElement element, string path, int width, int height, Action? afterArrange = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        afterArrange?.Invoke();
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static object? GetField(object instance, string name) =>
        instance.GetType().GetField(name, PrivateInstance)!.GetValue(instance);

    private static void SetField(object instance, string name, object? value) =>
        instance.GetType().GetField(name, PrivateInstance)!.SetValue(instance, value);

    private static object? Call(object instance, string name, params object?[] args) =>
        instance.GetType().GetMethods(PrivateInstance)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Invoke(instance, args);

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }
            foreach (var descendant in FindVisualDescendants<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static T? FindNamedVisualDescendant<T>(DependencyObject root, string name) where T : FrameworkElement =>
        FindVisualDescendants<T>(root).FirstOrDefault(element => element.Name == name);

    private static bool IsDescendantOf(DependencyObject? child, DependencyObject ancestor)
    {
        for (var current = child; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? child) where T : DependencyObject
    {
        for (var current = child is null ? null : VisualTreeHelper.GetParent(child); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("FAIL: " + message);
        }

        _passed++;
        Console.WriteLine("PASS: " + message);
    }
}
