using System.Runtime.InteropServices;
using System.Text;

namespace Hanime1Downloader.CSharp.Services;

/// <summary>
/// 非阻塞 Win32 剪贴板写入工具：直接使用 CF_UNICODETEXT 在后台线程写入，
/// 彻底绕过 WPF Clipboard / OleFlushClipboard 在 WebView2 同线程 STA 下的 COM 死锁与卡顿，
/// 同时保证关闭窗口后剪贴板内容依然保留。
/// </summary>
public static class ClipboardHelper
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    public static Task<bool> TrySetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Task.FromResult(false);
        }

        return Task.Run(() => TrySetTextCore(text, cancellationToken), cancellationToken);
    }

    private static bool TrySetTextCore(string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        var hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
        if (hGlobal == IntPtr.Zero)
        {
            return false;
        }

        var ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        try
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        if (EmptyClipboard() && SetClipboardData(CfUnicodeText, hGlobal) != IntPtr.Zero)
                        {
                            // 成功移交给系统管理，不可再 GlobalFree。
                            hGlobal = IntPtr.Zero;
                            return true;
                        }
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }

                Thread.Sleep(15);
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hGlobal != IntPtr.Zero)
            {
                GlobalFree(hGlobal);
            }
        }
    }
}
