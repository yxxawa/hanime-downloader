using System.IO;
using System.Net;
using System.Windows.Controls;
using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;

internal static partial class Program
{
    private static async Task CheckStartupHandoffAsync()
    {
        const string host = "startup-handoff.example.invalid";
        var startup = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        using var http = Client(request =>
        {
            sent++;
            return request.Headers.Range is not null ? Partial(0, [1], 2) : Response(HttpStatusCode.OK, Bytes("OK"));
        });
        var window = Setup(http, 1, "startup-handoff");
        var settings = (AppSettings)Field(window, "_settings")!;
        settings.SiteHost = host;
        var appStartup = (CancellationTokenSource)Field(window, "_startupSessionCancellation")!;
        var cache = AppPaths.CookieCacheFile(host);
        File.WriteAllText(cache, "[]"); // Only mark a previous run in the isolated test directory.
        SetField(window, "_startupSessionTask", startup.Task);
        var source = Source("201");
        Cache(window, "201", source);
        var item = Enqueue(window, "201", source);
        var search = (Task)Call(window, "SearchAsync", 1, false)!;
        try
        {
            Check(!appStartup.IsCancellationRequested && !search.IsCompleted,
                "search during restart waits for the existing startup task without canceling it");
            Call(window, "CancelPendingSearch");
            await search.WaitAsync(TimeoutForTest);
            Check(!appStartup.IsCancellationRequested && !startup.Task.IsCompleted,
                "canceling a search only releases that search, leaving startup available to the queue");

            var details = (Task<VideoDetails?>)Call(window, "LoadQueueEnqueueDetailsAsync", "201", host)!;
            var queue = Start(window);
            await Task.Yield();
            Check(!details.IsCompleted && !queue.IsCompleted && sent == 0 && Get(item, "IsDownloading") is false,
                "queue and detail requests do not race ahead of startup restoration");
            Call(window, "RequestQueuePause");
            await queue.WaitAsync(TimeoutForTest);
            Check(!startup.Task.IsCompleted && !details.IsCompleted && !appStartup.IsCancellationRequested &&
                  Field(window, "_isDownloadingQueue") is false && sent == 0,
                "the queue can be paused while another caller continues waiting for startup");

            var resumed = Start(window);
            startup.SetResult("ready");
            await resumed.WaitAsync(TimeoutForTest);
            Check((await details.WaitAsync(TimeoutForTest))?.VideoId == "201" &&
                  Get(item, "QueueState")?.ToString() == "Completed" && sent == 2 && Field(window, "_sessionVerification") is null,
                "startup completion releases queued work once without opening verification");

            var importing = Signal();
            SetField(window, "_cachedCookieImportTask", importing.Task);
            var later = (Task<VideoDetails?>)Call(window, "LoadQueueEnqueueDetailsAsync", "201", host)!;
            Check(!later.IsCompleted, "site-switch initialization precedes the next detail request");
            importing.SetResult();
            await later.WaitAsync(TimeoutForTest);
        }
        finally
        {
            Call(window, "CancelPendingSearch");
            startup.TrySetResult("done");
            await search.WaitAsync(TimeoutForTest);
            window.Close();
        }
    }
}
