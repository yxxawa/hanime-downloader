using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// 封面缓存：内存 LRU + 磁盘缓存。
/// 1. 内存表与 LRU 链表在同一把锁内原子同步，失败条目不泄漏容量也不误删后续重试；
/// 2. 所有 IO/解码均脱离 UI 线程执行（ConfigureAwait(false)），不卡顿 WPF 界面；
/// 3. 磁盘缓存使用唯一临时文件写入并串行维护字节统计，确保 200MB 上限跨重启严格生效。
/// </summary>
public static class ThumbnailCacheService
{
    private static readonly HttpClient HttpClient = CreateHttpClient();
    private static readonly Dictionary<string, Lazy<Task<BitmapSource?>>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> LruOrder = new();
    private static readonly Dictionary<string, LinkedListNode<string>> LruNodes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object LruSync = new();
    private const int MaxCacheSize = 500;
    private static readonly SemaphoreSlim DownloadGate = new(8, 8);

    private static readonly string DiskCacheDirectory = Path.Combine(AppPaths.DataDirectory, "thumbcache");
    private static readonly object DiskCacheSync = new();
    private const long DiskCacheMaxBytes = 200L * 1024 * 1024;
    private static long _diskCacheBytes = -1;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 16
        })
        {
            Timeout = TimeSpan.FromSeconds(15),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        // 部分 CDN 会拒绝没有浏览器 UA 的请求，导致封面直接 403。
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserIdentity.DefaultUserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
        return client;
    }

    public static Task<BitmapSource?> GetAsync(string url, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Task.FromResult<BitmapSource?>(null);
        }

        var key = $"{decodePixelWidth}|{url}";
        Lazy<Task<BitmapSource?>> entry;
        lock (LruSync)
        {
            if (Cache.TryGetValue(key, out var existing))
            {
                TouchLocked(key);
                entry = existing;
            }
            else
            {
                Lazy<Task<BitmapSource?>>? created = null;
                created = new Lazy<Task<BitmapSource?>>(
                    () => LoadAsync(key, url, decodePixelWidth, created!),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                Cache[key] = created;
                TouchLocked(key);
                TrimMemoryCacheLocked();
                entry = created;
            }
        }

        return entry.Value;
    }

    private static void TouchLocked(string key)
    {
        if (LruNodes.TryGetValue(key, out var node))
        {
            if (!ReferenceEquals(LruOrder.Last, node))
            {
                LruOrder.Remove(node);
                LruOrder.AddLast(node);
            }

            return;
        }

        LruNodes[key] = LruOrder.AddLast(key);
    }

    private static void TrimMemoryCacheLocked()
    {
        while (LruOrder.Count > MaxCacheSize)
        {
            var first = LruOrder.First;
            if (first is null)
            {
                return;
            }

            var evictKey = first.Value;
            LruOrder.RemoveFirst();
            LruNodes.Remove(evictKey);
            Cache.Remove(evictKey);
        }
    }

    private static void RemoveFailedEntry(string key, Lazy<Task<BitmapSource?>> failedEntry)
    {
        lock (LruSync)
        {
            if (Cache.TryGetValue(key, out var current) && ReferenceEquals(current, failedEntry))
            {
                Cache.Remove(key);
                if (LruNodes.Remove(key, out var node))
                {
                    LruOrder.Remove(node);
                }
            }
        }
    }

    private static async Task<BitmapSource?> LoadAsync(
        string key,
        string url,
        int decodePixelWidth,
        Lazy<Task<BitmapSource?>> selfEntry)
    {
        await DownloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var bytes = await TryReadDiskCacheAsync(url).ConfigureAwait(false);
            if (bytes is null)
            {
                bytes = await HttpClient.GetByteArrayAsync(url).ConfigureAwait(false);
                await WriteDiskCacheAsync(url, bytes).ConfigureAwait(false);
            }

            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            // 失败不中毒缓存且同步清理 LRU，避免泄漏容量或误删后续重试项。
            RemoveFailedEntry(key, selfEntry);
            return null;
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    private static string GetDiskCachePath(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        return Path.Combine(DiskCacheDirectory, hash + ".img");
    }

    private static async Task<byte[]?> TryReadDiskCacheAsync(string url)
    {
        try
        {
            var path = GetDiskCachePath(url);
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return null;
            }

            try
            {
                // 更新访问时间，供磁盘清理按 LRU 淘汰。
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch
            {
                // 访问时间更新失败不影响读取。
            }

            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteDiskCacheAsync(string url, byte[] bytes)
    {
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(DiskCacheDirectory);
            var path = GetDiskCachePath(url);
            tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);

            long previousLength = 0;
            try
            {
                if (File.Exists(path))
                {
                    previousLength = new FileInfo(path).Length;
                }
            }
            catch
            {
                // 忽略旧文件长度读取失败。
            }

            File.Move(tmp, path, overwrite: true);
            tmp = null;
            RecordDiskWriteAndTrim(bytes.LongLength - previousLength);
        }
        catch
        {
            // 磁盘缓存失败不影响本次显示。
        }
        finally
        {
            if (tmp is not null)
            {
                try
                {
                    if (File.Exists(tmp))
                    {
                        File.Delete(tmp);
                    }
                }
                catch
                {
                    // 清理临时文件失败忽略。
                }
            }
        }
    }

    private static void RecordDiskWriteAndTrim(long byteDelta)
    {
        lock (DiskCacheSync)
        {
            try
            {
                if (_diskCacheBytes < 0)
                {
                    // 先扫描目录真实大小（已包含刚写入的新文件），再判断是否超限。
                    _diskCacheBytes = Directory.EnumerateFiles(DiskCacheDirectory, "*.img")
                        .Sum(file =>
                        {
                            try { return new FileInfo(file).Length; }
                            catch { return 0L; }
                        });
                }
                else
                {
                    _diskCacheBytes = Math.Max(0, _diskCacheBytes + byteDelta);
                }

                if (_diskCacheBytes <= DiskCacheMaxBytes)
                {
                    return;
                }

                foreach (var file in new DirectoryInfo(DiskCacheDirectory)
                             .EnumerateFiles("*.img")
                             .OrderBy(file => file.LastWriteTimeUtc)
                             .ToList())
                {
                    if (_diskCacheBytes <= DiskCacheMaxBytes * 8 / 10)
                    {
                        break;
                    }

                    try
                    {
                        var length = file.Length;
                        file.Delete();
                        _diskCacheBytes = Math.Max(0, _diskCacheBytes - length);
                    }
                    catch
                    {
                        // 单个文件删除失败继续处理下一个。
                    }
                }
            }
            catch
            {
                // 目录不可用时不清理。
            }
        }
    }
}
