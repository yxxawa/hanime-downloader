using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using Hanime1Downloader.CSharp;
using Hanime1Downloader.CSharp.Models;
using Hanime1Downloader.CSharp.Services;
using Microsoft.Web.WebView2.Wpf;

internal static class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "hanime-inline-smoke-" + Guid.NewGuid().ToString("N"));

    [STAThread]
    private static int Main()
    {
        try
        {
            Directory.CreateDirectory(Root);
            IsolateAppStorage();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            LoadApplicationResources(app);
            var exitCode = 1;
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () =>
            {
                MainWindow? window = null;
                try
                {
                    window = new MainWindow
                    {
                        Left = -32000,
                        Top = -32000,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        ShowInTaskbar = false
                    };
                    // Avoid the normal startup network/update/session work: this smoke test exercises only the inline media stage.
                    var onLoadedMethod = typeof(MainWindow).GetMethods(PrivateInstance).Single(method =>
                        method.Name == "OnLoaded" &&
                        method.GetParameters().Length == 2 &&
                        method.GetParameters()[1].ParameterType == typeof(RoutedEventArgs));
                    var onLoaded = (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window, onLoadedMethod);
                    window.Loaded -= onLoaded;
                    window.Show();
                    await ((Task)Call(window, "InitializeInlineBrowserAsync")!).WaitAsync(TimeSpan.FromSeconds(30));
                    var browser = (WebView2)window.FindName("InlinePlayerBrowser");
                    Check(browser.CoreWebView2 is not null, "offscreen WPF host initializes the inline WebView2 runtime");
                    var core = browser.CoreWebView2 ?? throw new InvalidOperationException("Inline WebView2 did not initialize.");

                    var details = new VideoDetails
                    {
                        VideoId = "9001",
                        Title = "[SmokeTest] Inline player page",
                        Url = "https://example.invalid/watch?v=9001",
                        AuthorName = "SmokeTest",
                        AuthorQueryName = "SmokeTest",
                        CoverUrl = String.Empty,
                        RelatedVideos = [],
                        Sources = [new VideoSource { Quality = 1080, Type = "video/mp4", Url = "https://127.0.0.1:9/smoke-test.mp4" }]
                    };
                    Call(window, "ApplyVideoDetails", details);
                    await ((Task)Call(window, "PlayCurrentDetailsInlineAsync")!).WaitAsync(TimeSpan.FromSeconds(20));
                    var executed = false;
                    for (var attempt = 0; attempt < 20 && !executed; attempt++)
                    {
                        await Task.Delay(200);
                        executed = await core.ExecuteScriptAsync("document.getElementById('video') !== null") == "true";
                    }

                    var overlay = (UIElement)window.FindName("CoverOverlay");
                    Check(executed && overlay.Visibility == Visibility.Collapsed && browser.Visibility == Visibility.Visible,
                        "play action loads the player document in the right-top stage and hides the cover");
                    Check(await core.ExecuteScriptAsync("document.getElementById('fsBtn').style.display") == "\"none\"",
                        "inline player hides its fullscreen control instead of opening a separate window");

                    Call(window, "StopInlinePlayback", true);
                    Check(overlay.Visibility == Visibility.Visible && browser.Visibility == Visibility.Collapsed,
                        "stopping inline playback returns the stage to the cover layer");
                    window.Close();
                    window = null;
                    exitCode = 0;
                    Console.WriteLine("TOTAL: 3 inline WebView2 smoke assertions passed against an unreachable media URL (no live site request succeeded or was required).");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    try { window?.Close(); } catch { }
                }
                finally
                {
                    app.Shutdown();
                    Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
            return exitCode;
        }
        finally
        {
            try
            {
                if (Directory.Exists(Root))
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

    private static object? Call(object instance, string name, params object?[] args) =>
        instance.GetType().GetMethods(PrivateInstance)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Invoke(instance, args);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("FAIL: " + message);
        }

        Console.WriteLine("PASS: " + message);
    }
}
