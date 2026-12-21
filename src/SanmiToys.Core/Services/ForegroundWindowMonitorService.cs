using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SanmiToys.Core.Services;

/// <summary>
/// アプリ全体で単一の WinEventHook (EVENT_SYSTEM_FOREGROUND) を共有し、
/// 前面ウィンドウ変化を各モジュールへ低負荷配信するサービス。
/// </summary>
public sealed class ForegroundWindowMonitorService
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private static readonly Lazy<ForegroundWindowMonitorService> _instance = new(() => new ForegroundWindowMonitorService());

    /// <summary>
    /// <see cref="ForegroundWindowMonitorService"/> のシングルトンインスタンスを取得します。
    /// </summary>
    public static ForegroundWindowMonitorService Instance => _instance.Value;

    private readonly object _lock = new();
    private readonly List<Action<IntPtr>> _subscribers = new();
    private volatile Action<IntPtr>[] _snapshot = [];
    private IntPtr _hookHandle = IntPtr.Zero;
    private WinEventDelegate? _hookDelegate;

    /// <summary>
    /// 現在の前面ウィンドウハンドルを返します。
    /// </summary>
    public IntPtr CurrentForegroundWindow => GetForegroundWindow();

    /// <summary>
    /// 前面ウィンドウ変更時のコールバックを登録します。初回登録時に自動的にフックを開始します。
    /// </summary>
    public void Subscribe(Action<IntPtr> handler)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        lock (_lock)
        {
            if (!_subscribers.Contains(handler))
            {
                _subscribers.Add(handler);
                _snapshot = _subscribers.ToArray();
            }
            EnsureHookStarted();
        }
    }

    /// <summary>
    /// 前面ウィンドウ変更時のコールバックを解除します。購読者が 0 になるとフックを解放します。
    /// </summary>
    public void Unsubscribe(Action<IntPtr> handler)
    {
        if (handler == null) return;
        lock (_lock)
        {
            if (_subscribers.Remove(handler))
            {
                _snapshot = _subscribers.ToArray();
            }
            if (_subscribers.Count == 0)
            {
                EnsureHookStopped();
            }
        }
    }

    private void EnsureHookStarted()
    {
        if (_hookHandle != IntPtr.Zero || _subscribers.Count == 0) return;
        _hookDelegate = OnWinEvent;
        _hookHandle = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _hookDelegate,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void EnsureHookStopped()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
            _hookDelegate = null;
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        var snapshot = _snapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i](hwnd);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ForegroundMonitor", $"Subscriber error: {ex.Message}");
            }
        }
    }
}
