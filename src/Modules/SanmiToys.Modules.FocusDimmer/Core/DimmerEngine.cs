using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Windows.Threading;
using SanmiToys.Modules.FocusDimmer.Models;

namespace SanmiToys.Modules.FocusDimmer.Core;

public class DimmerEngine : IDisposable
{
    private readonly List<DimmerOverlay> _overlays;
    private readonly Func<FocusDimmerSettings> _settingsAccessor;
    private readonly DispatcherTimer _monitorTimer;

    private bool _isEnabled = true;
    private bool _isPaused = false;
    private IntPtr _lastForegroundWindow = IntPtr.Zero;
    private FocusDimmerNativeMethods.RECT _lastRectForMotion = new();
    private int _highSpeedFrames = 0;
    private int _idleFrames = 0;
    private long _lastZOrderCheckTicks = 0;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            if (!_isEnabled)
            {
                foreach (var ov in _overlays) ov.SetVisibility(false);
            }
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public DimmerEngine(List<DimmerOverlay> overlays, Func<FocusDimmerSettings> settingsAccessor)
    {
        _overlays = overlays;
        _settingsAccessor = settingsAccessor;

        _monitorTimer = new DispatcherTimer();
        _monitorTimer.Interval = TimeSpan.FromMilliseconds(100);
        _monitorTimer.Tick += MonitorTimer_Tick;
    }

    private bool _isForegroundSubscribed;

    public void Start()
    {
        _monitorTimer.Start();
        if (!_isForegroundSubscribed)
        {
            SanmiToys.Core.Services.ForegroundWindowMonitorService.Instance.Subscribe(OnSharedForegroundChanged);
            _isForegroundSubscribed = true;
        }
    }

    public void Stop()
    {
        _monitorTimer.Stop();
        if (_isForegroundSubscribed)
        {
            SanmiToys.Core.Services.ForegroundWindowMonitorService.Instance.Unsubscribe(OnSharedForegroundChanged);
            _isForegroundSubscribed = false;
        }
        foreach (var ov in _overlays) ov.SetVisibility(false);
    }

