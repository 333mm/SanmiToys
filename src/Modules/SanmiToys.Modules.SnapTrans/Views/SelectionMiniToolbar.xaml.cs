using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SanmiToys.Core;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Models;
using SanmiToys.Modules.SnapTrans.Services;
using Wpf.Ui.Controls;
using WpfColor = System.Windows.Media.Color;

namespace SanmiToys.Modules.SnapTrans.Views;

/// <summary>
/// 選択テキストの近傍に表示するミニツールバー（翻訳・コピー）。
/// 非ブロッキングクリップボード操作・翻訳キャンセル制御・待機中ローディングピル表示に対応します。
/// </summary>
public partial class SelectionMiniToolbar : Window
{
    private static readonly SolidColorBrush DarkBgBrush = CreateFrozenBrush(WpfColor.FromArgb(0xE8, 0x18, 0x19, 0x1F));
    private static readonly SolidColorBrush DarkBorderBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkDividerBrush = CreateFrozenBrush(WpfColor.FromArgb(0x17, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkTextBrush = CreateFrozenBrush(WpfColor.FromRgb(0xF1, 0xF5, 0xF9));
    private static readonly SolidColorBrush DarkIconBrush = CreateFrozenBrush(WpfColor.FromArgb(0xC7, 0xF1, 0xF5, 0xF9));
    private static readonly SolidColorBrush DarkHoverBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkPressedBrush = CreateFrozenBrush(WpfColor.FromArgb(0x29, 0xFF, 0xFF, 0xFF));
    private static readonly DropShadowEffect DarkShadowEffect = CreateFrozenShadow(Colors.Black, blurRadius: 6, shadowDepth: 1.5, opacity: 0.32);

    private static readonly SolidColorBrush LightBgBrush = CreateFrozenBrush(WpfColor.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightBorderBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1A, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightDividerBrush = CreateFrozenBrush(WpfColor.FromArgb(0x14, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightTextBrush = CreateFrozenBrush(WpfColor.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightIconBrush = CreateFrozenBrush(WpfColor.FromArgb(0xC7, 0x1E, 0x29, 0x3B));
    private static readonly SolidColorBrush LightHoverBrush = CreateFrozenBrush(WpfColor.FromArgb(0x12, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightPressedBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1F, 0x0F, 0x17, 0x2A));
    private static readonly DropShadowEffect LightShadowEffect = CreateFrozenShadow(WpfColor.FromRgb(0x0F, 0x17, 0x2A), blurRadius: 6, shadowDepth: 1.5, opacity: 0.16);

    private string _selectedText = string.Empty;
    private readonly SnapTransSettings _settings;
    private readonly TranslationService _translationService;
    private readonly TextToSpeechService _ttsService;
    private readonly Style _defaultIconButtonStyle;
    private readonly Style _copiedButtonStyle;

    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isCopying;
    private bool _isClosed;
    private CancellationTokenSource? _translateCts;
    private long _translateSequence;
    private int _lastPhysLeft;
    private int _lastPhysTop;
    private bool? _appliedLightTheme;

    public SelectionMiniToolbar(
        SnapTransSettings settings,
        TranslationService translationService,
        TextToSpeechService ttsService)
    {
        InitializeComponent();

        _settings = settings;
        _translationService = translationService;
        _ttsService = ttsService;

        _defaultIconButtonStyle = (Style)FindResource("PillIconButtonStyle");
        _copiedButtonStyle = (Style)FindResource("PillCopiedButtonStyle");

        ApplyTheme();
        SystemThemeService.Instance.ThemeChanged += OnSystemThemeChanged;

        WindowBackdropCompatibilityHelper.EnsureTransparentPopupCompatibility(this);

        this.SourceInitialized += (s, e) =>
        {
            var helper = new WindowInteropHelper(this);
            _hwnd = helper.Handle;
            if (_hwnd != IntPtr.Zero)
            {
                int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
                NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE,
                    exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
            }
        };

        this.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape) HideToolbar();
        };

        this.Closed += (s, e) =>
        {
            _isClosed = true;
            IsShowing = false;
            SystemThemeService.Instance.ThemeChanged -= OnSystemThemeChanged;
            _translateCts?.Cancel();
            _translateCts?.Dispose();
            _translateCts = null;
        };
    }

    /// <summary>
    /// ツールバーが表示中かどうか。スレッドセーフな判定用フラグ。
    /// </summary>
    public bool IsShowing { get; private set; }

    public void ShowAt(string selectedText, double screenX, double screenY)
    {
        _selectedText = selectedText;
        _isCopying = false;
        ApplyTheme();
        CopyIcon.Symbol = SymbolRegular.Copy24;
        CopyButton.Style = _defaultIconButtonStyle;

        SetPosition(screenX, screenY);

        if (!this.IsVisible)
        {
            this.Show();
        }
        IsShowing = true;
        UiAnimationHelper.AnimateEntrance(CardBorder, offsetY: 6, fromScale: 0.92, durationMs: 185);

        try
        {
            if (_hwnd == IntPtr.Zero)
            {
                _hwnd = new WindowInteropHelper(this).Handle;
            }
            if (_hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, _lastPhysLeft, _lastPhysTop, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
        }
        catch { }
    }

    public void HideToolbar()
    {
        IsShowing = false;
        if (this.IsVisible)
        {
            this.Hide();
        }
    }

    /// <summary>
    /// 物理スクリーン座標（カーソル位置等）を基準に、対象モニタのワークエリア内へ収まるようミニツールバーを配置します。
    /// </summary>
    public void SetPosition(double screenX, double screenY)
    {
        int physCursorX = (int)Math.Round(screenX);
        int physCursorY = (int)Math.Round(screenY);
        var (_, workPhys, scaleX, scaleY) = ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(physCursorX, physCursorY);

        double estimatedWidthDip = this.ActualWidth > 0 ? this.ActualWidth : 74.0;
        double estimatedHeightDip = this.ActualHeight > 0 ? this.ActualHeight : 38.0;
        double widthPhys = estimatedWidthDip * scaleX;
        double heightPhys = estimatedHeightDip * scaleY;
        double marginX = 8.0 * scaleX;
        double marginY = 8.0 * scaleY;

        double targetPhysX = screenX - (widthPhys / 2.0);
        double targetPhysY = screenY - heightPhys - (10.0 * scaleY); // カーソル上部

        // ワークエリア上部に見切れる場合はカーソルの下に配置
        if (targetPhysY < workPhys.Top + (10.0 * scaleY))
        {
            targetPhysY = screenY + (22.0 * scaleY);
        }

        // 対象モニタのワークエリア外はみ出しをクランプ（負座標・高DPI対応）
        var (clampedPhysX, clampedPhysY) = ResultOverlay.CalculateClampedPosition(
            targetPhysX,
            targetPhysY,
            widthPhys,
            heightPhys,
            workPhys,
            marginX,
            marginY);

        _lastPhysLeft = (int)Math.Round(clampedPhysX);
        _lastPhysTop = (int)Math.Round(clampedPhysY);

        this.Left = clampedPhysX / scaleX;
        this.Top = clampedPhysY / scaleY;
    }

    public bool ContainsScreenPoint(int screenX, int screenY)
    {
        if (!IsShowing || _hwnd == IntPtr.Zero) return false;

        // 1. ウィンドウの物理スクリーン矩形で高速判定（最頻パス）
        if (NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            if (screenX >= rect.Left && screenX <= rect.Right &&
                screenY >= rect.Top && screenY <= rect.Bottom)
            {
                return true;
            }
        }

        // 2. フォールバック: マウス位置のウィンドウハンドル判定
        var pt = new NativeMethods.POINT { X = screenX, Y = screenY };
        var clickedHwnd = NativeMethods.WindowFromPoint(pt);
        if (clickedHwnd != IntPtr.Zero)
        {
            var root = NativeMethods.GetAncestor(clickedHwnd, NativeMethods.GA_ROOT);
            if (root == _hwnd || clickedHwnd == _hwnd)
            {
                return true;
            }
        }

        return false;
    }

    private void OnTranslateClicked(object sender, RoutedEventArgs e)
    {
        double currentX = this.Left;
        double currentY = this.Top;
        int physLeft = _lastPhysLeft;
        int physTop = _lastPhysTop;
        if (_hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out var tbRect))
        {
            physLeft = tbRect.Left;
            physTop = tbRect.Top;
        }
        string textToTranslate = _selectedText;

        HideToolbar();

        if (string.IsNullOrWhiteSpace(textToTranslate))
        {
            return;
        }

        // 先行の翻訳リクエストが進行中なら即座にキャンセルして新しい翻訳を優先
        _translateCts?.Cancel();
        _translateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _translateCts = cts;
        long seq = Interlocked.Increment(ref _translateSequence);

        // 0ms で小さな読み込みスピナーピルを同位置へ表示（Esc でキャンセル可能）
        TranslationLoadingIndicator.ShowShared(currentX, currentY, () =>
        {
            if (Interlocked.Read(ref _translateSequence) == seq)
            {
                try { cts.Cancel(); } catch { }
            }
        });

        _ = Task.Run(async () =>
        {
            try
            {
                var translation = await _translationService.TranslateDetailedAsync(textToTranslate, _settings, cts.Token).ConfigureAwait(false);
                string translatedText = translation.Text;

                if (cts.IsCancellationRequested || Interlocked.Read(ref _translateSequence) != seq)
                {
                    return;
                }

                if (_settings.AutoCopyToClipboard && _settings.CopyTranslationToClipboard)
                {
                    _ = FastClipboardHelper.SetTextAsync(translatedText);
                }

                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (Interlocked.Read(ref _translateSequence) != seq) return;

                    TranslationLoadingIndicator.HideShared();

                    var overlay = new ResultOverlay(translation, _ttsService);
                    overlay.SetPositionFromPhysicalPoint(physLeft, physTop);
                    overlay.Show();
                    try { overlay.Activate(); } catch { }

                    if (_settings.AutoSpeakResult)
                    {
                        _ttsService.Speak(translatedText);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                if (Interlocked.Read(ref _translateSequence) == seq)
                {
                    TranslationLoadingIndicator.HideShared();
                }
            }
            catch (Exception ex)
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (Interlocked.Read(ref _translateSequence) == seq)
                    {
                        TranslationLoadingIndicator.HideShared();
                    }
                    ErrorDialogService.ShowError(
                        SanmiToys.Core.Services.LocalizationService.Instance["SnapTrans_Error_TranslationFailed"],
                        ex.Message,
                        ex);
                });
            }
        });
    }

    private async void OnCopyClicked(object sender, RoutedEventArgs e)
    {
        if (_isCopying) return;
        _isCopying = true;

        string textToCopy = _selectedText;
        // 押下直後に 0ms でエメラルドチェックマークへ切り替え、UI スレッドを止めずにコピー完了させる
        CopyIcon.Symbol = SymbolRegular.Checkmark24;
        CopyButton.Style = _copiedButtonStyle;
        UiAnimationHelper.AnimatePop(CopyButton, fromScale: 0.74, durationMs: 190);

        try
        {
            var copyTask = FastClipboardHelper.SetTextAsync(textToCopy);
            var feedbackTask = Task.Delay(140);
            await Task.WhenAll(copyTask, feedbackTask);
        }
        catch { }
        finally
        {
            _isCopying = false;
            HideToolbar();
        }
    }

    private void OnSystemThemeChanged()
    {
        if (_isClosed) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosed)
            {
                ApplyTheme();
            }
        });
    }

    private void ApplyTheme()
    {
        bool isLight = SystemThemeService.Instance.IsAppLightTheme;
        if (_appliedLightTheme == isLight) return;
        _appliedLightTheme = isLight;

        if (isLight)
        {
            Resources["PillBackgroundBrush"] = LightBgBrush;
            Resources["PillBorderBrush"] = LightBorderBrush;
            Resources["PillDividerBrush"] = LightDividerBrush;
            Resources["PillTextBrush"] = LightTextBrush;
            Resources["PillIconBrush"] = LightIconBrush;
            Resources["PillButtonHoverBrush"] = LightHoverBrush;
            Resources["PillButtonPressedBrush"] = LightPressedBrush;
            CardBorder.Effect = LightShadowEffect;
        }
        else
        {
            Resources["PillBackgroundBrush"] = DarkBgBrush;
            Resources["PillBorderBrush"] = DarkBorderBrush;
            Resources["PillDividerBrush"] = DarkDividerBrush;
            Resources["PillTextBrush"] = DarkTextBrush;
            Resources["PillIconBrush"] = DarkIconBrush;
            Resources["PillButtonHoverBrush"] = DarkHoverBrush;
            Resources["PillButtonPressedBrush"] = DarkPressedBrush;
            CardBorder.Effect = DarkShadowEffect;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect CreateFrozenShadow(WpfColor color, double blurRadius, double shadowDepth, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = color,
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Opacity = opacity,
            RenderingBias = RenderingBias.Performance
        };
        effect.Freeze();
        return effect;
    }
}
