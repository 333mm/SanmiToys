using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace SanmiToys.Modules.SnapTrans.Services;

/// <summary>
/// WPF の <see cref="System.Windows.Clipboard.SetText(string)"/> が行う OLE リトライ待機による
/// UI スレッドの一時フリーズを回避し、Win32 API 経由で高速・非ブロッキングにテキストをコピーするヘルパー。
/// </summary>
public static class FastClipboardHelper
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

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

    /// <summary>
    /// UI スレッドをブロックせずにテキストをクリップボードへ設定します。
    /// </summary>
    /// <param name="text">コピーする文字列</param>
    /// <returns>コピーに成功した場合は true</returns>
    public static Task<bool> SetTextAsync(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Task.FromResult(false);
        }

        // 先に1回だけ即座に試行（通常 1ms 未満で完了）。ロック競合時のみバックグラウンドで短時間リトライ。
        if (TrySetTextDirect(text))
        {
            return Task.FromResult(true);
        }

        return Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                await Task.Delay(8).ConfigureAwait(false);
                if (TrySetTextDirect(text))
                {
                    return true;
                }
            }
            return false;
        });
    }

    /// <summary>
    /// Win32 クリップボード API を直接呼び出して UTF-16 テキストを書き込みます（リトライ待機なし）。
    /// </summary>
    /// <param name="text">書き込むテキスト</param>
    /// <returns>成功した場合は true</returns>
    public static bool TrySetTextDirect(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        if (!OpenClipboard(IntPtr.Zero))
        {
            return false;
        }

        IntPtr hGlobal = IntPtr.Zero;
        try
        {
            if (!EmptyClipboard())
            {
                return false;
            }

            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
            if (hGlobal == IntPtr.Zero)
            {
                return false;
            }

            IntPtr lockedPtr = GlobalLock(hGlobal);
            if (lockedPtr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                Marshal.Copy(bytes, 0, lockedPtr, bytes.Length);
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
            {
                return false;
            }

            // SetClipboardData 成功後は OS がメモリ所有権を引き継ぐため解放しない
            hGlobal = IntPtr.Zero;
            return true;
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
            CloseClipboard();
        }
    }
}
