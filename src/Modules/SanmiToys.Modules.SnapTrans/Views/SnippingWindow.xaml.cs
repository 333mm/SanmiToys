using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using SanmiToys.Core;
using SanmiToys.Core.Helpers;
using SanmiToys.Modules.SnapTrans.Models;
using SanmiToys.Modules.SnapTrans.Services;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using Point = System.Windows.Point;

namespace SanmiToys.Modules.SnapTrans.Views;

public partial class SnippingWindow : Window
{
    private const uint VkEscape = 0x1B;

    private static CancellationTokenSource? _activeCts;
    private static long _activeSequence;

    private readonly SnapTransSettings _settings;
    private readonly OcrService _ocrService;
    private readonly TranslationService _translationService;
    private readonly TextToSpeechService _ttsService;

    private readonly Bitmap _capturedFullBitmap;
    private readonly System.Drawing.Rectangle _virtualBounds;
    private Point _startPoint;
    private bool _isDragging = false;
    private bool _isClosing = false;
    private IntPtr _escapeHookId = IntPtr.Zero;
    private NativeMethods.LowLevelKeyboardProc? _escapeHookProc;

    public SnippingWindow(Bitmap capturedFullBitmap, System.Drawing.Rectangle virtualBounds, SnapTransSettings settings, OcrService ocrService, TranslationService translationService, TextToSpeechService ttsService)
    {
        InitializeComponent();
        _settings = settings;
        _ocrService = ocrService;
        _translationService = translationService;
        _ttsService = ttsService;

        _virtualBounds = virtualBounds;
        _capturedFullBitmap = capturedFullBitmap;

        this.Left = _virtualBounds.Left;
        this.Top = _virtualBounds.Top;
        this.Width = _virtualBounds.Width;
        this.Height = _virtualBounds.Height;

        SanmiToys.Core.Helpers.WindowBackdropCompatibilityHelper.EnsureTransparentPopupCompatibility(this);

        this.SourceInitialized += (s, e) =>
        {
            var helper = new WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;
            int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
                exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        };

        this.Loaded += (_, _) =>
        {
            StartEscapeHook();
            if (UiAnimationHelper.IsAnimationEnabled && this.Content is UIElement rootContent)
            {
                rootContent.BeginAnimation(
                    UIElement.OpacityProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(130))
                    {
                        EasingFunction = UiAnimationHelper.GetCubicEaseOut()
                    });
            }
        };

