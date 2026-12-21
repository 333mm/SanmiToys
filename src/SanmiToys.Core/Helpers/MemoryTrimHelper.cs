using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SanmiToys.Core.Services;

namespace SanmiToys.Core.Helpers;

/// <summary>
/// バックグラウンド常駐アプリ向けの物理メモリ（Working Set）最適化ヘルパー。
/// </summary>
public static class MemoryTrimHelper
{
    private static volatile bool _isRealtimeAudioActive;
    private static readonly object _periodicLock = new();
    private static System.Threading.Timer? _periodicTrimTimer;

    /// <summary>
    /// 定期アイドルメモリトリムの既定間隔（30分）。
    /// </summary>
    public static readonly TimeSpan DefaultPeriodicTrimInterval = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 長時間常駐時のメモリ滞留を防ぐため、低頻度（既定 30 分）のバックグラウンド軽量トリムを開始します。
    /// マイクモニタリング等のリアルタイム音声処理稼働中は自動スキップされるため音途切れは発生しません。
    /// </summary>
    public static void StartPeriodicIdleTrim(TimeSpan? interval = null)
    {
        var period = interval ?? DefaultPeriodicTrimInterval;
        if (period < TimeSpan.FromMinutes(1)) period = TimeSpan.FromMinutes(1);

        lock (_periodicLock)
        {
            _periodicTrimTimer?.Dispose();
            _periodicTrimTimer = new System.Threading.Timer(_ =>
            {
                if (_isRealtimeAudioActive) return;
                TrimWorkingSet();
            }, null, period, period);
        }
    }

    /// <summary>
    /// 定期アイドルメモリトリムタイマーを停止します。
    /// </summary>
    public static void StopPeriodicIdleTrim()
    {
        lock (_periodicLock)
        {
            _periodicTrimTimer?.Dispose();
            _periodicTrimTimer = null;
        }
    }

    /// <summary>
    /// マイクモニタリング等のリアルタイム低遅延オーディオ処理が稼働中かどうかを示します。
    /// true の間はページフォルトやGC一時停止による音途切れを防ぐため、強制ワーキングセットトリムを抑止します。
    /// </summary>
    public static bool IsRealtimeAudioActive
    {
        get => _isRealtimeAudioActive;
        set => _isRealtimeAudioActive = value;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    /// <summary>
    /// 未使用メモリをガベージコレクションし、リアルタイム音声処理が非稼働の場合のみ OS にワーキングセットのトリムを要求します。
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            // リアルタイム音声モニタリング稼働中は、ページアウト（ハード/ソフトページフォルト）や
            // Stop-The-World GC による 10ms 周期オーディオバッファのアンダーラン（音途切れ）を防ぐためスキップ
            if (_isRealtimeAudioActive)
            {
                return;
            }

            // 1. 非ブロッキング最適化GCで不要なオブジェクトを回収（リアルタイムスレッドの停止を最小化）
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);

            if (_isRealtimeAudioActive)
            {
                return;
            }

            // 2. Win32 SetProcessWorkingSetSize(-1, -1) でワーキングセットをトリム
            using var curProcess = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(curProcess.Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MemoryTrimHelper", $"Trim working set error: {ex.Message}");
        }
    }

    /// <summary>
    /// 指定ミリ秒後にバックグラウンドで非同期にワーキングセットをトリムします。
    /// </summary>
    /// <param name="delayMs">トリム実行までの遅延時間（ミリ秒）</param>
    public static void TrimWorkingSetDelayed(int delayMs = 3000)
    {
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                TrimWorkingSet();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MemoryTrimHelper", $"Delayed trim error: {ex.Message}");
            }
        });
    }
}
