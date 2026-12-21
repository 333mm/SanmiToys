using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SanmiToys.Core.Helpers;

namespace SanmiToys.Core.Services;

/// <summary>
/// マウス低レベルフック (WH_MOUSE_LL) で受信対象とするメッセージ種別のビットマスク。
/// 不要な高頻度 WM_MOUSEMOVE ディスパッチをスキップして CPU 負荷を削減します。
/// </summary>
[Flags]
public enum GlobalMouseMessageFilter
{
    None = 0,
    Move = 1 << 0,
    Buttons = 1 << 1,
    Wheel = 1 << 2,
    All = Move | Buttons | Wheel
}

/// <summary>
/// マウス低レベルフック (WH_MOUSE_LL) のイベントハンドラーデリゲート。
/// </summary>
/// <param name="msg">WM_MOUSEMOVE, WM_LBUTTONDOWN, WM_MOUSEWHEEL などのウィンドウメッセージ定数</param>
/// <param name="pt">画面絶対座標</param>
/// <param name="mouseData">マウスデータ（ホイール回転量など）</param>
/// <returns>イベントを消費（抑制）して後続・OSへの通知を止める場合は true。通常処理を継続する場合は false。</returns>
public delegate bool GlobalMouseHookHandler(int msg, NativeMethods.POINT pt, uint mouseData);

/// <summary>
/// アプリ全体で WH_MOUSE_LL フックを単一に集約管理し、OS ⇔ プロセス間のコンテキストスイッチを最小化するサービス。
/// </summary>
public sealed class GlobalMouseHookService
{
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private readonly record struct HandlerEntry(GlobalMouseHookHandler Handler, GlobalMouseMessageFilter Filter);

    private static readonly Lazy<GlobalMouseHookService> _instance = new(() => new GlobalMouseHookService());

    /// <summary>
    /// <see cref="GlobalMouseHookService"/> のシングルトンインスタンスを取得します。
    /// </summary>
    public static GlobalMouseHookService Instance => _instance.Value;

    private readonly object _lock = new();
    private readonly List<HandlerEntry> _handlers = new();
    private volatile HandlerEntry[] _snapshot = [];
    private volatile GlobalMouseMessageFilter _combinedFilter = GlobalMouseMessageFilter.None;
    private IntPtr _hookId = IntPtr.Zero;
    private NativeMethods.LowLevelMouseProc? _proc;

    /// <summary>
    /// OSレベルのマウスフックが現在アクティブかどうかを取得します。
    /// </summary>
    public bool IsHookActive
    {
        get
        {
            lock (_lock)
            {
                return _hookId != IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// マウスイベントハンドラーを登録します。最初のハンドラー登録時に自動的に OS フックを開始します。
    /// </summary>
    /// <param name="handler">登録するハンドラー</param>
    public void RegisterHandler(GlobalMouseHookHandler handler)
        => RegisterHandler(handler, GlobalMouseMessageFilter.All);

    /// <summary>
    /// メッセージフィルタ付きでマウスイベントハンドラーを登録します。
    /// </summary>
    public void RegisterHandler(GlobalMouseHookHandler handler, GlobalMouseMessageFilter filter)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));

        lock (_lock)
        {
            int existingIdx = _handlers.FindIndex(e => e.Handler == handler);
            if (existingIdx >= 0)
            {
                _handlers[existingIdx] = new HandlerEntry(handler, filter);
            }
            else
            {
                _handlers.Add(new HandlerEntry(handler, filter));
            }
            RebuildSnapshotLocked();
            EnsureHookStarted();
        }
    }

    /// <summary>
    /// マウスイベントハンドラーを解除します。全ハンドラー解除時に自動的に OS フックを解放します。
    /// </summary>
    /// <param name="handler">解除するハンドラー</param>
    public void UnregisterHandler(GlobalMouseHookHandler handler)
    {
        if (handler == null) return;

        lock (_lock)
        {
            int removed = _handlers.RemoveAll(e => e.Handler == handler);
            if (removed > 0)
            {
                RebuildSnapshotLocked();
            }
            if (_handlers.Count == 0)
            {
                EnsureHookStopped();
            }
        }
    }

    private void RebuildSnapshotLocked()
    {
        _snapshot = _handlers.ToArray();
        var combined = GlobalMouseMessageFilter.None;
        foreach (var entry in _snapshot)
        {
            combined |= entry.Filter;
        }
        _combinedFilter = combined;
    }

    private static GlobalMouseMessageFilter ClassifyMessage(int msg)
    {
        if (msg == WM_MOUSEMOVE) return GlobalMouseMessageFilter.Move;
        if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL) return GlobalMouseMessageFilter.Wheel;
        return GlobalMouseMessageFilter.Buttons;
    }

    private void EnsureHookStarted()
    {
        if (_hookId != IntPtr.Zero || _handlers.Count == 0) return;

        _proc = HookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        IntPtr hModule = curModule != null ? NativeMethods.GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
        _hookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _proc, hModule, 0);
    }

    private void EnsureHookStopped()
    {
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
            _proc = null;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var snapshot = _snapshot;
            if (snapshot.Length > 0)
            {
                int msg = wParam.ToInt32();
                var category = ClassifyMessage(msg);
                if ((_combinedFilter & category) != 0)
                {
                    // MSLLHOOKSTRUCT の先頭フィールド (pt.X, pt.Y, mouseData) を直接読み取り、PtrToStructure のオーバーヘッドを排除
                    var pt = new NativeMethods.POINT
                    {
                        X = Marshal.ReadInt32(lParam, 0),
                        Y = Marshal.ReadInt32(lParam, 4)
                    };
                    uint mouseData = unchecked((uint)Marshal.ReadInt32(lParam, 8));

                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        if ((snapshot[i].Filter & category) == 0) continue;

                        try
                        {
                            if (snapshot[i].Handler(msg, pt, mouseData))
                            {
                                return new IntPtr(1); // イベント消費
                            }
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("GlobalMouseHook", $"Handler error: {ex.Message}");
                        }
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }
}