    private void OnSharedForegroundChanged(IntPtr hwnd)
    {
        if (!_isEnabled || _isPaused) return;

        // ウィンドウ切り替えの瞬間（0ms）にUIスレッドで即座にタスクバー背面配置と穴あけを同期
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            MonitorTimer_Tick(null, EventArgs.Empty);
        });
    }

    private void MonitorTimer_Tick(object? sender, EventArgs? e)
    {
        if (!_isEnabled)
        {
            foreach (var ov in _overlays) ov.SetVisibility(false);
            return;
        }

        if (_isPaused)
        {
            // インスペクターモード中は現在の減光・くり抜き状態をそのまま完全に維持（フリーズ）
            return;
        }

        try
        {
            uint idleMs = GetIdleTimeMs();
            double idleSec = idleMs / 1000.0;

            IntPtr foregroundWindow = FocusDimmerNativeMethods.GetForegroundWindow();

            if (foregroundWindow != IntPtr.Zero && (!FocusDimmerNativeMethods.IsWindowVisible(foregroundWindow) || FocusDimmerNativeMethods.IsIconic(foregroundWindow)))
            {
                foregroundWindow = IntPtr.Zero;
            }

            if (IsIgnoredWindow(foregroundWindow))
            {
                foregroundWindow = _lastForegroundWindow;
            }

            bool globalWindowChanged = (foregroundWindow != _lastForegroundWindow);
            if (globalWindowChanged)
            {
                _lastForegroundWindow = foregroundWindow;
                _lastZOrderCheckTicks = Environment.TickCount64;
                foreach (var overlay in _overlays)
                {
                    overlay.EnsureZOrder();
                }
            }
            else
            {
                // 静止アイドル時は毎Tick呼ぶのではなく、2.5秒に1回のみZオーダー健全性を検証
                long nowTicks = Environment.TickCount64;
                if (nowTicks - _lastZOrderCheckTicks > 2500)
                {
                    _lastZOrderCheckTicks = nowTicks;
                    foreach (var overlay in _overlays)
                    {
                        if (!overlay.IsBehindOverlaysAndTaskbar())
                        {
                            overlay.EnsureZOrder();
                        }
                    }
                }
            }

            FocusDimmerNativeMethods.RECT currentRect = new();
            bool isMoving = false;

            bool allBottomMode = _overlays.Count > 0 && _overlays.All(o => o.IsDesktopBottomMode);

            if (foregroundWindow != IntPtr.Zero)
            {
                if (allBottomMode)
                {
                    // 最背面デスクトップ減光モードは前面ウィンドウ追従が不要なため 500ms に緩和
                    _monitorTimer.Interval = TimeSpan.FromMilliseconds(500);
                    _highSpeedFrames = 0;
                    _idleFrames = 0;
                    isMoving = false;
                }
                else if (globalWindowChanged)
                {
                    // ウィンドウ切り替え時は移動ではないため、タイト枠で一発確定してチラつきを防止
                    if (!FocusDimmerNativeMethods.GetTightWindowRect(foregroundWindow, out currentRect) || (currentRect.Right - currentRect.Left <= 0))
                    {
                        FocusDimmerNativeMethods.GetWindowRect(foregroundWindow, out currentRect);
                    }
                    if (!FocusDimmerNativeMethods.GetWindowRect(foregroundWindow, out _lastRectForMotion))
                    {
                        _lastRectForMotion = currentRect;
                    }
                    isMoving = false;
                    _idleFrames = 0;
                    // ウィンドウ切り替え直後のフレームを 60fps で高速追従させてチラつきを完全解消
                    _monitorTimer.Interval = TimeSpan.FromMilliseconds(16);
                    _highSpeedFrames = 6;
                }
                else
                {
                    // 同一ウィンドウでの座標変化（ドラッグ移動）の検出
                    FocusDimmerNativeMethods.RECT rawRect;
                    if (FocusDimmerNativeMethods.GetWindowRect(foregroundWindow, out rawRect))
                    {
                        if (!rawRect.Equals(_lastRectForMotion))
                        {
                            isMoving = true;
                            _idleFrames = 0;
                            _lastRectForMotion = rawRect;
                            currentRect = rawRect;
                            // ドラッグ中の穴あけは 30fps に限定し、追従性と合成負荷を両立する。
                            _monitorTimer.Interval = TimeSpan.FromMilliseconds(33);
                            _highSpeedFrames = 12;
                        }
                        else
                        {
                            if (_highSpeedFrames > 0)
                            {
                                _highSpeedFrames--;
                                currentRect = rawRect;
                            }
                            else
                            {
                                _idleFrames++;
                                // 静止状態の継続時間に応じてタイマーを段階的に緩和（適応型タイマー）
                                // 切り替え時は WinEventHook で 0ms 即時検知されるため、間隔を伸ばしても応答性は損なわれない
                                if (_idleFrames < 5)
                                {
                                    _monitorTimer.Interval = TimeSpan.FromMilliseconds(120);
                                }
                                else if (_idleFrames < 15)
                                {
                                    _monitorTimer.Interval = TimeSpan.FromMilliseconds(250);
                                }
                                else if (_idleFrames < 30)
                                {
                                    _monitorTimer.Interval = TimeSpan.FromMilliseconds(500);
                                }
                                else
                                {
                                    _monitorTimer.Interval = TimeSpan.FromMilliseconds(800);
                                }

                                // 静止時はタイト枠で隙間なく吸い付き
                                if (!FocusDimmerNativeMethods.GetTightWindowRect(foregroundWindow, out currentRect) || (currentRect.Right - currentRect.Left <= 0))
                                {
                                    currentRect = rawRect;
                                }
                            }
                        }
                    }
                }
            }

            // Snipping Tool / 画面キャプチャツールの判定（フォアグラウンドまたは切り取りウィンドウの存在）
            bool isCaptureTool = IsScreenCaptureActive(foregroundWindow);

            bool isDesktopOrNull = (foregroundWindow == IntPtr.Zero) || IsDesktopWindow(foregroundWindow);

            string activeDeviceName = "";
            if (!isDesktopOrNull && foregroundWindow != IntPtr.Zero)
            {
                var center = new Point((currentRect.Left + currentRect.Right) / 2, (currentRect.Top + currentRect.Bottom) / 2);
                var activeScreen = Screen.FromPoint(center);
                if (activeScreen != null) activeDeviceName = activeScreen.DeviceName;
            }

            var settings = _settingsAccessor();
            bool areMonitorsLinked = settings.AreMonitorsLinked;

            foreach (var overlay in _overlays)
            {
                if (isCaptureTool)
                {
                    // Snipping Tool 等のキャプチャツール起動中はオーバーレイを完全に非表示にして撮影・選択を邪魔しない
                    overlay.SetVisibility(false);
                    continue;
                }

                if (overlay.LinkedProfile.Opacity <= 0 && !overlay.LinkedProfile.DimWhenIdle)
                {
                    overlay.SetVisibility(false);
                    continue;
                }

                overlay.SetVisibility(true);

                bool isActiveMonitor = (overlay.LinkedProfile.DeviceName == activeDeviceName);
                bool isIdle = overlay.LinkedProfile.DimWhenIdle && (idleSec > (overlay.LinkedProfile.IdleTimeout * 60));

                // モニター連動ON時は全モニターを1枚の仮想モニターとみなす
                bool dimEntirelyInactive = !areMonitorsLinked && !isActiveMonitor && !isDesktopOrNull && overlay.LinkedProfile.DimEntirelyWhenInactive;
                bool forceFullDim = isIdle || dimEntirelyInactive;

                if (forceFullDim)
                {
                    overlay.UpdateState(IntPtr.Zero, true, false, true, isIdle, isMoving);
                }
                else if (isDesktopOrNull)
                {
                    overlay.UpdateState(IntPtr.Zero, false, globalWindowChanged, false, false, isMoving);
                }
                else
                {
                    bool isExcluded = CheckIfExcluded(foregroundWindow, overlay.LinkedProfile, settings);
                    // 最背面デスクトップ減光時は、連動OFFでも全モニターのデスクトップが同時に指定の明るさで減光
                    // 前面ウィンドウのみ表示時は、連動ONまたはアクティブモニターのみ減光
                    bool shouldDim = (overlay.IsDesktopBottomMode || areMonitorsLinked || isActiveMonitor) && !isExcluded;
                    overlay.UpdateState(foregroundWindow, shouldDim, globalWindowChanged, false, false, isMoving);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DimmerEngine] Tick error: {ex.Message}");
        }
    }

    private static DateTime _lastCaptureWindowScanUtc = DateTime.MinValue;
    private static bool _cachedCaptureWindowActive;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _ignoreListCache = new(StringComparer.Ordinal);
    private readonly StringBuilder _sharedClassNameBuf = new(256);

    private static bool IsScreenCaptureActive(IntPtr foregroundHwnd)
    {
        if (IsScreenCaptureTool(foregroundHwnd)) return true;

        var now = DateTime.UtcNow;
        if ((now - _lastCaptureWindowScanUtc).TotalMilliseconds < 400)
        {
            return _cachedCaptureWindowActive;
        }
        _lastCaptureWindowScanUtc = now;

        IntPtr clipHwnd = FocusDimmerNativeMethods.FindWindow("ScreenClippingWindow", null);
        if (clipHwnd != IntPtr.Zero && FocusDimmerNativeMethods.IsWindowVisible(clipHwnd))
        {
            _cachedCaptureWindowActive = true;
            return true;
        }

        IntPtr snippingHwnd = FocusDimmerNativeMethods.FindWindow(null, "Screen Snipping");
        if (snippingHwnd != IntPtr.Zero && FocusDimmerNativeMethods.IsWindowVisible(snippingHwnd))
        {
            _cachedCaptureWindowActive = true;
            return true;
        }

        IntPtr snapTransHwnd = FocusDimmerNativeMethods.FindWindow(null, "Snipping...");
        if (snapTransHwnd != IntPtr.Zero && FocusDimmerNativeMethods.IsWindowVisible(snapTransHwnd))
        {
            _cachedCaptureWindowActive = true;
            return true;
        }

        _cachedCaptureWindowActive = false;
        return false;
    }

    private static bool IsScreenCaptureTool(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        FocusDimmerNativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        string procName = ProcessInfoHelper.GetProcessName(pid);

        if (string.IsNullOrEmpty(procName)) return false;

        return procName is "screenclippinghost" or "snippingtool" or "snippingtoolapp" or "screensketch" or "lightshot" or "sharex" or "flameshot" or "greenshot";
    }

    private static uint GetIdleTimeMs()
    {
        var lii = new FocusDimmerNativeMethods.LASTINPUTINFO();
        lii.cbSize = (uint)Marshal.SizeOf(lii);
        lii.dwTime = 0;
        if (FocusDimmerNativeMethods.GetLastInputInfo(ref lii))
        {
            return (uint)Environment.TickCount - lii.dwTime;
        }
        return 0;
    }

    private bool IsIgnoredWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        for (int i = 0; i < _overlays.Count; i++)
        {
            if (_overlays[i].Handle == hwnd) return true;
        }
        if (WindowHelper.IsMenuOrPopupEx(hwnd)) return false;

        _sharedClassNameBuf.Clear();
        FocusDimmerNativeMethods.GetClassName(hwnd, _sharedClassNameBuf, _sharedClassNameBuf.Capacity);
        string className = _sharedClassNameBuf.ToString();

        if (className is "CiceroUIWndFrame" or "InputIndicator" or "MagUIClass") return true;
        if (className.Contains("SnapLayout")) return true;

        FocusDimmerNativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
        {
            int exStyle = FocusDimmerNativeMethods.GetWindowLong(hwnd, FocusDimmerNativeMethods.GWL_EXSTYLE);
            if ((exStyle & FocusDimmerNativeMethods.WS_EX_TOOLWINDOW) != 0)
            {
                return true;
            }
        }

        string procName = ProcessInfoHelper.GetProcessName(pid);

        if (procName == "explorer")
        {
            bool isFolder = (className is "CabinetWClass" or "ExploreWClass");
            bool isDesktop = (className is "Progman" or "WorkerW");
            bool isDialog = (className == "#32770");
            if (!isFolder && !isDesktop && !isDialog) return true;
        }

        return procName is "shellexperiencehost" or "startmenuexperiencehost" or "searchhost";
    }

    private bool IsDesktopWindow(IntPtr hwnd)
    {
        _sharedClassNameBuf.Clear();
        FocusDimmerNativeMethods.GetClassName(hwnd, _sharedClassNameBuf, _sharedClassNameBuf.Capacity);
        string className = _sharedClassNameBuf.ToString();
        return className is "Progman" or "WorkerW";
    }

    private static HashSet<string> GetParsedIgnoreSet(string? profileIgnore, string? globalIgnore)
    {
        string key = (profileIgnore ?? string.Empty) + "|" + (globalIgnore ?? string.Empty);
        return _ignoreListCache.GetOrAdd(key, static combined =>
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in combined.Split([',', '|']))
            {
                string norm = part.Trim().ToLowerInvariant().Replace(".exe", "");
                if (!string.IsNullOrEmpty(norm)) set.Add(norm);
            }
            return set;
        });
    }

    private static bool CheckIfExcluded(IntPtr hwnd, MonitorProfile profile, FocusDimmerSettings settings)
    {
        if (hwnd == IntPtr.Zero) return true;
        FocusDimmerNativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        string procName = ProcessInfoHelper.GetProcessName(pid);

        var ignoreSet = GetParsedIgnoreSet(profile.IgnoreList, settings.IgnoreList);
        if (ignoreSet.Count > 0 && !string.IsNullOrEmpty(procName) && ignoreSet.Contains(procName)) return true;

        if (profile.ExcludeTopmost)
        {
            int exStyle = FocusDimmerNativeMethods.GetWindowLong(hwnd, FocusDimmerNativeMethods.GWL_EXSTYLE);
            if ((exStyle & FocusDimmerNativeMethods.WS_EX_TOPMOST) != 0) return true;
        }

        var placement = new FocusDimmerNativeMethods.WINDOWPLACEMENT();
        placement.length = Marshal.SizeOf(placement);
        if (FocusDimmerNativeMethods.GetWindowPlacement(hwnd, ref placement))
        {
            if (placement.showCmd == 3) return true; // SW_SHOWMAXIMIZED
        }

        return false;
    }

    public void Dispose()
    {
        Stop();
    }
}
