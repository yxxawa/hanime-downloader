using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hanime1Downloader.CSharp.Models;

internal static partial class Program
{
    private static async Task CheckBulkSelectedQueueingAsync()
    {
        using var client = Client(_ => throw new InvalidOperationException("Bulk queueing test must not request media."));
        var window = Setup(client, 1, "bulk-selection");
        try
        {
            var settings = (AppSettings)Field(window, "_settings")!;
            settings.DefaultQuality = "lowest";
            var detailsA = new[]
            {
                Source("bulk-a", 480),
                Source("bulk-a", 720),
                Source("bulk-a", 1080)
            };
            var detailsB = new[]
            {
                Source("bulk-b", 360),
                Source("bulk-b", 1080),
                Source("bulk-b", 1440)
            };
            Cache(window, "bulk-a", detailsA);
            Cache(window, "bulk-b", detailsB);
            var normalLowest = (VideoSource?)Call(window, "SelectSourceByQuality", (IReadOnlyList<VideoSource>)detailsA, false);
            Check(normalLowest?.Quality == 480,
                "default quality preference still selects the lowest source for ordinary single-video queueing");

            var selection = new[] { Summary("bulk-a"), Summary("bulk-b") };
            await ((Task)Call(window, "QueueVideosForDownloadCoreAsync", selection, false, true)!).WaitAsync(TimeoutForTest);

            var queue = (IList)Field(window, "_downloadQueue")!;
            Check(queue.Count == 2 &&
                  queue.Cast<object>().Any(item => (int)Get(item, "Quality")! == 1080) &&
                  queue.Cast<object>().Any(item => (int)Get(item, "Quality")! == 1440),
                "bulk selected-video queueing adds every selected video and forces each task to its own highest available source");

            var tabs = (TabControl)window.FindName("LeftTabControl");
            tabs.SelectedIndex = 5;
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(1164, 1200));
            root.Arrange(new Rect(0, 0, 1164, 1200));
            root.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var queueList = (ListBox)window.FindName("DownloadQueueList");
            var first = (ListBoxItem?)queueList.ItemContainerGenerator.ContainerFromItem(queue[0]);
            var second = (ListBoxItem?)queueList.ItemContainerGenerator.ContainerFromItem(queue[1]);
            var firstHasQuality = first is not null && Descendants(first).OfType<TextBlock>().Any(text => text.Text == "清晰度：1080p");
            var secondHasQuality = second is not null && Descendants(second).OfType<TextBlock>().Any(text => text.Text == "清晰度：1440p");
            Check(firstHasQuality && secondHasQuality,
                "each queue card shows the selected highest-quality parameter directly below its title");
        }
        finally
        {
            window.Close();
        }
    }
}
