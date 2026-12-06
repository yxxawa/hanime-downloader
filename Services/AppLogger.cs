using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace Hanime1Downloader.CSharp.Services;

public static class AppLogger
{
    /// <summary>Debug 写常规日志；Release 默认关闭，可显式启用 Cloudflare 耗时诊断。</summary>
#if DEBUG
    private static readonly bool FileLoggingEnabled = true;
#else
    private static readonly bool FileLoggingEnabled = false;
#endif

    internal static bool IsCloudflareTimingEnabled { get; } = FileLoggingEnabled ||
        string.Equals(Environment.GetEnvironmentVariable("HANIME_CF_TIMING"), "1", StringComparison.Ordinal);

    private static readonly string AppLogPath = AppPaths.LogFile;
    private static readonly object SyncRoot = new();
    private static long _currentLogSize = -1;
    private static readonly ConcurrentDictionary<string, DateTime> LastMessageTimes = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> TimingQueue = new();
    private static int _timingDrainActive;

    internal static void CloudflareTiming(string message)
    {
        if (!IsCloudflareTimingEnabled)
        {
            return;
        }

        // 在调用线程即刻捕获时间戳并按 FIFO 顺序串行落盘，防止乱序。
        var line = FormatLine(DateTime.Now, "INFO", "cf-timing", message, null);
        TimingQueue.Enqueue(line);
        if (Interlocked.CompareExchange(ref _timingDrainActive, 1, 0) == 0)
        {
            _ = Task.Run(DrainTimingQueue);
        }
    }

    public static void Info(string category, string message)
    {
        Write("INFO", category, message, null);
    }

    public static void InfoThrottled(string category, string message, TimeSpan interval)
    {
        if (!FileLoggingEnabled)
        {
            return;
        }

        if (!ShouldWrite(category, message, interval))
        {
            return;
        }

        Write("INFO", category, message, null);
    }

    public static void Error(string category, string message, Exception? exception = null)
    {
        // 异常/错误日志在 Release 下同样落盘（带 5MB 自动轮转），便于排查线上故障。
        Write("ERROR", category, message, exception, enabled: true);
    }

    private static bool ShouldWrite(string category, string message, TimeSpan interval)
    {
        var key = $"{category}|{message}";
        var now = DateTime.UtcNow;
        if (LastMessageTimes.Count > 3000)
        {
            // 防止带唯一操作编号的消息（如 [cfrecover-000123]）无限增长。
            LastMessageTimes.Clear();
        }

        var last = LastMessageTimes.GetOrAdd(key, DateTime.MinValue);
        if (now - last < interval)
        {
            return false;
        }

        LastMessageTimes[key] = now;
        return true;
    }

    private static void DrainTimingQueue()
    {
        try
        {
            while (true)
            {
                while (TimingQueue.TryDequeue(out var line))
                {
                    WriteFormattedLine(line);
                }

                Interlocked.Exchange(ref _timingDrainActive, 0);
                if (TimingQueue.IsEmpty || Interlocked.CompareExchange(ref _timingDrainActive, 1, 0) != 0)
                {
                    return;
                }
            }
        }
        catch
        {
            Interlocked.Exchange(ref _timingDrainActive, 0);
        }
    }

    private static string FormatLine(DateTime timestamp, string level, string category, string message, Exception? exception)
    {
        var text = $"[{timestamp:yyyy/MM/dd HH:mm:ss}] [{level}] [{category}] {message}{Environment.NewLine}";
        if (exception is not null)
        {
            text += exception + Environment.NewLine;
        }

        return text + Environment.NewLine;
    }

    private static void Write(string level, string category, string message, Exception? exception, bool enabled = false)
    {
        if (!FileLoggingEnabled && !enabled)
        {
            return;
        }

        WriteFormattedLine(FormatLine(DateTime.Now, level, category, message, exception));
    }

    private static void WriteFormattedLine(string payload)
    {
        try
        {
            var payloadBytes = Encoding.UTF8.GetByteCount(payload);
            lock (SyncRoot)
            {
                if (_currentLogSize < 0)
                {
                    _currentLogSize = File.Exists(AppLogPath) ? new FileInfo(AppLogPath).Length : 0;
                }

                if (_currentLogSize > 5 * 1024 * 1024)
                {
                    // 日志轮转：超过 5MB 重建，防止无限增长。
                    File.Delete(AppLogPath);
                    _currentLogSize = 0;
                }

                File.AppendAllText(AppLogPath, payload, Encoding.UTF8);
                _currentLogSize += payloadBytes;
            }
        }
        catch
        {
            // 日志写入失败（磁盘满/文件锁等）绝不能让应用崩溃。
        }
    }
}
