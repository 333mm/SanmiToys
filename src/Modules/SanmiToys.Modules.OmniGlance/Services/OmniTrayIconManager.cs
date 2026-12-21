using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Helpers;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Services;

/// <summary>
/// タスクトレイ内にステータスアイコン（CPU/GPU使用率・温度・RAM使用率・各デバイスのバッテリー残量）を
/// 「種別アイコン」と「数値アイコン」の1組1セットとして分離表示・更新するマネージャー。
/// OmniGlance本体がOFFでも単独で動作する。
/// </summary>
public sealed class OmniTrayIconManager : IDisposable
{
    public const string KeyCpuUsage = "CpuUsage";
    public const string KeyCpuTemp = "CpuTemp";
    public const string KeyGpuUsage = "GpuUsage";
    public const string KeyGpuTemp = "GpuTemp";
    public const string KeyRamUsage = "RamUsage";
    public const string KeyPowerUsage = "PowerUsage";
    public const string KeyBattery = "Battery";
    public const string KeyBatteryPrefix = "Battery:";

    /// <summary>
    /// 指定されたメトリクスキーが正確なハードウェア実測のために管理者権限を推奨する項目かどうかを返します。
    /// </summary>
    internal static bool RequiresElevationForAccurateReading(string? orderKey)
    {
        return orderKey is KeyCpuTemp or KeyGpuTemp or KeyPowerUsage;
    }

    public static readonly string[] DefaultOrder =
    {
        KeyCpuUsage,
        KeyCpuTemp,
        KeyGpuUsage,
        KeyGpuTemp,
        KeyRamUsage,
        KeyPowerUsage,
        KeyBattery
    };

