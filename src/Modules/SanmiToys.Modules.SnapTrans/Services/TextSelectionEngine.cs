using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Models;
using SanmiToys.Modules.SnapTrans.Views;

namespace SanmiToys.Modules.SnapTrans.Services;

public class TextSelectionEngine : IDisposable
{
    private const int MaxAncestorDepth = 16;
    private const int MaxToolbarContainerInspectChildren = 12;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint EM_GETSEL = 0x00B0;
    private const uint WM_GETTEXT = 0x000D;
    private const uint WM_GETTEXTLENGTH = 0x000E;

    private static readonly int[] DragRetryDelaysMs = [45, 85, 140];
    private static readonly int[] MultiClickRetryDelaysMs = [50, 80, 130];

    private static readonly HashSet<string> StrongChatActionLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "リアクションを追加",
        "スーパーリアクションを追加",
        "クリックしてリアクション",
        "絵文字を追加",
        "返信にジャンプ",
        "元のメッセージにジャンプ",
        "メッセージの操作",
        "リアクションを付ける",
        "add reaction",
        "add super reaction",
        "click to react",
        "add emoji",
        "jump to reply",
        "jump to message",
        "message actions"
    };

    private static readonly HashSet<string> CommonChatActionLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "リアクションを追加",
        "スーパーリアクションを追加",
        "返信",
        "転送",
        "その他",
        "編集",
        "削除",
        "翻訳",
        "スレッドを作成",
        "ピン留め",
        "メッセージを固定",
        "リンクをコピー",
        "メッセージをコピー",
        "メッセージidをコピー",
        "未読にする",
        "通報",
        "アプリ",
        "返信にジャンプ",
        "add reaction",
        "add super reaction",
        "reply",
        "forward",
        "more",
        "edit",
        "delete",
        "translate",
        "create thread",
        "pin",
        "pin message",
        "copy link",
        "copy text",
        "copy message link",
        "copy message id",
        "mark unread",
        "report",
        "apps",
        "jump to reply"
    };

    private static readonly HashSet<string> ActionBarContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "メッセージの操作",
        "message actions",
        "reactions",
        "リアクション"
    };

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        StringBuilder lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    private readonly Func<SnapTransSettings> _settingsAccessor;
    private readonly TranslationService _translationService;
    private readonly TextToSpeechService _ttsService;
    private readonly GlobalMouseHookHandler _mouseHandler;

    private bool _isRunning;
    private IntPtr _keyboardHookId = IntPtr.Zero;
    private NativeMethods.LowLevelKeyboardProc? _keyboardProc;

    private bool _isMouseDown;
    private bool _isModifierPressed;
    private int _isCapturing;
    private long _lastCaptureTime;
    private long _captureSequence;
    private NativeMethods.POINT _startPt;
    private long _lastClickTime;
    private NativeMethods.POINT _lastClickPt;
    private int _clickCount;
    private SelectionMiniToolbar? _toolbar;

    public bool IsRunning => _isRunning;

    public TextSelectionEngine(
        Func<SnapTransSettings> settingsAccessor,
        TranslationService translationService,
        TextToSpeechService ttsService)
    {
        _settingsAccessor = settingsAccessor;
        _translationService = translationService;
        _ttsService = ttsService;
        _mouseHandler = OnMouseHookEvent;
    }

    public void Start()
    {
        if (_isRunning) return;
        _isRunning = true;

        GlobalMouseHookService.Instance.RegisterHandler(_mouseHandler);

        if (_keyboardHookId == IntPtr.Zero)
        {
            _keyboardProc = KeyboardHookCallback;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            var hModule = curModule != null ? NativeMethods.GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
            _keyboardHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, hModule, 0);
        }
    }

    public void Stop()
    {
        if (_isRunning)
        {
            GlobalMouseHookService.Instance.UnregisterHandler(_mouseHandler);
            _isRunning = false;
        }

        if (_keyboardHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
            _keyboardProc = null;
        }

        CloseCurrentToolbar();
        TranslationLoadingIndicator.HideShared();
        _isMouseDown = false;
        _isModifierPressed = false;
        _isCapturing = 0;
        _captureSequence = 0;
        _clickCount = 0;
    }

    private void EnsureToolbarCreated()
    {
        if (_toolbar == null)
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted)
            {
                if (app.Dispatcher.CheckAccess())
                {
                    var settings = _settingsAccessor();
                    _toolbar = new SelectionMiniToolbar(settings, _translationService, _ttsService);
                }
                else
                {
                    app.Dispatcher.Invoke(() =>
                    {
                        var settings = _settingsAccessor();
                        _toolbar = new SelectionMiniToolbar(settings, _translationService, _ttsService);
                    });
                }
            }
        }
    }

    private void CloseCurrentToolbar()
    {
        if (_toolbar != null)
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted)
                {
                    app.Dispatcher.InvokeAsync(() =>
                    {
                        _toolbar?.HideToolbar();
                    });
                }
            }
            catch { }
        }
    }

    private bool OnMouseHookEvent(int msg, NativeMethods.POINT pt, uint mouseData)
    {
        var settings = _settingsAccessor();
        if (settings.IsEnabled && settings.EnableSelectionToolbar)
        {
            switch (msg)
            {
                case NativeMethods.WM_LBUTTONDOWN:
                    HandleMouseDown(pt);
                    break;

                case NativeMethods.WM_LBUTTONUP:
                    HandleMouseUp(pt, settings);
                    break;

                case NativeMethods.WM_RBUTTONDOWN:
                case NativeMethods.WM_MBUTTONDOWN:
                    HandleOtherClick();
                    break;
            }
        }

        return false;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var settings = _settingsAccessor();
            if (settings.IsEnabled && settings.EnableSelectionToolbar)
            {
                int msg = wParam.ToInt32();
                if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
                {
                    var kbdStruct = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    if (IsMatchingModifierKey(kbdStruct.vkCode, settings.SelectionToolbarModifier))
                    {
                        // 長押しによるオートリピート（毎秒30回以上の連続発火）を完全抑止
                        if (_isModifierPressed)
                        {
                            // フェイルセーフ: 物理的にキーが離されている場合は状態を復旧
                            if ((NativeMethods.GetKeyState((int)kbdStruct.vkCode) & 0x8000) == 0)
                            {
                                _isModifierPressed = false;
                            }
                            else
                            {
                                // オートリピート中なので追加タスクを生成せず即座に抜ける
                                return NativeMethods.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
                            }
                        }

                        _isModifierPressed = true;

                        // マウスドラッグ中ではない場合、テキスト選択後に修飾キーを押したと判定してツールバー表示
                        if (!_isMouseDown)
                        {
                            NativeMethods.GetCursorPos(out var pt);
                            _ = Task.Run(() => CaptureAndShowToolbarAsync(pt, settings));
                        }
                    }
                }
                else if (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP)
                {
                    var kbdStruct = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    if (IsMatchingModifierKey(kbdStruct.vkCode, settings.SelectionToolbarModifier))
                    {
                        _isModifierPressed = false;
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private static bool IsMatchingModifierKey(uint vkCode, string modifier)
    {
        return modifier switch
        {
            "Ctrl" => vkCode is NativeMethods.VK_CONTROL or NativeMethods.VK_LCONTROL or NativeMethods.VK_RCONTROL,
            "Alt" => vkCode is NativeMethods.VK_MENU or NativeMethods.VK_LMENU or NativeMethods.VK_RMENU,
            "Shift" => vkCode is NativeMethods.VK_SHIFT or NativeMethods.VK_LSHIFT or NativeMethods.VK_RSHIFT,
            _ => false
        };
    }

    private static readonly int CachedDoubleClickTime = System.Windows.Forms.SystemInformation.DoubleClickTime;
    private static readonly System.Drawing.Size CachedDoubleClickSize = System.Windows.Forms.SystemInformation.DoubleClickSize;

    private void HandleMouseDown(NativeMethods.POINT pt)
    {
        _startPt = pt;
        _isMouseDown = true;

        long now = Environment.TickCount64;
        int doubleClickTime = CachedDoubleClickTime;
        var doubleClickSize = CachedDoubleClickSize;

        long elapsed = now - _lastClickTime;
        int diffX = Math.Abs(pt.X - _lastClickPt.X);
        int diffY = Math.Abs(pt.Y - _lastClickPt.Y);

        if (elapsed <= doubleClickTime && diffX <= doubleClickSize.Width && diffY <= doubleClickSize.Height)
        {
            _clickCount++;
            // 3回（トリプルクリック）を超えたら1にリセット（1 -> 2 -> 3 -> 1）
            if (_clickCount > 3)
            {
                _clickCount = 1;
            }
        }
        else
        {
            _clickCount = 1;
        }

        _lastClickTime = now;
        _lastClickPt = pt;

        // 既存のミニツールバーが表示されており、クリック位置がツールバー外なら隠す
        if (_toolbar != null && _toolbar.IsShowing && !_toolbar.ContainsScreenPoint(pt.X, pt.Y))
        {
            var app = System.Windows.Application.Current;
            app?.Dispatcher.InvokeAsync(() =>
            {
                if (_toolbar != null && _toolbar.IsShowing && !_toolbar.ContainsScreenPoint(pt.X, pt.Y))
                {
                    _toolbar.HideToolbar();
                }
            });
        }
    }

    private void HandleOtherClick()
    {
        _isMouseDown = false;
        _clickCount = 0;
        if (_toolbar != null)
        {
            CloseCurrentToolbar();
        }
    }

    private void HandleMouseUp(NativeMethods.POINT pt, SnapTransSettings settings)
    {
        if (!_isMouseDown) return;
        _isMouseDown = false;

        // ツールバー自身の上でのマウスアップは除外
        if (_toolbar != null && _toolbar.IsShowing && _toolbar.ContainsScreenPoint(pt.X, pt.Y))
        {
            return;
        }

        // ドラッグ移動量の判定（DPI スケール対応、100% 時 8px 基準）
        var (_, _, scaleX, _) = ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(pt.X, pt.Y);
        int minDragPx = CalculateMinDragDistancePx(scaleX);
        var startPt = _startPt;
        int dx = pt.X - startPt.X;
        int dy = pt.Y - startPt.Y;
        int distSq = (dx * dx) + (dy * dy);
        bool isDragSelection = distSq >= (minDragPx * minDragPx);
        int clickCount = _clickCount;
        bool isMultiClickSelection = clickCount is 2 or 3; // ダブルクリックまたはトリプルクリック

        if (isDragSelection)
        {
            _clickCount = 0;
        }

        if (!isDragSelection && !isMultiClickSelection)
        {
            return;
        }

        // ツールバー起動の判定:
        // - ダブルクリック/トリプルクリック選択（isMultiClickSelection）かつ EnableDoubleClickSelection が有効な場合、
        //   単語・段落選択操作としての意図が明確であるため、修飾キー不要（または修飾キーあり）でツールバー表示を許可する。
        // - ドラッグ選択（またはマルチクリック選択機能が無効な場合）は設定された修飾キー（SelectionToolbarModifier）を判定する。
        bool shouldTrigger = false;
        if (isMultiClickSelection && settings.EnableDoubleClickSelection)
        {
            shouldTrigger = true;
        }
        else if (CheckModifier(settings.SelectionToolbarModifier))
        {
            shouldTrigger = true;
        }

        if (!shouldTrigger)
        {
            return;
        }

        // 世代番号をインクリメントし、後続のクリック（2回目→3回目のトリプルクリックなど）が発生した際に古いタスクを即座に破棄できるようにする
        long seq = System.Threading.Interlocked.Increment(ref _captureSequence);

        // UI Automation（精度向上・非破壊）によるテキスト取得とツールバー表示
        _ = Task.Run(() => CaptureAndShowToolbarAsync(startPt, pt, settings, isMultiClickSelection, isDragSelection, clickCount, seq));
    }

    private static bool CheckModifier(string modifier)
    {
        return modifier switch
        {
            "Ctrl" => (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0,
            "Alt" => (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0,
            "Shift" => (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0,
            _ => true // "None" またはその他は常に許可
        };
    }

    public async Task<bool> TryTriggerToolbarNearCursorAsync()
    {
        NativeMethods.GetCursorPos(out var pt);
        string? selectedText = await GetSelectedTextAsync(pt).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(selectedText))
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted)
            {
                await app.Dispatcher.InvokeAsync(() =>
                {
                    EnsureToolbarCreated();
                    _toolbar?.ShowAt(selectedText, pt.X, pt.Y);
                });
                return true;
            }
        }
        return false;
    }

    private Task CaptureAndShowToolbarAsync(NativeMethods.POINT pt, SnapTransSettings settings)
    {
        long seq = System.Threading.Interlocked.Increment(ref _captureSequence);
        return CaptureAndShowToolbarAsync(pt, pt, settings, false, false, 1, seq);
    }

    private async Task CaptureAndShowToolbarAsync(
        NativeMethods.POINT startPt,
        NativeMethods.POINT pt,
        SnapTransSettings settings,
        bool isMultiClick,
        bool isDrag,
        int clickCount,
        long seq)
    {
        try
        {
            // マルチクリック選択時はアプリ側の単語・段落選択確定を待機
            // ダブルクリック(2回)の場合は3回目クリックが来る可能性があるため80ms、
            // トリプルクリック(3回)の場合は段落選択確定を待つため100ms
            int initialDelay = !isMultiClick ? 30 : (clickCount == 3 ? 100 : 80);
            await Task.Delay(initialDelay).ConfigureAwait(false);

            // 新しいクリック（例: 2回目の後に3回目のトリプルクリック）が発生していたら、古い処理を即座に破棄
            if (System.Threading.Interlocked.Read(ref _captureSequence) != seq)
            {
                return;
            }

            // 多重実行排他制御: 同一世代内での重複起動を遮断
            if (System.Threading.Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
            {
                // 先行タスクがまだ動いている場合、少しだけ待機して再チェック
                await Task.Delay(40).ConfigureAwait(false);
                if (System.Threading.Interlocked.Read(ref _captureSequence) != seq)
                {
                    return;
                }
                if (System.Threading.Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
                {
                    return;
                }
            }

            try
            {
                // スロットリング: 最新世代であるか再確認
                if (System.Threading.Interlocked.Read(ref _captureSequence) != seq)
                {
                    return;
                }

                long now = Environment.TickCount64;
                long minInterval = isMultiClick ? 60 : 120;
                if (now - _lastCaptureTime < minInterval)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                    if (System.Threading.Interlocked.Read(ref _captureSequence) != seq)
                    {
                        return;
                    }
                }
                _lastCaptureTime = Environment.TickCount64;

                string? selectedText = await GetSelectedTextInternalAsync(startPt, pt, isMultiClick, isDrag, clickCount).ConfigureAwait(false);

                // 取得完了時点で更に新しいクリックが発生していれば破棄
                if (System.Threading.Interlocked.Read(ref _captureSequence) != seq)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(selectedText))
                {
                    var app = System.Windows.Application.Current;
                    if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted)
                    {
                        await app.Dispatcher.InvokeAsync(() =>
                        {
                            EnsureToolbarCreated();
                            _toolbar?.ShowAt(selectedText, pt.X, pt.Y);
                        });
                    }
                }
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _isCapturing, 0);
            }
        }
        catch { }
    }

    /// <summary>
    /// 指定された座標周辺の選択テキストを取得します。
    /// </summary>
    /// <param name="pt">マウス座標</param>
    /// <returns>選択されたテキスト。選択されていない場合は null</returns>
    public Task<string?> GetSelectedTextAsync(NativeMethods.POINT pt) => GetSelectedTextAsync(pt, false);

    /// <summary>
    /// 指定された座標周辺の選択テキストを取得します。ダブルクリックやトリプルクリック時はアプリ側の反映遅延を考慮してリトライを行います。
    /// </summary>
    /// <param name="pt">マウス座標</param>
    /// <param name="isMultiClick">ダブルクリックまたはトリプルクリックによる選択判定かどうか</param>
    /// <returns>選択されたテキスト。選択されていない場合は null</returns>
    public Task<string?> GetSelectedTextAsync(NativeMethods.POINT pt, bool isMultiClick)
    {
        return GetSelectedTextInternalAsync(pt, pt, isMultiClick, isDrag: false, clickCount: isMultiClick ? 2 : 1);
    }

    private async Task<string?> GetSelectedTextInternalAsync(
        NativeMethods.POINT startPt,
        NativeMethods.POINT endPt,
        bool isMultiClick,
        bool isDrag,
        int clickCount)
    {
        // UI Automation（＋クラシック Win32 Edit 補助）による完全非破壊・副作用ゼロの直接取得
        string? text = GetSelectedTextFromUiAutomation(startPt, endPt, isMultiClick, isDrag, clickCount);
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        // アプリケーション側が選択範囲を確定するのを待機して段階的バックオフで再試行
        int[] retryDelays = isMultiClick ? MultiClickRetryDelaysMs : DragRetryDelaysMs;
        foreach (int delay in retryDelays)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            text = GetSelectedTextFromUiAutomation(startPt, endPt, isMultiClick, isDrag, clickCount);
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    private static string? GetSelectedTextFromUiAutomation(
        NativeMethods.POINT startPt,
        NativeMethods.POINT endPt,
        bool isMultiClick,
        bool isDrag,
        int clickCount)
    {
        var samplePoints = BuildSamplePoints(startPt, endPt, isMultiClick);
        TryGetWindowProcessAndRoot(endPt, out var endRootHwnd, out var endProcessId);
        TryGetWindowProcessAndRoot(startPt, out var startRootHwnd, out var startProcessId);

        // 1. カーソル位置（終点 → 中点 → 始点）の要素を最優先で探索（別ペイン・非フォーカス窓の誤取得を防止）
        foreach (var samplePt in samplePoints)
        {
            try
            {
                var elementFromPoint = AutomationElement.FromPoint(new System.Windows.Point(samplePt.X, samplePt.Y));
                if (elementFromPoint == null) continue;

                // ドラッグ中にスクロールバー・スライダー・タイトルバー上で離した場合、該当サンプルをスキップ
                if (isDrag && IsNonTextControlType(SafeGetControlType(elementFromPoint)))
                {
                    continue;
                }

                var result = TryExtractSelectedTextFromElement(
                    elementFromPoint,
                    startPt,
                    endPt,
                    isMultiClick,
                    isDrag,
                    clickCount,
                    out bool blockedBySanitizer);

                if (blockedBySanitizer)
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
            catch { }
        }

        // 2. クラシック Win32 Edit コントロールの直接読み取り（EM_GETSEL + WM_GETTEXT）
        foreach (var samplePt in samplePoints)
        {
            var win32Text = TryGetSelectedTextFromWin32Edit(samplePt);
            if (!string.IsNullOrWhiteSpace(win32Text))
            {
                return win32Text;
            }
        }

        // 3. フォーカス要素へのフォールバック（対象ウィンドウ／プロセス一致時のみ採用して古い選択の誤爆を防止）
        try
        {
            var focusedElement = AutomationElement.FocusedElement;
            if (focusedElement != null && MatchesTargetWindow(focusedElement, endRootHwnd, endProcessId, startRootHwnd, startProcessId))
            {
                var result = TryExtractSelectedTextFromElement(
                    focusedElement,
                    startPt,
                    endPt,
                    isMultiClick,
                    isDrag,
                    clickCount,
                    out bool blockedBySanitizer);

                if (blockedBySanitizer)
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
        }
        catch { }

        return null;
    }

    private static string? TryExtractSelectedTextFromElement(
        AutomationElement element,
        NativeMethods.POINT startPt,
        NativeMethods.POINT endPt,
        bool isMultiClick,
        bool isDrag,
        int clickCount,
        out bool blockedBySanitizer)
    {
        blockedBySanitizer = false;

        var current = element;
        var (_, _, scaleX, _) = ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(endPt.X, endPt.Y);
        double proximityPaddingPx = 64.0 * Math.Max(1.0, scaleX);

        int depth = 0;
        while (current != null && depth < MaxAncestorDepth)
        {
            try
            {
                if (current.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObj) &&
                    patternObj is TextPattern textPattern)
                {
                    var selectionRanges = textPattern.GetSelection();
                    if (selectionRanges != null && selectionRanges.Length > 0)
                    {
                        var segments = new List<string?>(selectionRanges.Length);

                        foreach (var rawRange in selectionRanges)
                        {
                            if (rawRange == null) continue;

                            // ドラッグ選択時、選択矩形がドラッグ軌跡と明らかに無関係なら古い選択テキストとして除外
                            if (isDrag && !isMultiClick)
                            {
                                try
                                {
                                    var rects = rawRange.GetBoundingRectangles();
                                    if (rects != null && rects.Length > 0 &&
                                        !IsPointCloseToAnyRect(startPt, endPt, rects, proximityPaddingPx))
                                    {
                                        continue;
                                    }
                                }
                                catch { }
                            }

                            var workingRange = rawRange.Clone();

                            // トリプルクリック時: Discord の message-content-* 要素が取得できた場合はその境界内に限定
                            // （ホバー操作ボタンや次メッセージの @メンション・返信にジャンプへの選択溢れを根本防止）
                            if (clickCount == 3)
                            {
                                TryScopeRangeToMessageContent(textPattern, workingRange, element);
                            }

                            // 選択末尾に混入した Button / ToolBar / MenuItem 等の非本文コントロールを構造的にトリム
                            TrimTrailingNonContentControls(textPattern, workingRange);

                            segments.Add(workingRange.GetText(-1));
                        }

                        string joined = JoinSelectionTexts(segments);
                        if (!string.IsNullOrWhiteSpace(joined))
                        {
                            string? sanitized = SanitizeSelectionText(joined);
                            if (sanitized == null)
                            {
                                blockedBySanitizer = true;
                                return null;
                            }

                            if (!string.IsNullOrWhiteSpace(sanitized))
                            {
                                return sanitized;
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                current = TreeWalker.ControlViewWalker.GetParent(current);
                depth++;
            }
            catch
            {
                break;
            }
        }

        return null;
    }

    private static void TryScopeRangeToMessageContent(
        TextPattern textPattern,
        System.Windows.Automation.Text.TextPatternRange range,
        AutomationElement clickedElement)
    {
        var current = clickedElement;
        int depth = 0;
        while (current != null && depth < 12)
        {
            string? automationId = null;
            try
            {
                automationId = current.Current.AutomationId;
            }
            catch { }

            if (!string.IsNullOrEmpty(automationId) &&
                automationId.StartsWith("message-content-", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var contentRange = textPattern.RangeFromChild(current);
                    if (contentRange != null)
                    {
                        bool overlaps =
                            range.CompareEndpoints(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start, contentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.End) < 0 &&
                            range.CompareEndpoints(System.Windows.Automation.Text.TextPatternRangeEndpoint.End, contentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.Start) > 0;

                        if (overlaps)
                        {
                            if (range.CompareEndpoints(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start, contentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.Start) < 0)
                            {
                                range.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start, contentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);
                            }

                            if (range.CompareEndpoints(System.Windows.Automation.Text.TextPatternRangeEndpoint.End, contentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.End) > 0)
                            {
                                range.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.End, contentRange, System.Windows.Automation.Text.TextPatternRangeEndpoint.End);
                            }
                        }
                    }
                }
                catch { }
                return;
            }

            try
            {
                current = TreeWalker.ControlViewWalker.GetParent(current);
                depth++;
            }
            catch
            {
                break;
            }
        }
    }

    private static void TrimTrailingNonContentControls(
        TextPattern textPattern,
        System.Windows.Automation.Text.TextPatternRange range)
    {
        try
        {
            var children = range.GetChildren();
            if (children == null || children.Length == 0) return;

            System.Windows.Automation.Text.TextPatternRange? earliestChromeRange = null;

            foreach (var child in children)
            {
                if (child == null) continue;
                var ct = SafeGetControlType(child);
                if (!IsTrailingChromeControlType(ct) && !IsActionBarContainer(child))
                {
                    continue;
                }

                System.Windows.Automation.Text.TextPatternRange? childRange;
                try
                {
                    childRange = textPattern.RangeFromChild(child);
                }
                catch
                {
                    continue;
                }

                if (childRange == null) continue;

                // 選択開始点より後ろにある非本文コントロールのみをカット境界候補とする
                int cmpWithStart = childRange.CompareEndpoints(
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.Start,
                    range,
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);

                if (cmpWithStart <= 0) continue;

                int cmpWithEnd = childRange.CompareEndpoints(
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.Start,
                    range,
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.End);

                if (cmpWithEnd >= 0) continue;

                if (earliestChromeRange == null ||
                    childRange.CompareEndpoints(
                        System.Windows.Automation.Text.TextPatternRangeEndpoint.Start,
                        earliestChromeRange,
                        System.Windows.Automation.Text.TextPatternRangeEndpoint.Start) < 0)
                {
                    earliestChromeRange = childRange;
                }
            }

            if (earliestChromeRange != null)
            {
                var candidate = range.Clone();
                candidate.MoveEndpointByRange(
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.End,
                    earliestChromeRange,
                    System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);

                if (!string.IsNullOrWhiteSpace(candidate.GetText(-1)))
                {
                    range.MoveEndpointByRange(
                        System.Windows.Automation.Text.TextPatternRangeEndpoint.End,
                        earliestChromeRange,
                        System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);
                }
            }
        }
        catch { }
    }

    private static bool IsActionBarContainer(AutomationElement element)
    {
        var ct = SafeGetControlType(element);
        if (ct != ControlType.Group && ct != ControlType.Custom && ct != ControlType.Pane)
        {
            return false;
        }

        try
        {
            string name = element.Current.Name;
            if (!string.IsNullOrWhiteSpace(name) && ActionBarContainerNames.Contains(name.Trim()))
            {
                return true;
            }
        }
        catch { }

        try
        {
            int buttonCount = 0;
            int contentCount = 0;
            int inspected = 0;
            var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
            while (child != null && inspected < MaxToolbarContainerInspectChildren)
            {
                var childCt = SafeGetControlType(child);
                if (childCt == ControlType.Button || childCt == ControlType.MenuItem)
                {
                    buttonCount++;
                }
                else if (childCt == ControlType.Text || childCt == ControlType.Hyperlink || childCt == ControlType.Edit)
                {
                    contentCount++;
                }

                inspected++;
                child = TreeWalker.ControlViewWalker.GetNextSibling(child);
            }

            return buttonCount >= 2 && contentCount == 0;
        }
        catch
        {
            return false;
        }
    }

    private static ControlType? SafeGetControlType(AutomationElement element)
    {
        try
        {
            return element.Current.ControlType;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsNonTextControlType(ControlType? controlType)
    {
        return controlType == ControlType.ScrollBar
            || controlType == ControlType.Thumb
            || controlType == ControlType.Slider
            || controlType == ControlType.TitleBar;
    }

    private static bool IsTrailingChromeControlType(ControlType? controlType)
    {
        return controlType == ControlType.Button
            || controlType == ControlType.ToolBar
            || controlType == ControlType.Menu
            || controlType == ControlType.MenuBar
            || controlType == ControlType.MenuItem
            || controlType == ControlType.Tab
            || controlType == ControlType.TabItem
            || controlType == ControlType.StatusBar
            || controlType == ControlType.ScrollBar
            || controlType == ControlType.Thumb
            || controlType == ControlType.Slider;
    }

    private static void TryGetWindowProcessAndRoot(NativeMethods.POINT pt, out IntPtr rootHwnd, out uint processId)
    {
        rootHwnd = IntPtr.Zero;
        processId = 0;
        try
        {
            var hwnd = NativeMethods.WindowFromPoint(pt);
            if (hwnd != IntPtr.Zero)
            {
                rootHwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
                if (rootHwnd == IntPtr.Zero) rootHwnd = hwnd;
                NativeMethods.GetWindowThreadProcessId(rootHwnd, out processId);
            }
        }
        catch { }
    }

    private static bool MatchesTargetWindow(
        AutomationElement focusedElement,
        IntPtr endRootHwnd,
        uint endProcessId,
        IntPtr startRootHwnd,
        uint startProcessId)
    {
        try
        {
            int focusedPid = focusedElement.Current.ProcessId;
            if (focusedPid > 0)
            {
                if ((endProcessId > 0 && (uint)focusedPid == endProcessId) ||
                    (startProcessId > 0 && (uint)focusedPid == startProcessId))
                {
                    return true;
                }
            }

            int focusedHwndInt = focusedElement.Current.NativeWindowHandle;
            if (focusedHwndInt != 0)
            {
                var focusedRoot = NativeMethods.GetAncestor(new IntPtr(focusedHwndInt), NativeMethods.GA_ROOT);
                if ((endRootHwnd != IntPtr.Zero && focusedRoot == endRootHwnd) ||
                    (startRootHwnd != IntPtr.Zero && focusedRoot == startRootHwnd))
                {
                    return true;
                }
            }
        }
        catch { }

        return endRootHwnd == IntPtr.Zero && startRootHwnd == IntPtr.Zero;
    }

    private static string? TryGetSelectedTextFromWin32Edit(NativeMethods.POINT pt)
    {
        try
        {
            var hwnd = NativeMethods.WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero) return null;

            var className = new StringBuilder(64);
            if (GetClassName(hwnd, className, className.Capacity) <= 0) return null;
            if (!className.ToString().Equals("Edit", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var selStartBuf = Marshal.AllocHGlobal(sizeof(int));
            var selEndBuf = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(selStartBuf, 0);
                Marshal.WriteInt32(selEndBuf, 0);

                if (SendMessageTimeout(hwnd, EM_GETSEL, selStartBuf, selEndBuf, SMTO_ABORTIFHUNG, 100, out _) == IntPtr.Zero)
                {
                    return null;
                }

                int selStart = Marshal.ReadInt32(selStartBuf);
                int selEnd = Marshal.ReadInt32(selEndBuf);
                if (selEnd <= selStart) return null;

                if (SendMessageTimeout(hwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out var lenPtr) == IntPtr.Zero)
                {
                    return null;
                }

                int totalLen = lenPtr.ToInt32();
                if (totalLen <= 0 || selStart >= totalLen) return null;

                var buffer = new StringBuilder(totalLen + 2);
                if (SendMessageTimeout(hwnd, WM_GETTEXT, new IntPtr(buffer.Capacity), buffer, SMTO_ABORTIFHUNG, 100, out _) == IntPtr.Zero)
                {
                    return null;
                }

                string fullText = buffer.ToString();
                int safeStart = Math.Clamp(selStart, 0, fullText.Length);
                int safeEnd = Math.Clamp(selEnd, safeStart, fullText.Length);
                if (safeEnd <= safeStart) return null;

                string selected = fullText[safeStart..safeEnd].Trim();
                return string.IsNullOrWhiteSpace(selected) ? null : selected;
            }
            finally
            {
                Marshal.FreeHGlobal(selStartBuf);
                Marshal.FreeHGlobal(selEndBuf);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 選択位置の探索に使用する物理座標のサンプリング順序を生成します。
    /// ドラッグ時は行末余白での取りこぼしを防ぐため「終点 → 中点 → 始点」の順で試します。
    /// </summary>
    internal static NativeMethods.POINT[] BuildSamplePoints(
        NativeMethods.POINT startPt,
        NativeMethods.POINT endPt,
        bool isMultiClick)
    {
        if (isMultiClick || (startPt.X == endPt.X && startPt.Y == endPt.Y))
        {
            return [endPt];
        }

        var midPt = new NativeMethods.POINT
        {
            X = startPt.X + ((endPt.X - startPt.X) / 2),
            Y = startPt.Y + ((endPt.Y - startPt.Y) / 2)
        };

        var points = new List<NativeMethods.POINT>(3) { endPt };
        if (midPt.X != endPt.X || midPt.Y != endPt.Y)
        {
            points.Add(midPt);
        }
        if ((startPt.X != endPt.X || startPt.Y != endPt.Y) &&
            (startPt.X != midPt.X || startPt.Y != midPt.Y))
        {
            points.Add(startPt);
        }

        return points.ToArray();
    }

    /// <summary>
    /// DPI スケールに応じたドラッグ選択判定の最小移動ピクセル数を算出します。
    /// </summary>
    internal static int CalculateMinDragDistancePx(double scaleX)
    {
        return Math.Max(6, (int)Math.Round(8.0 * Math.Max(1.0, scaleX)));
    }

    /// <summary>
    /// 選択テキストのバウンディング矩形群が、ドラッグ軌跡（始点〜終点）の近傍にあるかを判定します。
    /// </summary>
    internal static bool IsPointCloseToAnyRect(
        NativeMethods.POINT startPt,
        NativeMethods.POINT endPt,
        Rect[] boundingRects,
        double paddingPx)
    {
        double dragLeft = Math.Min(startPt.X, endPt.X) - paddingPx;
        double dragTop = Math.Min(startPt.Y, endPt.Y) - paddingPx;
        double dragRight = Math.Max(startPt.X, endPt.X) + paddingPx;
        double dragBottom = Math.Max(startPt.Y, endPt.Y) + paddingPx;
        var dragArea = new Rect(dragLeft, dragTop, Math.Max(1, dragRight - dragLeft), Math.Max(1, dragBottom - dragTop));

        bool hasValidRect = false;
        foreach (var rect in boundingRects)
        {
            if (rect.IsEmpty || double.IsNaN(rect.X) || double.IsNaN(rect.Y) || rect.Width <= 0 || rect.Height <= 0)
            {
                continue;
            }

            hasValidRect = true;
            if (dragArea.IntersectsWith(rect))
            {
                return true;
            }
        }

        // 有効な矩形が 1 つも返らなかったプロバイダでは誤除外しない
        return !hasValidRect;
    }

    /// <summary>
    /// 複数の選択レンジから得られた文字列を、空要素を除外して結合します。
    /// </summary>
    internal static string JoinSelectionTexts(IEnumerable<string?> segments)
    {
        var sb = new StringBuilder();
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment)) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(segment.Trim());
        }
        return sb.ToString();
    }

    /// <summary>
    /// 行が絵文字のみで構成されているか（Discord クイックリアクション等）を判定します。
    /// </summary>
    internal static bool IsStandaloneEmojiLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        string trimmed = line.Trim();
        if (trimmed.Length > 16) return false;

        bool hasEmojiRune = false;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            int v = rune.Value;
            // バリエーションセレクタ・ZWJ・肌色修飾子・囲み記号はスキップ
            if (v is 0xFE0E or 0xFE0F or 0x200D or 0x20E3 or (>= 0x1F3FB and <= 0x1F3FF))
            {
                continue;
            }

            if (v is (>= 0x1F000 and <= 0x1FAFF) or (>= 0x2600 and <= 0x27BF) or (>= 0x2300 and <= 0x23FF))
            {
                hasEmojiRune = true;
                continue;
            }

            return false;
        }

        return hasEmojiRune;
    }

    /// <summary>
    /// 選択テキストから不可視のゼロ幅文字を除去し、Discord 等のトリプルクリック時に混入する
    /// 末尾のアクションツールバー（リアクション追加・返信・転送・その他・返信にジャンプ・後続要素）を除去します。
    /// 純粋なツールバー UI のみが選択された場合は <c>null</c> を返します。
    /// </summary>
    internal static string? SanitizeSelectionText(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

        string normalized = rawText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\u200B", string.Empty, StringComparison.Ordinal)
            .Replace("\u200C", string.Empty, StringComparison.Ordinal)
            .Replace("\uFEFF", string.Empty, StringComparison.Ordinal);

        string[] lines = normalized.Split('\n');
        int cutIndex = FindTrailingChatActionBarStart(lines);
        if (cutIndex >= 0)
        {
            int end = cutIndex;
            while (end > 0 && string.IsNullOrWhiteSpace(lines[end - 1]))
            {
                end--;
            }

            if (end <= 0)
            {
                // 本文がなくツールバー UI のみが選択されていた場合は表示を抑止
                return null;
            }

            string cleaned = string.Join('\n', lines, 0, end).Trim();
            return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
        }

        return normalized.Trim();
    }

    private static int FindTrailingChatActionBarStart(string[] lines)
    {
        if (lines.Length < 2) return -1;

        int firstStrongIndex = -1;
        int strongCount = 0;
        int commonCount = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0) continue;

            if (StrongChatActionLabels.Contains(trimmed))
            {
                if (firstStrongIndex < 0) firstStrongIndex = i;
                strongCount++;
            }

            if (CommonChatActionLabels.Contains(trimmed))
            {
                commonCount++;
            }
        }

        // シグナル A: 「リアクションを追加」「返信にジャンプ」等の高信頼ラベルを含むアクションバー
        if (firstStrongIndex >= 0)
        {
            bool precededByEmoji = firstStrongIndex > 0 && IsStandaloneEmojiLine(lines[firstStrongIndex - 1]);
            if (strongCount >= 2 || (strongCount >= 1 && (commonCount >= 2 || precededByEmoji)))
            {
                int cutIndex = firstStrongIndex;
                // 「👍\nリアクションを追加」のように直前 1 行のクイックリアクション絵文字も含めて除外
                if (cutIndex > 0 && IsStandaloneEmojiLine(lines[cutIndex - 1]))
                {
                    cutIndex--;
                }
                return cutIndex;
            }
        }

        // シグナル B: 異なる 2 種以上の重複アクションラベル（「返信\n返信」「転送\n転送」「その他\nその他」等）
        int firstDuplicatedIndex = -1;
        var duplicatedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < lines.Length - 1; i++)
        {
            string cur = lines[i].Trim();
            if (cur.Length == 0 || !CommonChatActionLabels.Contains(cur)) continue;

            string next = lines[i + 1].Trim();
            if (cur.Equals(next, StringComparison.OrdinalIgnoreCase))
            {
                if (firstDuplicatedIndex < 0) firstDuplicatedIndex = i;
                duplicatedLabels.Add(cur);
            }
        }

        if (duplicatedLabels.Count >= 2 && firstDuplicatedIndex >= 0)
        {
            return firstDuplicatedIndex;
        }

        return -1;
    }

    public void Dispose()
    {
        Stop();
        if (_toolbar != null)
        {
            try
            {
                var app = System.Windows.Application.Current;
                app?.Dispatcher.InvokeAsync(() =>
                {
                    _toolbar?.Close();
                    _toolbar = null;
                });
            }
            catch { }
        }
        GC.SuppressFinalize(this);
    }
}