        this.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };

        this.Closed += (s, e) =>
        {
            _isClosing = true;
            _isDragging = false;
            StopEscapeHook();
            _capturedFullBitmap.Dispose();
        };
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        _isDragging = false;
        StopEscapeHook();
        try
        {
            Close();
        }
        catch { }
    }

    private void StartEscapeHook()
    {
        if (_escapeHookId != IntPtr.Zero || _isClosing) return;

        try
        {
            _escapeHookProc = EscapeHookCallback;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            var hModule = curModule != null ? NativeMethods.GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
            _escapeHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _escapeHookProc, hModule, 0);
        }
        catch
        {
            _escapeHookId = IntPtr.Zero;
            _escapeHookProc = null;
        }
    }

    private void StopEscapeHook()
    {
        if (_escapeHookId != IntPtr.Zero)
        {
            try
            {
                NativeMethods.UnhookWindowsHookEx(_escapeHookId);
            }
            catch { }
            _escapeHookId = IntPtr.Zero;
            _escapeHookProc = null;
        }
    }

    private IntPtr EscapeHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_isClosing)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                if (kbd.vkCode == VkEscape)
                {
                    Dispatcher.InvokeAsync(SafeClose);
                }
            }
        }

        return NativeMethods.CallNextHookEx(_escapeHookId, nCode, wParam, lParam);
    }

    private static void CancelPendingTranslation(long seq)
    {
        if (Interlocked.Read(ref _activeSequence) != seq) return;
        try
        {
            _activeCts?.Cancel();
        }
        catch { }
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right)
        {
            SafeClose();
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        _startPoint = e.GetPosition(this);
        _isDragging = true;
        SelectionRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionRect, _startPoint.X);
        Canvas.SetTop(SelectionRect, _startPoint.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;

        var currentPoint = e.GetPosition(this);
        var x = Math.Min(currentPoint.X, _startPoint.X);
        var y = Math.Min(currentPoint.Y, _startPoint.Y);
        var w = Math.Abs(currentPoint.X - _startPoint.X);
        var h = Math.Abs(currentPoint.Y - _startPoint.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;

        var x = Canvas.GetLeft(SelectionRect);
        var y = Canvas.GetTop(SelectionRect);
        var w = SelectionRect.Width;
        var h = SelectionRect.Height;

        if (w < 10 || h < 10)
        {
            SafeClose();
            return;
        }

        // WPF論理座標からビットマップ物理ピクセル座標へ正確にスケール変換（DPIスケーリング完全対応）
        double scaleX = (double)_capturedFullBitmap.Width / Math.Max(1, this.ActualWidth > 0 ? this.ActualWidth : this.Width);
        double scaleY = (double)_capturedFullBitmap.Height / Math.Max(1, this.ActualHeight > 0 ? this.ActualHeight : this.Height);

        int cropX = (int)Math.Max(0, Math.Min(x * scaleX, _capturedFullBitmap.Width - 1));
        int cropY = (int)Math.Max(0, Math.Min(y * scaleY, _capturedFullBitmap.Height - 1));
        int cropW = (int)Math.Min(w * scaleX, _capturedFullBitmap.Width - cropX);
        int cropH = (int)Math.Min(h * scaleY, _capturedFullBitmap.Height - cropY);

        if (cropW < 5 || cropH < 5)
        {
            SafeClose();
            return;
        }

        // クロップビットマップをメモリに抽出
        var croppedBitmap = new Bitmap(cropW, cropH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(croppedBitmap))
        {
            g.DrawImage(_capturedFullBitmap, 
                new System.Drawing.Rectangle(0, 0, cropW, cropH),
                new System.Drawing.Rectangle(cropX, cropY, cropW, cropH),
                GraphicsUnit.Pixel);
        }

        double overlayPosX = this.Left + x;
        double overlayPosY = this.Top + y + h + 10;

        Point anchorTopLeftPhys;
        Point anchorBottomRightPhys;
        try
        {
            anchorTopLeftPhys = this.PointToScreen(new Point(x, y));
            anchorBottomRightPhys = this.PointToScreen(new Point(x + w, y + h));
        }
        catch
        {
            anchorTopLeftPhys = new Point(this.Left + x, this.Top + y);
            anchorBottomRightPhys = new Point(this.Left + x + w, this.Top + y + h);
        }

        int anchorLeft = (int)Math.Round(Math.Min(anchorTopLeftPhys.X, anchorBottomRightPhys.X));
        int anchorTop = (int)Math.Round(Math.Min(anchorTopLeftPhys.Y, anchorBottomRightPhys.Y));
        int anchorRight = (int)Math.Round(Math.Max(anchorTopLeftPhys.X, anchorBottomRightPhys.X));
        int anchorBottom = (int)Math.Round(Math.Max(anchorTopLeftPhys.Y, anchorBottomRightPhys.Y));

        // 先行のスニッピング翻訳が進行中ならキャンセルし、今回の処理に世代・キャンセルトークンを割り当てる
        try { _activeCts?.Cancel(); } catch { }
        try { _activeCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        long seq = Interlocked.Increment(ref _activeSequence);

        // スニッピング画面を即座に破棄・終了し、読み込みインジケーターを表示（Esc でキャンセル可能）
        SafeClose();
        TranslationLoadingIndicator.ShowShared(overlayPosX, overlayPosY, () => CancelPendingTranslation(seq));

        // バックグラウンドで完全非同期に OCR & 翻訳を実行
        _ = Task.Run(async () =>
        {
            try
            {
                using (croppedBitmap)
                {
                    var ocrDetails = await _ocrService.PerformOcrDetailedAsync(croppedBitmap, _settings.OcrLanguage, cts.Token);
                    if (cts.IsCancellationRequested || Interlocked.Read(ref _activeSequence) != seq)
                    {
                        return;
                    }

                    if (!ocrDetails.Success)
                    {
                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                        {
                            if (Interlocked.Read(ref _activeSequence) == seq)
                            {
                                TranslationLoadingIndicator.HideShared();
                            }
                            if (cts.IsCancellationRequested || Interlocked.Read(ref _activeSequence) != seq) return;
                            ErrorDialogService.ShowError(
                                SanmiToys.Core.Services.LocalizationService.Instance["SnapTrans_Error_OcrFailed"],
                                ocrDetails.ErrorMessage,
                                ocrDetails.ErrorCode,
                                ocrDetails.Diagnostics);
                        });
                        return;
                    }

                    string ocrText = ocrDetails.Text;

                    if (_settings.AutoCopyToClipboard && _settings.CopyOcrToClipboard && !_settings.CopyTranslationToClipboard)
                    {
                        _ = FastClipboardHelper.SetTextAsync(ocrText);
                    }

                    var translation = await _translationService.TranslateDetailedAsync(ocrText, _settings, cts.Token);
                    string translatedText = translation.Text;
                    if (cts.IsCancellationRequested || Interlocked.Read(ref _activeSequence) != seq)
                    {
                        return;
                    }

                    if (_settings.AutoCopyToClipboard && _settings.CopyTranslationToClipboard)
                    {
                        _ = FastClipboardHelper.SetTextAsync(translatedText);
                    }

                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        if (cts.IsCancellationRequested || Interlocked.Read(ref _activeSequence) != seq) return;
                        TranslationLoadingIndicator.HideShared();

                        var overlay = new ResultOverlay(translation, _ttsService);
                        overlay.SetPositionFromPhysicalAnchor(anchorLeft, anchorTop, anchorRight, anchorBottom, preferBelow: true);
                        overlay.Show();
                        try { overlay.Activate(); } catch { }

                        if (_settings.AutoSpeakResult)
                        {
                            _ttsService.Speak(translatedText);
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
                if (Interlocked.Read(ref _activeSequence) == seq)
                {
                    TranslationLoadingIndicator.HideShared();
                }
            }
            catch (Exception ex)
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (Interlocked.Read(ref _activeSequence) == seq)
                    {
                        TranslationLoadingIndicator.HideShared();
                    }
                    if (cts.IsCancellationRequested || Interlocked.Read(ref _activeSequence) != seq) return;
                    ErrorDialogService.ShowError(
                        SanmiToys.Core.Services.LocalizationService.Instance["SnapTrans_Error_CaptureTranslation"],
                        ex.Message,
                        ex);
                });
            }
        });
    }
}