    #region Win32

    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 101;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpdata);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(
        [In] ref NOTIFYICONIDENTIFIER identifier,
        [Out] out RECT iconLocation);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, byte[]? lpvBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    #endregion

    internal enum TraySlotRole
    {
        Icon,
        Value
    }

    private sealed class TraySlot : IDisposable
    {
        public uint Id { get; }
        public bool IsAdded { get; set; }
        public IntPtr CurrentIcon { get; set; }
        public string LastRenderKey { get; set; } = string.Empty;
        public string LastTooltip { get; set; } = string.Empty;
        public string? BoundOrderKey { get; set; }
        public TraySlotRole BoundRole { get; set; }

        public TraySlot(uint id, TraySlotRole initialRole)
        {
            Id = id;
            BoundRole = initialRole;
        }

        public void Dispose()
        {
            if (CurrentIcon != IntPtr.Zero)
            {
                DestroyIcon(CurrentIcon);
                CurrentIcon = IntPtr.Zero;
            }
        }
    }

    private sealed class PositionSlotPair : IDisposable
    {
        public int RightIndex { get; }
        public TraySlot IconSlot { get; }
        public TraySlot ValueSlot { get; }

        public PositionSlotPair(int rightIndex, uint iconId, uint valueId)
        {
            RightIndex = rightIndex;
            IconSlot = new TraySlot(iconId, TraySlotRole.Icon);
            ValueSlot = new TraySlot(valueId, TraySlotRole.Value);
        }

        public void Dispose()
        {
            IconSlot.Dispose();
            ValueSlot.Dispose();
        }
    }

    private const uint BasePositionSlotId = 4501;

    private readonly Func<OmniGlanceSettings> _getSettings;
    private readonly Action<OmniGlanceSettings> _saveSettings;
    private readonly Action<OmniGlanceSettings> _saveSettingsQuiet;
    private readonly PerformanceMonitorService _perfService;
    private readonly BatteryMonitorService _batteryService;
    private readonly OmniMetricHistoryService _historyService;
    private readonly Action<string>? _navigateAction;
    private readonly Action? _onTraySettingsChanged;

    // 右端 (index 0) から左方向 (index 1, 2, ...) へ確保される物理スロットプール。
    // 実画面座標を Shell_NotifyIconGetRect で取得して左→右順に (Icon, Value) の役割を動的に割り当てることで、
    // Windows 11 側でアイコンの並び順が入れ替わったり D&D された場合でも常に [アイコン][数字] の並びを厳守する。
    private readonly List<PositionSlotPair> _positionSlots = new();
    private readonly List<string> _activeOrderedKeys = new();
    private readonly List<TraySlot> _lastPhysicalOrderedSlots = new();
    private int _activeSlotCount;

    private HwndSource? _messageWindow;
    private DispatcherTimer? _updateTimer;
    private DispatcherTimer? _postAddLayoutCheckTimer;
    private DateTime _lastHoverLayoutCheckUtc = DateTime.MinValue;
    private uint _taskbarCreatedMsg;
    private bool _isRunning;
    private bool _isPaused;
    private bool _disposed;
    private string _lastOrderSignature = string.Empty;
    private string _lastBatterySetSignature = string.Empty;
    private bool _hasPendingSlotRetry;

    /// <summary>
    /// テスト用フック: Shell_NotifyIcon の実行を差し替えて失敗・復旧パスを検証可能にします。
    /// </summary>
    internal Func<uint, uint, bool>? ShellNotifyOverride { get; set; }

    /// <summary>
    /// テスト用フック: Shell_NotifyIconGetRect の戻り矩形を差し替えて物理配置ベースの自動整列を検証可能にします。
    /// </summary>
    internal Func<uint, (int Left, int Top, int Right, int Bottom)?>? ShellGetRectOverride { get; set; }

    /// <summary>
    /// テスト用フラグ: Application.Current の Dispatcher を経由せず現在の STA スレッドで直接実行します。
    /// </summary>
    internal bool RunOnCurrentThreadForTest { get; set; }

    /// <summary>
    /// テスト用フック: トレイアイコン左クリック時のグラフポップアップ表示処理を差し替えて検証可能にします。
    /// </summary>
    internal Action<string>? MetricGraphClickOverride { get; set; }

    private bool InvokeShellNotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpdata)
    {
        if (ShellNotifyOverride != null)
        {
            return ShellNotifyOverride(dwMessage, lpdata.uID);
        }
        return Shell_NotifyIcon(dwMessage, ref lpdata);
    }

    public OmniTrayIconManager(
        Func<OmniGlanceSettings> getSettings,
        Action<OmniGlanceSettings> saveSettings,
        PerformanceMonitorService perfService,
        BatteryMonitorService batteryService,
        Action<string>? navigateAction = null,
        Action? onTraySettingsChanged = null,
        OmniMetricHistoryService? historyService = null,
        Action<OmniGlanceSettings>? saveSettingsQuiet = null)
    {
        _getSettings = getSettings;
        _saveSettings = saveSettings;
        _saveSettingsQuiet = saveSettingsQuiet ?? saveSettings;
        _perfService = perfService;
        _batteryService = batteryService;
        _historyService = historyService ?? new OmniMetricHistoryService();
        _navigateAction = navigateAction;
        _onTraySettingsChanged = onTraySettingsChanged;
    }

    public bool IsRunning => _isRunning;

    public void Start()
    {
        if (_disposed) return;

        EnsureOnUi(() =>
        {
            if (!_isRunning)
            {
                EnsureMessageWindow();
                _isRunning = true;

                _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                _updateTimer.Tick += (_, _) => UpdateAllIcons();
                _updateTimer.Start();
            }

            SyncSlotsWithSettings(forceRebuild: false);
            UpdateAllIcons();
        });
    }

    internal int IconRenderCountForTest { get; private set; }
    internal int TooltipOnlyUpdateCountForTest { get; private set; }

    /// <summary>
    /// 画面ロック・モニター消灯時などにトレイ更新タイマーを一時停止／再開します。
    /// </summary>
    public void SetPaused(bool paused)
    {
        EnsureOnUi(() =>
        {
            if (_isPaused == paused) return;
            _isPaused = paused;
            if (!_isRunning || _updateTimer == null) return;

            if (paused)
            {
                _updateTimer.Stop();
            }
            else
            {
                _updateTimer.Start();
                UpdateAllIcons();
            }
        });
    }

    public void Stop()
    {
        EnsureOnUi(() =>
        {
            _isRunning = false;
            _updateTimer?.Stop();
            _updateTimer = null;
            _postAddLayoutCheckTimer?.Stop();
            _postAddLayoutCheckTimer = null;
            _lastOrderSignature = string.Empty;
            _lastBatterySetSignature = string.Empty;

            CloseMetricGraphPopup();
            RemoveAllTrayIcons();
        });
    }

    public void ApplySettings(bool forceRebuildOrder = false)
    {
        var settings = _getSettings();
        if (settings.IsEnabled && settings.EnableTrayIcons)
        {
            if (!_isRunning)
            {
                Start();
            }
            else
            {
                EnsureOnUi(() =>
                {
                    SyncSlotsWithSettings(forceRebuildOrder);
                    UpdateAllIcons();
                });
            }
        }
        else
        {
            if (_isRunning)
            {
                Stop();
            }
        }
    }

    private void EnsureMessageWindow()
    {
        if (_messageWindow != null) return;

        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

        var parameters = new HwndSourceParameters("OmniGlanceTrayMsgWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };
        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
        {
            if (_isRunning)
            {
                ResetAddedFlags();
                SyncSlotsWithSettings(forceRebuild: true);
                UpdateAllIcons();
            }
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            uint iconId = (uint)wParam.ToInt32();
            int mouseMsg = lParam.ToInt32() & 0xFFFF;

            if (mouseMsg == WM_MOUSEMOVE)
            {
                if (_isRunning && (DateTime.UtcNow - _lastHoverLayoutCheckUtc).TotalMilliseconds >= 200)
                {
                    _lastHoverLayoutCheckUtc = DateTime.UtcNow;
                    if (ApplyPhysicalSlotBindings())
                    {
                        UpdateAllIcons();
                    }
                }
                return IntPtr.Zero;
            }

            string? clickedOrderKey = FindOrderKeyBySlotId(iconId);
            if (clickedOrderKey != null)
            {
                if (mouseMsg == WM_LBUTTONUP)
                {
                    HandleTrayLeftClick(clickedOrderKey);
                }
                else if (mouseMsg == WM_LBUTTONDBLCLK)
                {
                    CloseMetricGraphPopup();
                    _navigateAction?.Invoke("OmniGlance");
                }
                else if (mouseMsg == WM_MBUTTONUP)
                {
                    ShowQuickReorderBar();
                }
                else if (mouseMsg == WM_RBUTTONUP)
                {
                    ShowTrayContextMenu(clickedOrderKey);
                }
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ResetAddedFlags()
    {
        foreach (var pair in _positionSlots)
        {
            pair.IconSlot.IsAdded = false;
            pair.IconSlot.LastRenderKey = string.Empty;
            pair.IconSlot.LastTooltip = string.Empty;
            pair.ValueSlot.IsAdded = false;
            pair.ValueSlot.LastRenderKey = string.Empty;
            pair.ValueSlot.LastTooltip = string.Empty;
        }
    }

    /// <summary>
    /// ドラッグ中のポインタ位置と各アイテムの配置範囲から、振動しない単調な挿入先インデックスを算出します。
    /// </summary>
    internal static int CalculateDragTargetIndex(
        int currentIndex,
        double pointerPos,
        IReadOnlyList<(double Start, double Length)> itemBounds)
    {
        if (itemBounds.Count <= 1 || currentIndex < 0 || currentIndex >= itemBounds.Count)
        {
            return currentIndex;
        }

        int targetIndex = 0;
        for (int i = 0; i < itemBounds.Count; i++)
        {
            if (i == currentIndex) continue;
            var (start, length) = itemBounds[i];
            double mid = start + (length / 2.0);
            if (pointerPos > mid)
            {
                targetIndex++;
            }
        }

        return Math.Clamp(targetIndex, 0, itemBounds.Count - 1);
    }

    /// <summary>
    /// 表示中アイテムの並び替え結果を既存の順序リストにマージし、一時的に未接続のバッテリーデバイスキー等の相対位置を保持します。
    /// </summary>
    internal static List<string> MergeReorderedKeys(
        IReadOnlyList<string>? existingOrder,
        IReadOnlyList<string> reorderedDisplayedKeys)
    {
        var dedupedDisplayed = new List<string>();
        var displayedSet = new HashSet<string>(StringComparer.Ordinal);
        bool hasSpecificBatteryKey = false;

        foreach (var key in reorderedDisplayedKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (displayedSet.Add(key))
            {
                dedupedDisplayed.Add(key);
                if (key.StartsWith(KeyBatteryPrefix, StringComparison.Ordinal))
                {
                    hasSpecificBatteryKey = true;
                }
            }
        }

        if (existingOrder == null || existingOrder.Count == 0)
        {
            return dedupedDisplayed;
        }

        var result = new List<string>(Math.Max(existingOrder.Count, dedupedDisplayed.Count));
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        int nextDisplayedIdx = 0;

        foreach (var existingKey in existingOrder)
        {
            if (string.IsNullOrWhiteSpace(existingKey)) continue;
            if (hasSpecificBatteryKey && existingKey == KeyBattery && !displayedSet.Contains(KeyBattery))
            {
                continue;
            }

            if (displayedSet.Contains(existingKey))
            {
                while (nextDisplayedIdx < dedupedDisplayed.Count && !emitted.Add(dedupedDisplayed[nextDisplayedIdx]))
                {
                    nextDisplayedIdx++;
                }

                if (nextDisplayedIdx < dedupedDisplayed.Count)
                {
                    result.Add(dedupedDisplayed[nextDisplayedIdx++]);
                }
            }
            else if (emitted.Add(existingKey))
            {
                result.Add(existingKey);
            }
        }

        while (nextDisplayedIdx < dedupedDisplayed.Count)
        {
            string remaining = dedupedDisplayed[nextDisplayedIdx++];
            if (emitted.Add(remaining))
            {
                result.Add(remaining);
            }
        }

        return result;
    }

    /// <summary>
    /// テスト用: 現在アクティブなスロットの割り当てを左から右の表示順で返します。
    /// </summary>
    internal IReadOnlyList<(uint IconId, uint ValueId, string BoundKey)> GetActiveSlotBindingsForTest()
    {
        var list = new List<(uint IconId, uint ValueId, string BoundKey)>(_activeSlotCount);
        for (int i = 0; i + 1 < _lastPhysicalOrderedSlots.Count; i += 2)
        {
            var leftSlot = _lastPhysicalOrderedSlots[i];
            var rightSlot = _lastPhysicalOrderedSlots[i + 1];
            list.Add((leftSlot.Id, rightSlot.Id, leftSlot.BoundOrderKey ?? string.Empty));
        }
        return list;
    }

    /// <summary>
    /// テスト用: 現在アクティブな各スロットの物理的な左→右順と (BoundKey, Role) を返します。
    /// </summary>
    internal IReadOnlyList<(uint SlotId, string BoundKey, TraySlotRole Role)> GetActiveSlotRolesForTest()
    {
        var list = new List<(uint SlotId, string BoundKey, TraySlotRole Role)>(_lastPhysicalOrderedSlots.Count);
        foreach (var slot in _lastPhysicalOrderedSlots)
        {
            list.Add((slot.Id, slot.BoundOrderKey ?? string.Empty, slot.BoundRole));
        }
        return list;
    }

    private (int Left, int Top, int Right, int Bottom)? TryGetSlotRect(uint slotId)
    {
        if (ShellGetRectOverride != null)
        {
            var mocked = ShellGetRectOverride(slotId);
            if (mocked is { } r && r.Right > r.Left && r.Bottom > r.Top)
            {
                return r;
            }
            return null;
        }

        if (ShellNotifyOverride != null || _messageWindow == null)
        {
            return null;
        }

        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _messageWindow.Handle,
            uID = slotId,
            guidItem = Guid.Empty
        };

        if (Shell_NotifyIconGetRect(ref id, out var rect) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return (rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        return null;
    }

    /// <summary>
    /// 各スロットの実画面矩形から物理的な左→右（縦タスクバー時は上→下）の並び順を解決します。
    /// オーバーフローシェブロン (^) に折り畳まれた重複矩形や矩形未取得のスロットは既定順で末尾に配置します。
    /// </summary>
    internal static List<uint> ResolvePhysicalSlotOrder(
        IReadOnlyList<(uint SlotId, (int Left, int Top, int Right, int Bottom)? Rect)> slotsInDefaultOrder)
    {
        if (slotsInDefaultOrder.Count <= 1)
        {
            return slotsInDefaultOrder.Select(s => s.SlotId).ToList();
        }

        // 複数スロットが完全一致の矩形を返す場合はオーバーフローボタン (^) に集約されているとみなす
        var rectCounts = new Dictionary<(int Left, int Top, int Right, int Bottom), int>();
        foreach (var (_, rect) in slotsInDefaultOrder)
        {
            if (rect is { } r)
            {
                rectCounts[r] = rectCounts.TryGetValue(r, out int c) ? c + 1 : 1;
            }
        }

        var located = new List<(uint SlotId, (int Left, int Top, int Right, int Bottom) Rect, int DefaultIdx)>();
        var overflow = new List<uint>();

        for (int i = 0; i < slotsInDefaultOrder.Count; i++)
        {
            var (slotId, rect) = slotsInDefaultOrder[i];
            if (rect is { } r && rectCounts[r] == 1)
            {
                located.Add((slotId, r, i));
            }
            else
            {
                overflow.Add(slotId);
            }
        }

        var result = new List<uint>(slotsInDefaultOrder.Count);

        if (located.Count >= 2)
        {
            double avgW = located.Average(x => (double)(x.Rect.Right - x.Rect.Left));
            double avgH = located.Average(x => (double)(x.Rect.Bottom - x.Rect.Top));
            int minLeft = located.Min(x => x.Rect.Left);
            int maxLeft = located.Max(x => x.Rect.Left);
            int minTop = located.Min(x => x.Rect.Top);
            int maxTop = located.Max(x => x.Rect.Top);

            bool isVerticalTaskbar = (maxLeft - minLeft) < Math.Max(8.0, avgW * 0.6)
                                     && (maxTop - minTop) >= Math.Max(8.0, avgH * 0.6);

            if (isVerticalTaskbar)
            {
                result.AddRange(located
                    .OrderBy(x => x.Rect.Top)
                    .ThenBy(x => x.Rect.Left)
                    .ThenBy(x => x.DefaultIdx)
                    .Select(x => x.SlotId));
            }
            else
            {
                // 水平バンド（タスクバー行とオーバーフローポップアップ行など）を分離して左→右順に整列
                double bandTolerance = Math.Max(16.0, avgH * 0.65);
                var bands = new List<List<(uint SlotId, (int Left, int Top, int Right, int Bottom) Rect, int DefaultIdx)>>();

                foreach (var item in located.OrderBy(x => (x.Rect.Top + x.Rect.Bottom) / 2.0))
                {
                    double centerY = (item.Rect.Top + item.Rect.Bottom) / 2.0;
                    var matchingBand = bands.FirstOrDefault(b =>
                    {
                        double bandCenterY = b.Average(e => (e.Rect.Top + e.Rect.Bottom) / 2.0);
                        return Math.Abs(centerY - bandCenterY) <= bandTolerance;
                    });

                    if (matchingBand != null)
                    {
                        matchingBand.Add(item);
                    }
                    else
                    {
                        bands.Add(new List<(uint, (int, int, int, int), int)> { item });
                    }
                }

                // 複数バンド時はタスクバー帯（上端タスクバーなら最上段、通常の下端タスクバーなら最下段）を先頭にする
                bool hasTopEdgeTaskbar = bands.Count > 1 && bands.Any(b => b.Min(e => e.Rect.Top) < 120);
                var orderedBands = hasTopEdgeTaskbar
                    ? bands.OrderBy(b => b.Average(e => (e.Rect.Top + e.Rect.Bottom) / 2.0)).ToList()
                    : bands.OrderByDescending(b => b.Average(e => (e.Rect.Top + e.Rect.Bottom) / 2.0)).ToList();

                foreach (var band in orderedBands)
                {
                    result.AddRange(band
                        .OrderBy(x => x.Rect.Left)
                        .ThenBy(x => x.Rect.Top)
                        .ThenBy(x => x.DefaultIdx)
                        .Select(x => x.SlotId));
                }
            }
        }
        else if (located.Count == 1)
        {
            result.Add(located[0].SlotId);
        }

        result.AddRange(overflow);
        return result;
    }

    /// <summary>
    /// 全アクティブスロットの実画面座標に基づいて左→右の (Icon, Value) ペア割り当てを更新します。
    /// 割り当てに変更があった場合は true を返します。
    /// </summary>
    private bool ApplyPhysicalSlotBindings()
    {
        if (_activeSlotCount <= 0 || _activeOrderedKeys.Count == 0)
        {
            _lastPhysicalOrderedSlots.Clear();
            return false;
        }

        var defaultSlots = new List<TraySlot>(_activeSlotCount * 2);
        var slotById = new Dictionary<uint, TraySlot>(_activeSlotCount * 2);
        var queryList = new List<(uint SlotId, (int Left, int Top, int Right, int Bottom)? Rect)>(_activeSlotCount * 2);

        for (int rightIdx = _activeSlotCount - 1; rightIdx >= 0; rightIdx--)
        {
            var pair = _positionSlots[rightIdx];
            defaultSlots.Add(pair.IconSlot);
            defaultSlots.Add(pair.ValueSlot);
            slotById[pair.IconSlot.Id] = pair.IconSlot;
            slotById[pair.ValueSlot.Id] = pair.ValueSlot;

            queryList.Add((pair.IconSlot.Id, pair.IconSlot.IsAdded ? TryGetSlotRect(pair.IconSlot.Id) : null));
            queryList.Add((pair.ValueSlot.Id, pair.ValueSlot.IsAdded ? TryGetSlotRect(pair.ValueSlot.Id) : null));
        }

        var orderedIds = ResolvePhysicalSlotOrder(queryList);
        _lastPhysicalOrderedSlots.Clear();

        bool changed = false;
        for (int i = 0; i < orderedIds.Count; i++)
        {
            if (!slotById.TryGetValue(orderedIds[i], out var slot)) continue;
            _lastPhysicalOrderedSlots.Add(slot);

            int metricIdx = i / 2;
            if (metricIdx >= _activeOrderedKeys.Count) continue;

            string targetKey = _activeOrderedKeys[metricIdx];
            var targetRole = (i % 2 == 0) ? TraySlotRole.Icon : TraySlotRole.Value;

            if (!string.Equals(slot.BoundOrderKey, targetKey, StringComparison.Ordinal) || slot.BoundRole != targetRole)
            {
                slot.BoundOrderKey = targetKey;
                slot.BoundRole = targetRole;
                slot.LastRenderKey = string.Empty;
                slot.LastTooltip = string.Empty;
                changed = true;
            }
        }

        return changed;
    }

    private void SchedulePostAddLayoutVerification()
    {
        if (RunOnCurrentThreadForTest) return;

        if (_postAddLayoutCheckTimer == null)
        {
            _postAddLayoutCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _postAddLayoutCheckTimer.Tick += (_, _) =>
            {
                _postAddLayoutCheckTimer?.Stop();
                if (_isRunning && ApplyPhysicalSlotBindings())
                {
                    UpdateAllIcons();
                }
            };
        }

        _postAddLayoutCheckTimer.Stop();
        _postAddLayoutCheckTimer.Start();
    }

    public static List<string> NormalizeOrder(List<string>? configured, IEnumerable<string>? batteryDeviceIds = null)
    {
        var baseKeys = new HashSet<string>(DefaultOrder, StringComparer.Ordinal);
        var activeBatIds = batteryDeviceIds != null
            ? new List<string>(batteryDeviceIds)
            : new List<string>();

        var result = new List<string>();
        if (configured != null)
        {
            foreach (var key in configured)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                if ((baseKeys.Contains(key) || key.StartsWith(KeyBatteryPrefix, StringComparison.Ordinal)) && !result.Contains(key))
                {
                    result.Add(key);
                }
            }
        }

        foreach (var key in DefaultOrder)
        {
            if (key == KeyBattery && activeBatIds.Count > 0) continue;
            if (!result.Contains(key))
            {
                result.Add(key);
            }
        }

        // 接続中のバッテリーデバイスのうち、まだ個別キーが登録されていないものを挿入
        var missingBatKeys = activeBatIds
            .Select(id => KeyBatteryPrefix + id)
            .Where(k => !result.Contains(k))
            .ToList();

        if (missingBatKeys.Count > 0)
        {
            int insertIdx = result.IndexOf(KeyBattery);
            if (insertIdx >= 0)
            {
                result.RemoveAt(insertIdx);
                result.InsertRange(insertIdx, missingBatKeys);
            }
            else
            {
                result.AddRange(missingBatKeys);
            }
        }
        else if (activeBatIds.Count > 0)
        {
            result.Remove(KeyBattery);
        }

        return result;
    }

    private List<DeviceBatteryInfo> GetEnabledBatteryDevices(OmniGlanceSettings settings)
    {
        return _batteryService.Devices
            .Where(d => d.IsConnected
                        && !settings.DisabledDeviceIds.Contains(d.Id)
                        && !settings.TrayHiddenBatteryIds.Contains(d.Id))
            .ToList();
    }

    private void SyncSlotsWithSettings(bool forceRebuild)
    {
        if (_messageWindow == null) return;

        var settings = _getSettings();
        var enabledBatteries = settings.EnableTrayIcons && settings.TrayShowBattery
            ? GetEnabledBatteryDevices(settings)
            : new List<DeviceBatteryInfo>();
        var order = NormalizeOrder(settings.TrayItemOrder, enabledBatteries.Select(d => d.Id));

        // 左から右に表示すべき有効キー一覧を構築
        var orderedKeys = new List<string>();
        if (settings.EnableTrayIcons)
        {
            foreach (var key in order)
            {
                if (!IsOrderKeyEnabled(settings, key, enabledBatteries)) continue;

                if (key == KeyBattery)
                {
                    foreach (var dev in enabledBatteries)
                    {
                        string batKey = KeyBatteryPrefix + dev.Id;
                        if (!orderedKeys.Contains(batKey, StringComparer.Ordinal))
                        {
                            orderedKeys.Add(batKey);
                        }
                    }
                }
                else if (!orderedKeys.Contains(key, StringComparer.Ordinal))
                {
                    orderedKeys.Add(key);
                }
            }
        }

        int desiredCount = orderedKeys.Count;
        string orderSig = string.Join(",", orderedKeys);
        string batSig = string.Join(",", enabledBatteries.Select(d => d.Id));

        // 余剰スロットのみ削除（既存スロットは物理位置を維持して削除・再追加しない）
        for (int i = desiredCount; i < _positionSlots.Count; i++)
        {
            var excess = _positionSlots[i];
            excess.IconSlot.BoundOrderKey = null;
            excess.ValueSlot.BoundOrderKey = null;
            if (excess.IconSlot.IsAdded) RemoveTrayIcon(excess.IconSlot); else excess.IconSlot.Dispose();
            if (excess.ValueSlot.IsAdded) RemoveTrayIcon(excess.ValueSlot); else excess.ValueSlot.Dispose();
        }

        // 不足スロットを右端基準で確保
        while (_positionSlots.Count < desiredCount)
        {
            int rightIdx = _positionSlots.Count;
            uint iconId = BasePositionSlotId + (uint)(rightIdx * 2);
            uint valId = BasePositionSlotId + (uint)(rightIdx * 2 + 1);
            _positionSlots.Add(new PositionSlotPair(rightIdx, iconId, valId));
        }

        // 新規スロットのみ (Value -> Icon) の順で NIM_ADD する
        bool anyAddFailed = false;
        bool addedAnyNew = false;
        for (int rightIdx = 0; rightIdx < desiredCount; rightIdx++)
        {
            var pair = _positionSlots[rightIdx];

            if (!pair.ValueSlot.IsAdded)
            {
                if (AddTrayIcon(pair.ValueSlot)) addedAnyNew = true;
                else anyAddFailed = true;
            }
            if (!pair.IconSlot.IsAdded)
            {
                if (AddTrayIcon(pair.IconSlot)) addedAnyNew = true;
                else anyAddFailed = true;
            }
        }

        _activeOrderedKeys.Clear();
        _activeOrderedKeys.AddRange(orderedKeys);
        _activeSlotCount = desiredCount;
        _hasPendingSlotRetry = anyAddFailed;
        _lastOrderSignature = orderSig;
        _lastBatterySetSignature = batSig;

        ApplyPhysicalSlotBindings();

        if (addedAnyNew)
        {
            SchedulePostAddLayoutVerification();
        }
    }

    private static bool IsOrderKeyEnabled(OmniGlanceSettings settings, string key, List<DeviceBatteryInfo> enabledBatteries)
    {
        if (key.StartsWith(KeyBatteryPrefix, StringComparison.Ordinal))
        {
            if (!settings.TrayShowBattery) return false;
            string devId = key[KeyBatteryPrefix.Length..];
            return enabledBatteries.Any(d => d.Id == devId);
        }
        return IsMetricEnabled(settings, key);
    }

    private static bool IsMetricEnabled(OmniGlanceSettings settings, string key)
    {
        return key switch
        {
            KeyCpuUsage => settings.TrayShowCpuUsage,
            KeyCpuTemp => settings.TrayShowCpuTemp,
            KeyGpuUsage => settings.TrayShowGpuUsage,
            KeyGpuTemp => settings.TrayShowGpuTemp,
            KeyRamUsage => settings.TrayShowRamUsage,
            KeyPowerUsage => settings.TrayShowPowerUsage,
            KeyBattery => settings.TrayShowBattery,
            _ => false
        };
    }

    private bool AddTrayIcon(TraySlot slot)
    {
        if (_messageWindow == null) return false;
        if (slot.IsAdded) return true;

        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _messageWindow.Handle,
            uID = slot.Id,
            uFlags = NIF_MESSAGE | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            szTip = "OmniGlance"
        };

        if (InvokeShellNotifyIcon(NIM_ADD, ref data))
        {
            slot.IsAdded = true;
            slot.LastRenderKey = string.Empty;
            return true;
        }
        return false;
    }

    private void RemoveTrayIcon(TraySlot slot)
    {
        if (_messageWindow == null || !slot.IsAdded) return;

        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _messageWindow.Handle,
            uID = slot.Id
        };
        InvokeShellNotifyIcon(NIM_DELETE, ref data);
        slot.IsAdded = false;
        slot.LastRenderKey = string.Empty;
        slot.LastTooltip = string.Empty;
        slot.Dispose();
    }

    private void RemoveAllTrayIcons()
    {
        foreach (var pair in _positionSlots)
        {
            pair.IconSlot.BoundOrderKey = null;
            pair.ValueSlot.BoundOrderKey = null;
            if (pair.IconSlot.IsAdded) RemoveTrayIcon(pair.IconSlot); else pair.IconSlot.Dispose();
            if (pair.ValueSlot.IsAdded) RemoveTrayIcon(pair.ValueSlot); else pair.ValueSlot.Dispose();
        }
        _activeSlotCount = 0;
        _activeOrderedKeys.Clear();
        _lastPhysicalOrderedSlots.Clear();
    }

    internal void UpdateAllIcons()
    {
        if (!_isRunning || _messageWindow == null) return;

        try
        {
            var settings = _getSettings();

            // 前回 NIM_ADD に失敗したスロットがある場合は自動再登録を試行
            if (_hasPendingSlotRetry)
            {
                SyncSlotsWithSettings(forceRebuild: false);
            }

            // 接続デバイスの変化を検出してスロットを同期
            if (settings.EnableTrayIcons && settings.TrayShowBattery)
            {
                string curBatSig = string.Join(",", GetEnabledBatteryDevices(settings).Select(d => d.Id));
                if (curBatSig != _lastBatterySetSignature)
                {
                    SyncSlotsWithSettings(forceRebuild: false);
                }
            }

            // Windows タスクバー上の実際の物理配置を再確認し、常に [アイコン][数字] のペア順を厳守
            ApplyPhysicalSlotBindings();

            bool isLight = IsLightTaskbar();
            Color fgColor = isLight ? Color.FromRgb(0x18, 0x18, 0x1B) : Colors.White;
            var perf = _perfService.PerformanceInfo;
            var enabledBatteries = GetEnabledBatteryDevices(settings);
            var batteryById = enabledBatteries.ToDictionary(d => d.Id, StringComparer.Ordinal);

            foreach (var slot in _lastPhysicalOrderedSlots)
            {
                if (!slot.IsAdded) continue;
                string? key = slot.BoundOrderKey;
                if (string.IsNullOrEmpty(key)) continue;

                if (key.StartsWith(KeyBatteryPrefix, StringComparison.Ordinal))
                {
                    string devId = key[KeyBatteryPrefix.Length..];
                    if (!batteryById.TryGetValue(devId, out var dev)) continue;

                    int lvl = Math.Clamp(dev.BatteryLevel, 0, 100);
                    Color numColor = dev.IsCharging ? Color.FromRgb(0x22, 0xC5, 0x5E)
                                   : lvl <= settings.CriticalBatteryThreshold ? Color.FromRgb(0xEF, 0x44, 0x44)
                                   : lvl <= settings.LowBatteryThreshold ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                                   : fgColor;

                    Color iconAccent = dev.IsCharging ? Color.FromRgb(0x22, 0xC5, 0x5E) : fgColor;
                    string tip = $"{dev.Name}: {lvl}%{(dev.IsCharging ? " ⚡" : "")}";

                    if (slot.BoundRole == TraySlotRole.Icon)
                    {
                        string iconKey = $"DBAT_{dev.Id}_{dev.Category}_{dev.IsCharging}_{isLight}_{iconAccent}";
                        if (slot.LastRenderKey != iconKey)
                        {
                            IconRenderCountForTest++;
                            IntPtr hIcon = RenderDeviceCategoryIcon(dev.Category, iconAccent, dev.IsCharging);
                            if (hIcon != IntPtr.Zero && UpdateTraySlotIcon(slot, hIcon, tip))
                            {
                                slot.LastRenderKey = iconKey;
                                slot.LastTooltip = tip;
                            }
                        }
                        else if (slot.LastTooltip != tip)
                        {
                            if (UpdateTraySlotTooltipOnly(slot, tip))
                            {
                                slot.LastTooltip = tip;
                            }
                        }
                    }
                    else
                    {
                        string valKey = $"VBAT_{dev.Id}_{lvl}_{isLight}_{numColor}";
                        if (slot.LastRenderKey != valKey)
                        {
                            IconRenderCountForTest++;
                            IntPtr hIcon = RenderValueIcon($"{lvl}", string.Empty, numColor);
                            if (hIcon != IntPtr.Zero && UpdateTraySlotIcon(slot, hIcon, tip))
                            {
                                slot.LastRenderKey = valKey;
                                slot.LastTooltip = tip;
                            }
                        }
                        else if (slot.LastTooltip != tip)
                        {
                            if (UpdateTraySlotTooltipOnly(slot, tip))
                            {
                                slot.LastTooltip = tip;
                            }
                        }
                    }
                }
                else
                {
                    var (numText, unitText, accentColor, tooltip, iconKey, valueKey) = BuildFixedMetricData(key, perf, settings, fgColor);

                    if (slot.BoundRole == TraySlotRole.Icon)
                    {
                        if (slot.LastRenderKey != iconKey)
                        {
                            IconRenderCountForTest++;
                            IntPtr hIcon = RenderFixedSymbolIcon(key, fgColor, accentColor);
                            if (hIcon != IntPtr.Zero && UpdateTraySlotIcon(slot, hIcon, tooltip))
                            {
                                slot.LastRenderKey = iconKey;
                                slot.LastTooltip = tooltip;
                            }
                        }
                        else if (slot.LastTooltip != tooltip)
                        {
                            if (UpdateTraySlotTooltipOnly(slot, tooltip))
                            {
                                slot.LastTooltip = tooltip;
                            }
                        }
                    }
                    else
                    {
                        if (slot.LastRenderKey != valueKey)
                        {
                            IconRenderCountForTest++;
                            IntPtr hIcon = RenderValueIcon(numText, string.Empty, accentColor);
                            if (hIcon != IntPtr.Zero && UpdateTraySlotIcon(slot, hIcon, tooltip))
                            {
                                slot.LastRenderKey = valueKey;
                                slot.LastTooltip = tooltip;
                            }
                        }
                        else if (slot.LastTooltip != tooltip)
                        {
                            if (UpdateTraySlotTooltipOnly(slot, tooltip))
                            {
                                slot.LastTooltip = tooltip;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OmniGlance", $"UpdateAllIcons error: {ex.Message}");
        }
    }

    private (string NumberText, string UnitText, Color ValueColor, string Tooltip, string IconKey, string ValueKey)
        BuildFixedMetricData(string key, SystemPerformanceInfo perf, OmniGlanceSettings settings, Color fgColor)
    {
        var loc = LocalizationService.Instance;

        switch (key)
        {
            case KeyCpuUsage:
            {
                int val = (int)Math.Clamp(Math.Round(perf.CpuUsage), 0, 100);
                Color color = val >= 90 ? Color.FromRgb(0xEF, 0x44, 0x44)
                            : val >= 70 ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                            : fgColor;
                string tip = $"CPU: {val}% ({Math.Round(perf.CpuTemperature)}℃)";
                return ($"{val}", "%", color, tip, $"ICPU_{fgColor}_{color}", $"VCPU_{val}_{color}");
            }
            case KeyCpuTemp:
            {
                int val = (int)Math.Clamp(Math.Round(perf.CpuTemperature), 0, 120);
                Color color = val >= settings.CpuTempAlertThreshold ? Color.FromRgb(0xEF, 0x44, 0x44)
                            : val >= Math.Max(60, settings.CpuTempAlertThreshold - 12) ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                            : fgColor;
                string est = perf.IsCpuTempEstimated ? $" {loc["OmniGlance_Sensor_EstimatedSuffix"]}" : string.Empty;
                string tip = $"{loc["OmniGlance_Tray_CpuTemp"]}: {val}℃{est} (CPU: {Math.Round(perf.CpuUsage)}%)";
                return ($"{val}", "℃", color, tip, $"ICPUT_{fgColor}_{color}", $"VCPUT_{val}_{color}");
            }
            case KeyGpuUsage:
            {
                int val = (int)Math.Clamp(Math.Round(perf.GpuUsage), 0, 100);
                Color color = val >= 90 ? Color.FromRgb(0xEF, 0x44, 0x44)
                            : val >= 70 ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                            : fgColor;
                string tip = $"GPU: {val}% ({Math.Round(perf.GpuTemperature)}℃)";
                return ($"{val}", "%", color, tip, $"IGPU_{fgColor}_{color}", $"VGPU_{val}_{color}");
            }
            case KeyGpuTemp:
            {
                int val = (int)Math.Clamp(Math.Round(perf.GpuTemperature), 0, 120);
                Color color = val >= settings.GpuTempAlertThreshold ? Color.FromRgb(0xEF, 0x44, 0x44)
                            : val >= Math.Max(60, settings.GpuTempAlertThreshold - 12) ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                            : fgColor;
                string est = perf.IsGpuTempEstimated ? $" {loc["OmniGlance_Sensor_EstimatedSuffix"]}" : string.Empty;
                string tip = $"{loc["OmniGlance_Tray_GpuTemp"]}: {val}℃{est} (GPU: {Math.Round(perf.GpuUsage)}%)";
                return ($"{val}", "℃", color, tip, $"IGPUT_{fgColor}_{color}", $"VGPUT_{val}_{color}");
            }
            case KeyPowerUsage:
            {
                int val = (int)Math.Clamp(Math.Round(perf.PowerUsageWatts), 0, 999);
                Color color = fgColor;
                string est = perf.IsEstimatedPower ? $" {loc["OmniGlance_Sensor_EstimatedSuffix"]}" : string.Empty;
                string tip = $"{loc["OmniGlance_Tray_PowerUsage"]}: {val}W{est} ({perf.PowerSourceText})";
                return ($"{val}", "W", color, tip, $"IPWR_{fgColor}", $"VPWR_{val}_{color}");
            }
            case KeyRamUsage:
            default:
            {
                int val = (int)Math.Clamp(Math.Round(perf.RamUsage), 0, 100);
                Color color = val >= settings.MemoryAlertThreshold ? Color.FromRgb(0xEF, 0x44, 0x44)
                            : val >= Math.Max(65, settings.MemoryAlertThreshold - 15) ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                            : fgColor;
                string tip = $"RAM: {val}% ({perf.UsedMemoryGb:F1} / {perf.TotalMemoryGb:F1} GB)";
                return ($"{val}", "%", color, tip, $"IRAM_{fgColor}_{color}", $"VRAM_{val}_{color}");
            }
        }
    }

    private bool UpdateTraySlotTooltipOnly(TraySlot slot, string tooltip)
    {
        if (_messageWindow == null || !slot.IsAdded)
        {
            return false;
        }

        string safeTip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _messageWindow.Handle,
            uID = slot.Id,
            uFlags = NIF_TIP,
            szTip = safeTip
        };

        bool updated = InvokeShellNotifyIcon(NIM_MODIFY, ref data);
        if (!updated && slot.CurrentIcon != IntPtr.Zero)
        {
            // Explorer 再構成等で NIM_MODIFY が失敗した場合、既存 HICON を再利用して NIM_ADD で即時自己修復
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            data.uCallbackMessage = WM_TRAYICON;
            data.hIcon = slot.CurrentIcon;
            updated = InvokeShellNotifyIcon(NIM_ADD, ref data);
        }

        if (updated)
        {
            TooltipOnlyUpdateCountForTest++;
            return true;
        }

        // NIM_MODIFY 失敗時は次回アイコンごと再描画・再登録させる
        slot.LastRenderKey = string.Empty;
        slot.LastTooltip = string.Empty;
        _hasPendingSlotRetry = true;
        return false;
    }

    private bool UpdateTraySlotIcon(TraySlot slot, IntPtr newIcon, string tooltip)
    {
        if (_messageWindow == null || !slot.IsAdded)
        {
            DestroyIcon(newIcon);
            return false;
        }

        string safeTip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _messageWindow.Handle,
            uID = slot.Id,
            uFlags = NIF_ICON | NIF_TIP,
            hIcon = newIcon,
            szTip = safeTip
        };

        bool updated = InvokeShellNotifyIcon(NIM_MODIFY, ref data);
        if (!updated)
        {
            // デバイス切断・接続時の Explorer 再構成等で NIM_MODIFY が失敗した場合、NIM_ADD で即時自己修復を試行
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            data.uCallbackMessage = WM_TRAYICON;
            updated = InvokeShellNotifyIcon(NIM_ADD, ref data);
        }

        if (!updated)
        {
            DestroyIcon(newIcon);
            slot.IsAdded = false;
            slot.LastRenderKey = string.Empty;
            slot.LastTooltip = string.Empty;
            _hasPendingSlotRetry = true;
            return false;
        }

        IntPtr oldIcon = slot.CurrentIcon;
        slot.CurrentIcon = newIcon;

        if (oldIcon != IntPtr.Zero && oldIcon != newIcon)
        {
            DestroyIcon(oldIcon);
        }
        return true;
    }

    private static readonly Typeface CachedValueNumTypeface = new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface CachedValueUnitTypeface = new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Rect> CachedRefBounds = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, SolidColorBrush> CachedBrushes = new();
    [ThreadStatic]
    private static byte[]? t_iconPixelBuffer;
    [ThreadStatic]
    private static RenderTargetBitmap? t_reusableRtb;
    [ThreadStatic]
    private static int t_reusableRtbSize;

    private static SolidColorBrush GetFrozenBrush(Color color)
    {
        uint key = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        return CachedBrushes.GetOrAdd(key, _ =>
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        });
    }

    private static Rect GetCachedRefBounds(string refSample, SolidColorBrush brush)
    {
        return CachedRefBounds.GetOrAdd(refSample, sample =>
        {
            var formatted = new FormattedText(
                sample,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                CachedValueNumTypeface,
                26.0,
                brush,
                1.0);
            return formatted.BuildGeometry(new Point(0, 0)).Bounds;
        });
    }

    private static bool IsLightTaskbar() => SystemThemeService.Instance.IsSystemLightTheme;

    internal static IntPtr RenderFixedSymbolIcon(string key, Color fgColor, Color accentColor)
    {
        const int size = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            OmniMetricIconFactory.DrawFixedSymbol(dc, key, fgColor, accentColor);
        }
        return CreateIconFromVisual(visual, size);
    }

    internal static IntPtr RenderDeviceCategoryIcon(DeviceCategory category, Color fgColor, bool isCharging)
    {
        const int size = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            OmniMetricIconFactory.DrawDeviceCategory(dc, category, fgColor, isCharging);
        }
        return CreateIconFromVisual(visual, size);
    }

    /// <summary>
    /// 数値アイコンを描画する（バーなし・透過背景・数字の大きさを統一して最大化＋℃/%単位付き）。
    /// </summary>
    internal static IntPtr RenderValueIcon(string numberText, string unitText, Color textColor)
    {
        const int size = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var numBrush = GetFrozenBrush(textColor);
            var unitColor = Color.FromArgb(205, textColor.R, textColor.G, textColor.B);
            var unitBrush = GetFrozenBrush(unitColor);

            // 等幅数字でモダンな Bahnschrift をキャッシュ再利用し、数字ごとにサイズや太さがブレないよう基準文字列で固定スケールを算出
            string refSample = numberText.Length >= 3 ? "888" : "88";
            var refBounds = GetCachedRefBounds(refSample, numBrush);

            var numFormatted = new FormattedText(
                numberText,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                CachedValueNumTypeface,
                26.0,
                numBrush,
                1.0);
            var numGeo = numFormatted.BuildGeometry(new Point(0, 0));
            var numBounds = numGeo.Bounds;
            if (numBounds.IsEmpty || numBounds.Width <= 0 || numBounds.Height <= 0 || refBounds.IsEmpty)
            {
                return IntPtr.Zero;
            }

            const double targetHeight = 25.5;

            if (string.IsNullOrEmpty(unitText))
            {
                double fixedScale = Math.Min(29.5 / refBounds.Width, targetHeight / refBounds.Height);
                double w = numBounds.Width * fixedScale;
                double refH = refBounds.Height * fixedScale;

                var tg = new TransformGroup();
                tg.Children.Add(new TranslateTransform(-numBounds.Left, -refBounds.Top));
                tg.Children.Add(new ScaleTransform(fixedScale, fixedScale));
                tg.Children.Add(new TranslateTransform((size - w) / 2.0, (size - refH) / 2.0));
                numGeo.Transform = tg;
                dc.DrawGeometry(numBrush, null, numGeo);
            }
            else
            {
                var unitFormatted = new FormattedText(
                    unitText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    CachedValueUnitTypeface,
                    14.0,
                    unitBrush,
                    1.0);
                var unitGeo = unitFormatted.BuildGeometry(new Point(0, 0));
                var unitBounds = unitGeo.Bounds;

                bool isThreeDigits = numberText.Length >= 3;
                double maxNumW = isThreeDigits ? 20.5 : 19.5;
                double maxUnitW = isThreeDigits ? 8.5 : 9.5;
                const double gap = 1.2;

                double fixedScale = Math.Min(maxNumW / refBounds.Width, 23.0 / refBounds.Height);
                double numW = numBounds.Width * fixedScale;
                double refH = refBounds.Height * fixedScale;

                double unitScale = unitBounds.Width > 0 && unitBounds.Height > 0
                    ? Math.Min(maxUnitW / unitBounds.Width, 12.0 / unitBounds.Height)
                    : 1.0;
                double unitW = unitBounds.Width * unitScale;
                double unitH = unitBounds.Height * unitScale;

                double totalW = numW + gap + unitW;
                double startX = Math.Max(0.5, (size - totalW) / 2.0);
                double numY = (size - refH) / 2.0;

                var numTg = new TransformGroup();
                numTg.Children.Add(new TranslateTransform(-numBounds.Left, -refBounds.Top));
                numTg.Children.Add(new ScaleTransform(fixedScale, fixedScale));
                numTg.Children.Add(new TranslateTransform(startX, numY));
                numGeo.Transform = numTg;
                dc.DrawGeometry(numBrush, null, numGeo);

                if (!unitBounds.IsEmpty && unitW > 0 && unitH > 0)
                {
                    double unitX = Math.Min(size - unitW - 0.5, startX + numW + gap);
                    double unitY = numY + refH - unitH;

                    var unitTg = new TransformGroup();
                    unitTg.Children.Add(new TranslateTransform(-unitBounds.Left, -unitBounds.Top));
                    unitTg.Children.Add(new ScaleTransform(unitScale, unitScale));
                    unitTg.Children.Add(new TranslateTransform(unitX, unitY));
                    unitGeo.Transform = unitTg;
                    dc.DrawGeometry(unitBrush, null, unitGeo);
                }
            }
        }

        return CreateIconFromVisual(visual, size);
    }

    private static void DrawCenteredText(DrawingContext dc, string text, double fontSize, Brush brush, double canvasWidth, double y)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            fontSize,
            brush,
            1.0);
        double x = (canvasWidth - formatted.Width) / 2.0;
        dc.DrawText(formatted, new Point(x, y));
    }

    private static IntPtr CreateIconFromVisual(DrawingVisual visual, int size)
    {
        // RenderTargetBitmap（DirectX/MIL サーフェス）を毎回 new するとアンマネージドメモリが
        // Gen2 GC まで蓄積し Private Memory 膨張の主因となるため、単一インスタンスを Clear() で再利用する
        if (t_reusableRtb == null || t_reusableRtbSize != size)
        {
            t_reusableRtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            t_reusableRtbSize = size;
        }
        else
        {
            t_reusableRtb.Clear();
        }
        t_reusableRtb.Render(visual);

        int byteCount = size * size * 4;
        if (t_iconPixelBuffer == null || t_iconPixelBuffer.Length < byteCount)
        {
            t_iconPixelBuffer = new byte[byteCount];
        }
        t_reusableRtb.CopyPixels(t_iconPixelBuffer, size * 4, 0);

        IntPtr hColor = CreateBitmap(size, size, 1, 32, t_iconPixelBuffer);
        IntPtr hMask = CreateBitmap(size, size, 1, 1, null);
        if (hColor == IntPtr.Zero || hMask == IntPtr.Zero)
        {
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
            return IntPtr.Zero;
        }

        try
        {
            var iconInfo = new ICONINFO
            {
                fIcon = true,
                hbmColor = hColor,
                hbmMask = hMask
            };
            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            DeleteObject(hColor);
            DeleteObject(hMask);
        }
    }

    private Views.TrayQuickReorderWindow? _quickReorderWindow;
    private Views.TrayMetricGraphPopupWindow? _graphPopupWindow;
    private string? _lastClosedGraphKey;
    private DateTime _lastGraphClosedUtc = DateTime.MinValue;

    internal void HandleTrayLeftClick(string orderKey)
    {
        if (string.IsNullOrWhiteSpace(orderKey)) return;

        if (MetricGraphClickOverride != null)
        {
            MetricGraphClickOverride(orderKey);
            return;
        }

        ToggleMetricGraphPopup(orderKey);
    }

    private void ToggleMetricGraphPopup(string orderKey)
    {
        EnsureOnUi(() =>
        {
            // 直前に Deactivated で閉じた同一アイコンの再クリックならトグル閉じとして再表示しない
            if (_graphPopupWindow == null
                && string.Equals(_lastClosedGraphKey, orderKey, StringComparison.Ordinal)
                && (DateTime.UtcNow - _lastGraphClosedUtc).TotalMilliseconds < 280)
            {
                _lastClosedGraphKey = null;
                return;
            }

            if (_graphPopupWindow != null)
            {
                if (string.Equals(_graphPopupWindow.MetricKey, orderKey, StringComparison.Ordinal))
                {
                    CloseMetricGraphPopup();
                    return;
                }

                _graphPopupWindow.SwitchMetric(orderKey);
                _graphPopupWindow.Activate();
                return;
            }

            var popup = new Views.TrayMetricGraphPopupWindow(
                orderKey,
                _getSettings,
                _perfService,
                _batteryService,
                _historyService,
                _navigateAction,
                _saveSettingsQuiet);
            popup.Closed += (_, _) =>
            {
                if (ReferenceEquals(_graphPopupWindow, popup))
                {
                    _lastClosedGraphKey = popup.MetricKey;
                    _lastGraphClosedUtc = DateTime.UtcNow;
                    _graphPopupWindow = null;
                }
            };
            _graphPopupWindow = popup;
            popup.Show();
            popup.Activate();
        });
    }

    private void CloseMetricGraphPopup()
    {
        EnsureOnUi(() =>
        {
            if (_graphPopupWindow == null) return;
            try
            {
                _graphPopupWindow.Close();
            }
            catch { }
            _graphPopupWindow = null;
        });
    }

    internal string? FindOrderKeyBySlotId(uint iconId)
    {
        foreach (var slot in _lastPhysicalOrderedSlots)
        {
            if (slot.Id == iconId)
            {
                return slot.BoundOrderKey;
            }
        }
        return null;
    }

    internal bool MoveSetInOrder(string orderKey, int delta)
    {
        var settings = _getSettings();
        var enabledBatteries = GetEnabledBatteryDevices(settings);
        var order = NormalizeOrder(settings.TrayItemOrder, enabledBatteries.Select(d => d.Id));

        // 現在表示中のキーのみで移動先を探す
        var visibleKeys = order.Where(k => IsOrderKeyEnabled(settings, k, enabledBatteries)).ToList();
        int visIdx = visibleKeys.IndexOf(orderKey);
        if (visIdx < 0) return false;

        int targetVisIdx = visIdx + delta;
        if (targetVisIdx < 0 || targetVisIdx >= visibleKeys.Count) return false;

        string swapTargetKey = visibleKeys[targetVisIdx];
        int idxA = order.IndexOf(orderKey);
        int idxB = order.IndexOf(swapTargetKey);
        if (idxA < 0 || idxB < 0) return false;

        (order[idxA], order[idxB]) = (order[idxB], order[idxA]);
        settings.TrayItemOrder = order;
        _saveSettings(settings);
        ApplySettings(forceRebuildOrder: true);
        _onTraySettingsChanged?.Invoke();
        return true;
    }

    internal void HideSet(string orderKey)
    {
        var settings = _getSettings();
        if (orderKey.StartsWith(KeyBatteryPrefix, StringComparison.Ordinal))
        {
            string devId = orderKey[KeyBatteryPrefix.Length..];
            if (!settings.TrayHiddenBatteryIds.Contains(devId))
            {
                settings.TrayHiddenBatteryIds.Add(devId);
            }
        }
        else
        {
            switch (orderKey)
            {
                case KeyCpuUsage: settings.TrayShowCpuUsage = false; break;
                case KeyCpuTemp: settings.TrayShowCpuTemp = false; break;
                case KeyGpuUsage: settings.TrayShowGpuUsage = false; break;
                case KeyGpuTemp: settings.TrayShowGpuTemp = false; break;
                case KeyRamUsage: settings.TrayShowRamUsage = false; break;
                case KeyPowerUsage: settings.TrayShowPowerUsage = false; break;
            }
        }

        _saveSettings(settings);
        ApplySettings(forceRebuildOrder: true);
        _onTraySettingsChanged?.Invoke();
    }

    private void ShowQuickReorderBar()
    {
        EnsureOnUi(() =>
        {
            try
            {
                _quickReorderWindow?.Close();
            }
            catch { }

            _quickReorderWindow = new Views.TrayQuickReorderWindow(
                _getSettings,
                _saveSettings,
                _perfService,
                _batteryService,
                forceRebuild =>
                {
                    ApplySettings(forceRebuild);
                    _onTraySettingsChanged?.Invoke();
                });
            _quickReorderWindow.Closed += (_, _) => _quickReorderWindow = null;
            _quickReorderWindow.Show();
            _quickReorderWindow.Activate();
        });
    }

    private void ShowTrayContextMenu(string? clickedOrderKey = null)
    {
        var loc = LocalizationService.Instance;
        var settings = _getSettings();

        var menu = new ContextMenu();

        if (!string.IsNullOrEmpty(clickedOrderKey))
        {
            var enabledBatteries = GetEnabledBatteryDevices(settings);
            var order = NormalizeOrder(settings.TrayItemOrder, enabledBatteries.Select(d => d.Id));
            var visibleKeys = order.Where(k => IsOrderKeyEnabled(settings, k, enabledBatteries)).ToList();
            int visIdx = visibleKeys.IndexOf(clickedOrderKey);

            if (visIdx >= 0)
            {
                var moveLeftItem = new MenuItem
                {
                    Header = loc["OmniGlance_Tray_MoveLeft"],
                    IsEnabled = visIdx > 0
                };
                moveLeftItem.Click += (_, _) => MoveSetInOrder(clickedOrderKey, -1);
                menu.Items.Add(moveLeftItem);

                var moveRightItem = new MenuItem
                {
                    Header = loc["OmniGlance_Tray_MoveRight"],
                    IsEnabled = visIdx < visibleKeys.Count - 1
                };
                moveRightItem.Click += (_, _) => MoveSetInOrder(clickedOrderKey, +1);
                menu.Items.Add(moveRightItem);

                var hideSetItem = new MenuItem
                {
                    Header = loc["OmniGlance_Tray_HideThisSet"]
                };
                hideSetItem.Click += (_, _) => HideSet(clickedOrderKey);
                menu.Items.Add(hideSetItem);

                menu.Items.Add(new Separator());
            }
        }

        var reorderBarItem = new MenuItem
        {
            Header = loc["OmniGlance_Tray_OpenReorderBar"],
            FontWeight = FontWeights.SemiBold
        };
        reorderBarItem.Click += (_, _) => ShowQuickReorderBar();
        menu.Items.Add(reorderBarItem);

        menu.Items.Add(new Separator());

        var openSettingsItem = new MenuItem
        {
            Header = loc["OmniGlance_Menu_Settings"],
            FontWeight = FontWeights.SemiBold
        };
        openSettingsItem.Click += (_, _) => _navigateAction?.Invoke("OmniGlance");
        menu.Items.Add(openSettingsItem);

        var openDashboardItem = new MenuItem
        {
            Header = loc["OmniGlance_Menu_OpenDashboard"]
        };
        openDashboardItem.Click += (_, _) => _navigateAction?.Invoke("Dashboard");
        menu.Items.Add(openDashboardItem);

        menu.Items.Add(new Separator());

        void AddMetricToggle(string header, bool isChecked, Action<OmniGlanceSettings, bool> setter, bool promptAdminOnEnable = false)
        {
            var item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                IsChecked = isChecked
            };
            item.Click += (_, _) =>
            {
                var cur = _getSettings();
                setter(cur, item.IsChecked);
                _saveSettings(cur);
                ApplySettings();
                _onTraySettingsChanged?.Invoke();
                if (promptAdminOnEnable && item.IsChecked)
                {
                    SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
                }
            };
            menu.Items.Add(item);
        }

        AddMetricToggle(loc["OmniGlance_Tray_CpuUsage"], settings.TrayShowCpuUsage, (s, v) => s.TrayShowCpuUsage = v);
        AddMetricToggle(loc["OmniGlance_Tray_CpuTemp"], settings.TrayShowCpuTemp, (s, v) => s.TrayShowCpuTemp = v, promptAdminOnEnable: true);
        AddMetricToggle(loc["OmniGlance_Tray_GpuUsage"], settings.TrayShowGpuUsage, (s, v) => s.TrayShowGpuUsage = v);
        AddMetricToggle(loc["OmniGlance_Tray_GpuTemp"], settings.TrayShowGpuTemp, (s, v) => s.TrayShowGpuTemp = v, promptAdminOnEnable: true);
        AddMetricToggle(loc["OmniGlance_Tray_RamUsage"], settings.TrayShowRamUsage, (s, v) => s.TrayShowRamUsage = v);
        AddMetricToggle(loc["OmniGlance_Tray_PowerUsage"], settings.TrayShowPowerUsage, (s, v) => s.TrayShowPowerUsage = v, promptAdminOnEnable: true);
        AddMetricToggle(loc["OmniGlance_Tray_Battery"], settings.TrayShowBattery, (s, v) => s.TrayShowBattery = v);

        menu.Items.Add(new Separator());

        var disableItem = new MenuItem
        {
            Header = loc["OmniGlance_Tray_HideAll"]
        };
        disableItem.Click += (_, _) =>
        {
            var cur = _getSettings();
            cur.EnableTrayIcons = false;
            _saveSettings(cur);
            ApplySettings();
            _onTraySettingsChanged?.Invoke();
        };
        menu.Items.Add(disableItem);

        if (_messageWindow != null)
        {
            SetForegroundWindow(_messageWindow.Handle);
        }
        menu.IsOpen = true;
    }

    private void EnsureOnUi(Action action)
    {
        if (RunOnCurrentThreadForTest)
        {
            action();
            return;
        }

        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess())
        {
            action();
        }
        else if (!disp.HasShutdownStarted && !disp.HasShutdownFinished)
        {
            // バックグラウンドスレッドからの同期 Invoke による UI スレッドデッドロックを防止
            disp.InvokeAsync(action);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        EnsureOnUi(() =>
        {
            _messageWindow?.Dispose();
            _messageWindow = null;
        });
    }
}
