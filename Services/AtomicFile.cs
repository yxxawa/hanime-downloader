using System.IO;
using System.Text;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// 原子文件写入：先写唯一临时文件并刷盘再重命名，避免中途崩溃/断电截断目标文件。
/// 同一路径的并发写入用引用计数信号量串行化，空闲后自动回收，避免长期运行泄漏句柄。
/// </summary>
public static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly object GateSync = new();
    private static readonly Dictionary<string, GateEntry> PathGates = new(StringComparer.OrdinalIgnoreCase);

    private sealed class GateEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    public static async Task WriteAllTextAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        var entry = AcquireGate(fullPath);
        try
        {
            // 同一路径也可能从 WPF Closing 同步保存。持锁期间不能依赖 UI 线程继续执行。
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureParentDirectory(fullPath);
                var tmp = CreateTempPath(fullPath);
                try
                {
                    await WriteTempFileAsync(tmp, content, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(tmp, fullPath, overwrite: true);
                }
                catch
                {
                    TryDelete(tmp);
                    throw;
                }
            }
            finally
            {
                entry.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseGate(fullPath, entry);
        }
    }

    public static void WriteAllText(string path, string content)
    {
        var fullPath = Path.GetFullPath(path);
        var entry = AcquireGate(fullPath);
        try
        {
            entry.Semaphore.Wait();
            try
            {
                EnsureParentDirectory(fullPath);
                var tmp = CreateTempPath(fullPath);
                try
                {
                    WriteTempFile(tmp, content);
                    File.Move(tmp, fullPath, overwrite: true);
                }
                catch
                {
                    TryDelete(tmp);
                    throw;
                }
            }
            finally
            {
                entry.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseGate(fullPath, entry);
        }
    }

    private static GateEntry AcquireGate(string fullPath)
    {
        lock (GateSync)
        {
            if (!PathGates.TryGetValue(fullPath, out var entry))
            {
                entry = new GateEntry();
                PathGates[fullPath] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private static void ReleaseGate(string fullPath, GateEntry entry)
    {
        var dispose = false;
        lock (GateSync)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0 && PathGates.TryGetValue(fullPath, out var current) && ReferenceEquals(current, entry))
            {
                PathGates.Remove(fullPath);
                dispose = true;
            }
        }

        if (dispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private static void EnsureParentDirectory(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static async Task WriteTempFileAsync(string tmpPath, string content, CancellationToken cancellationToken)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        await using var stream = new FileStream(
            tmpPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static void WriteTempFile(string tmpPath, string content)
    {
        var bytes = Utf8NoBom.GetBytes(content);
        using var stream = new FileStream(
            tmpPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: false);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    private static string CreateTempPath(string path) => path + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }
}
