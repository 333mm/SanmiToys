using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Services;
using Wpf.Ui.Controls;
using WpfColor = System.Windows.Media.Color;

namespace SanmiToys.Modules.SnapTrans.Views;

/// <summary>
/// 翻訳結果を表示するオーバーレイポップアップウィンドウ。
/// アプリ共通の <see cref="GlobalMouseHookService"/> と非ブロッキングクリップボード操作を利用して軽快に動作します。
/// PerMonitorV2 マルチモニタ環境でも画面端やタスクバーで見切れないよう、物理座標ベースで自動クランプ・上下反転を行います。
/// </summary>
public partial class ResultOverlay : Window
{
    private const double DefaultMaxWidthDip = 600.0;
    private const double DefaultMaxHeightDip = 500.0;
    private const double DefaultMaxScrollHeightDip = 350.0;
    private const double ScreenMarginDip = 10.0;
    private const double AnchorGapDip = 10.0;
    private const double HorizontalChromeHeightOverheadDip = 48.0;
    private const double VerticalChromeHeightOverheadDip = 88.0;
    private const double HorizontalLayoutMinWidthDip = 320.0;
    private const int HorizontalLayoutMaxDisplayUnits = 64;

    private static readonly SolidColorBrush DarkBgBrush = CreateFrozenBrush(WpfColor.FromArgb(0xE8, 0x18, 0x19, 0x1F));
    private static readonly SolidColorBrush DarkBorderBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkDividerBrush = CreateFrozenBrush(WpfColor.FromArgb(0x17, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkTextBrush = CreateFrozenBrush(WpfColor.FromRgb(0xF1, 0xF5, 0xF9));
    private static readonly SolidColorBrush DarkIconBrush = CreateFrozenBrush(WpfColor.FromArgb(0xC7, 0xF1, 0xF5, 0xF9));
    private static readonly SolidColorBrush DarkHoverBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkPressedBrush = CreateFrozenBrush(WpfColor.FromArgb(0x29, 0xFF, 0xFF, 0xFF));
    private static readonly DropShadowEffect DarkShadowEffect = CreateFrozenShadow(Colors.Black, blurRadius: 8, shadowDepth: 2, opacity: 0.35);

    private static readonly SolidColorBrush LightBgBrush = CreateFrozenBrush(WpfColor.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightBorderBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1A, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightDividerBrush = CreateFrozenBrush(WpfColor.FromArgb(0x14, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightTextBrush = CreateFrozenBrush(WpfColor.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightIconBrush = CreateFrozenBrush(WpfColor.FromArgb(0xC7, 0x1E, 0x29, 0x3B));
    private static readonly SolidColorBrush LightHoverBrush = CreateFrozenBrush(WpfColor.FromArgb(0x12, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush LightPressedBrush = CreateFrozenBrush(WpfColor.FromArgb(0x1F, 0x0F, 0x17, 0x2A));
    private static readonly DropShadowEffect LightShadowEffect = CreateFrozenShadow(WpfColor.FromRgb(0x0F, 0x17, 0x2A), blurRadius: 8, shadowDepth: 2, opacity: 0.16);

    private readonly string _text;
    private readonly TextToSpeechService? _ttsService;
    private readonly GlobalMouseHookHandler _mouseHandler;
    private readonly Style _defaultIconButtonStyle;
    private readonly Style _copiedButtonStyle;
    private readonly Style _pinActiveButtonStyle;

    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isMouseHookRegistered;
    private bool _isClosing;
    private bool _isPinned;
    private bool _isVisibleFlag;
    private bool _hasPhysicalAnchor;
    private bool _placeAdjacentToAnchor;
    private bool _preferBelow = true;
    private Rect _anchorPhysRect;
    private (int X, int Y)? _initialPhysPos;
    private bool _hasUserMoved;
    private bool _isReclamping;
    private bool? _appliedLightTheme;
    private bool? _appliedHorizontalLayout;

    public ResultOverlay(string text, TextToSpeechService? ttsService = null)
    {
        InitializeComponent();

        WindowBackdropCompatibilityHelper.EnsureTransparentPopupCompatibility(this);

        _text = text;
        _ttsService = ttsService;
        _mouseHandler = OnGlobalMouseHookEvent;
        _defaultIconButtonStyle = (Style)FindResource("PillIconButtonStyle");
        _copiedButtonStyle = (Style)FindResource("PillCopiedButtonStyle");
        _pinActiveButtonStyle = (Style)FindResource("PillPinActiveButtonStyle");

        ResultTextBox.Text = text;
        ApplyTheme();
        ApplyCompactLayout(ShouldUseHorizontalLayout(text, DefaultMaxWidthDip));
        SystemThemeService.Instance.ThemeChanged += OnSystemThemeChanged;

        this.SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_initialPhysPos is { } initPos && _hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(
                    _hwnd,
                    IntPtr.Zero,
                    initPos.X,
                    initPos.Y,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
        };

        this.Loaded += (_, _) =>
        {
            _isVisibleFlag = true;
            ReclampToMonitorWorkArea(useAnchor: !_hasUserMoved);
            RegisterMouseHook();
            UiAnimationHelper.AnimateEntrance(CardBorder, offsetY: 8, fromScale: 0.94, durationMs: 195);
            UiAnimationHelper.AnimateRotate(PinIcon, _isPinned ? 0.0 : -30.0, durationMs: 1);
            try { this.Activate(); } catch { }
        };

        this.SizeChanged += (_, _) =>
        {
            if (this.IsLoaded && !_hasUserMoved && !_isClosing)
            {
                ReclampToMonitorWorkArea(useAnchor: true);
            }
        };

        this.Closed += (_, _) =>
        {
            _isVisibleFlag = false;
            SystemThemeService.Instance.ThemeChanged -= OnSystemThemeChanged;
            UnregisterMouseHook();
        };

        this.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };

        this.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                _hasUserMoved = true;
                try { this.DragMove(); } catch { }
            }
        };

        // ウィンドウ外をクリック（フォーカス喪失）で自動的に閉じる（ピン留め時は維持）
        this.Deactivated += (_, _) =>
        {
            if (_isPinned || _isClosing) return;
            SafeClose();
        };
    }

    internal ResultOverlay(TranslationResult result, TextToSpeechService? ttsService)
        : this(result.Text, ttsService)
    {
        if (result.TargetLanguage == null || TranslationService.IsErrorResult(result.Text)) return;

        TranslationLanguages.Text = $"{GetLanguageName(result.SourceLanguage)} → {GetLanguageName(result.TargetLanguage)}";
        TranslationLanguages.Visibility = Visibility.Visible;
    }

    private static string GetLanguageName(string? languageCode)
    {
        var localization = LocalizationService.Instance;
        string unknown = localization["SnapTrans_UnknownLanguage"];
        if (string.IsNullOrWhiteSpace(languageCode)
            || languageCode.Equals("und", StringComparison.OrdinalIgnoreCase)
            || languageCode.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return unknown;

        try
        {
            var culture = CultureInfo.GetCultureInfo(TranslationService.ResolveTargetLanguage(languageCode));
            if (localization.EffectiveLanguageCode == "ja")
            {
                return culture.Name switch
                {
                    "zh-Hans" => "中国語（簡体字）",
                    "zh-Hant" => "中国語（繁体字）",
                    _ => culture.TwoLetterISOLanguageName switch
                    {
                        "ja" => "日本語",
                        "en" => "英語",
                        "zh" => "中国語",
                        "ko" => "韓国語",
                        "de" => "ドイツ語",
                        "fr" => "フランス語",
                        "es" => "スペイン語",
                        _ => culture.DisplayName
                    }
                };
            }

            return culture.DisplayName;
        }
        catch (CultureNotFoundException)
        {
            return unknown;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_isClosing && _hwnd != IntPtr.Zero)
        {
            ReclampToMonitorWorkArea(useAnchor: !_hasUserMoved);
        }
    }

    /// <summary>
    /// DIP 座標を指定して翻訳結果ウィンドウをワークエリア内に収まるよう配置します。
    /// </summary>
    public void SetPosition(double screenX, double screenY)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        int approxPhysX = (int)Math.Round(screenX * dpi.DpiScaleX);
        int approxPhysY = (int)Math.Round(screenY * dpi.DpiScaleY);

        var (_, workPhys, scaleX, scaleY) = ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(approxPhysX, approxPhysY);
        var workDip = new Rect(
            workPhys.Left / scaleX,
            workPhys.Top / scaleY,
            workPhys.Width / scaleX,
            workPhys.Height / scaleY);

        ApplyMaxDimensionsForWorkArea(workDip.Width, workDip.Height);
        var (estWidthDip, estHeightDip) = EstimateOverlaySizeDip();
        var (clampedLeftDip, clampedTopDip) = CalculateClampedPosition(
            screenX,
            screenY,
            estWidthDip,
            estHeightDip,
            workDip);

        _hasPhysicalAnchor = false;
        _placeAdjacentToAnchor = false;
        _initialPhysPos = (
            (int)Math.Round(clampedLeftDip * scaleX),
            (int)Math.Round(clampedTopDip * scaleY));

        this.Left = clampedLeftDip;
        this.Top = clampedTopDip;

        if (_hwnd != IntPtr.Zero)
        {
            ReclampToMonitorWorkArea(useAnchor: false);
        }
    }

    /// <summary>
    /// 物理スクリーン座標の起点位置（例: ミニツールバーの左上）を基準に、ワークエリア内へ自動クランプして配置します。
    /// </summary>
    public void SetPositionFromPhysicalPoint(int physicalX, int physicalY)
    {
        SetPositionFromPhysicalInternal(
            new Rect(physicalX, physicalY, 0, 0),
            placeAdjacent: false,
            preferBelow: true);
    }

    /// <summary>
    /// 物理スクリーン座標のアンカー矩形（例: スニッピング選択範囲）を基準に、
    /// ワークエリア内へ収まるよう配置します。下側で見切れる場合は自動的に上側へ反転します。
    /// </summary>
    public void SetPositionFromPhysicalAnchor(
        int anchorLeft,
        int anchorTop,
        int anchorRight,
        int anchorBottom,
        bool preferBelow = true)
    {
        double width = Math.Max(0, anchorRight - anchorLeft);
        double height = Math.Max(0, anchorBottom - anchorTop);
        SetPositionFromPhysicalInternal(
            new Rect(anchorLeft, anchorTop, width, height),
            placeAdjacent: true,
            preferBelow: preferBelow);
    }

    private void SetPositionFromPhysicalInternal(Rect anchorPhysRect, bool placeAdjacent, bool preferBelow)
    {
        _hasPhysicalAnchor = true;
        _placeAdjacentToAnchor = placeAdjacent;
        _preferBelow = preferBelow;
        _anchorPhysRect = anchorPhysRect;
        _hasUserMoved = false;

        int centerX = (int)Math.Round(anchorPhysRect.Left + anchorPhysRect.Width / 2.0);
        int centerY = (int)Math.Round(anchorPhysRect.Top + anchorPhysRect.Height / 2.0);

        var (_, workPhys, scaleX, scaleY) = ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(centerX, centerY);
        ApplyMaxDimensionsForWorkArea(workPhys.Width / scaleX, workPhys.Height / scaleY);

        var (estWidthDip, estHeightDip) = EstimateOverlaySizeDip();
        double estWidthPhys = estWidthDip * scaleX;
        double estHeightPhys = estHeightDip * scaleY;
        double marginX = ScreenMarginDip * scaleX;
        double marginY = ScreenMarginDip * scaleY;
        double gapY = AnchorGapDip * scaleY;

        var (physLeft, physTop) = placeAdjacent
            ? CalculateAnchoredPosition(anchorPhysRect, estWidthPhys, estHeightPhys, workPhys, marginX, marginY, gapY, preferBelow)
            : CalculateClampedPosition(anchorPhysRect.Left, anchorPhysRect.Top, estWidthPhys, estHeightPhys, workPhys, marginX, marginY);

        _initialPhysPos = ((int)Math.Round(physLeft), (int)Math.Round(physTop));
        this.Left = physLeft / scaleX;
        this.Top = physTop / scaleY;

        if (_hwnd != IntPtr.Zero)
        {
            ReclampToMonitorWorkArea(useAnchor: true);
        }
    }

    /// <summary>
    /// コンパクト・ピルデザイン（案C）において、テキストを横並びレイアウト（短文）にするか
    /// 縦積みレイアウト（長文・複数行・狭幅モニタ）にするかを判定します。
    /// </summary>
    internal static bool ShouldUseHorizontalLayout(
        string? text,
        double availableWidthDip = DefaultMaxWidthDip,
        int maxDisplayUnits = HorizontalLayoutMaxDisplayUnits)
    {
        if (availableWidthDip < HorizontalLayoutMinWidthDip)
        {
            return false;
        }

        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (text.Contains('\n') || text.Contains('\r'))
        {
            return false;
        }

        int units = 0;
        foreach (char c in text)
        {
            units += c > 0x00FF ? 2 : 1;
            if (units > maxDisplayUnits)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 対象モニタのワークエリアサイズ（DIP）に応じてオーバーレイおよびスクロール領域の最大サイズを算出します。
    /// </summary>
    internal static (double MaxWidth, double MaxHeight, double MaxScrollHeight) CalculateMaxOverlayDimensions(
        double workAreaDipWidth,
        double workAreaDipHeight,
        double marginDip = ScreenMarginDip,
        double minWidthDip = 172.0,
        double defaultMaxWidthDip = DefaultMaxWidthDip,
        double defaultMaxHeightDip = DefaultMaxHeightDip,
        double defaultMaxScrollHeightDip = DefaultMaxScrollHeightDip,
        double chromeHeightDip = VerticalChromeHeightOverheadDip)
    {
        double availableWidth = Math.Max(120.0, workAreaDipWidth - marginDip * 2.0);
        double maxWidth = Math.Min(defaultMaxWidthDip, availableWidth);
        if (maxWidth < minWidthDip && workAreaDipWidth - marginDip * 2.0 >= minWidthDip)
        {
            maxWidth = minWidthDip;
        }

        double availableHeight = Math.Max(100.0, workAreaDipHeight - marginDip * 2.0);
        double maxHeight = Math.Min(defaultMaxHeightDip, availableHeight);
        double maxScrollHeight = Math.Max(40.0, Math.Min(defaultMaxScrollHeightDip, maxHeight - chromeHeightDip));

        return (maxWidth, maxHeight, maxScrollHeight);
    }

    /// <summary>
    /// 指定された矩形位置をワークエリア境界内にクランプします（マルチモニタの負座標にも対応）。
    /// ウィンドウサイズがワークエリアより大きい場合は左上（開始位置）が見えるよう維持します。
    /// </summary>
    internal static (double Left, double Top) CalculateClampedPosition(
        double left,
        double top,
        double width,
        double height,
        Rect workArea,
        double marginX = ScreenMarginDip,
        double marginY = ScreenMarginDip)
    {
        double minLeft = workArea.Left + marginX;
        double maxLeft = Math.Max(minLeft, workArea.Right - width - marginX);
        double minTop = workArea.Top + marginY;
        double maxTop = Math.Max(minTop, workArea.Bottom - height - marginY);

        return (Math.Clamp(left, minLeft, maxLeft), Math.Clamp(top, minTop, maxTop));
    }

    /// <summary>
    /// アンカー矩形（選択範囲等）に隣接してウィンドウを配置する座標を算出します。
    /// 優先方向でワークエリア外にはみ出す場合は、反対側へ自動反転したうえで境界内へクランプします。
    /// </summary>
    internal static (double Left, double Top) CalculateAnchoredPosition(
        Rect anchorRect,
        double windowWidth,
        double windowHeight,
        Rect workArea,
        double marginX = ScreenMarginDip,
        double marginY = ScreenMarginDip,
        double gapY = AnchorGapDip,
        bool preferBelow = true)
    {
        double minLeft = workArea.Left + marginX;
        double maxLeft = Math.Max(minLeft, workArea.Right - windowWidth - marginX);
        double clampedLeft = Math.Clamp(anchorRect.Left, minLeft, maxLeft);

        double minTop = workArea.Top + marginY;
        double maxTop = Math.Max(minTop, workArea.Bottom - windowHeight - marginY);

        double belowTop = anchorRect.Bottom + gapY;
        double aboveTop = anchorRect.Top - windowHeight - gapY;
        bool fitsBelow = belowTop + windowHeight <= workArea.Bottom - marginY;
        bool fitsAbove = aboveTop >= minTop;

        double spaceBelow = workArea.Bottom - marginY - belowTop;
        double spaceAbove = anchorRect.Top - gapY - minTop;

        double chosenTop;
        if (preferBelow)
        {
            if (fitsBelow)
            {
                chosenTop = belowTop;
            }
            else if (fitsAbove)
            {
                chosenTop = aboveTop;
            }
            else
            {
                chosenTop = spaceAbove > spaceBelow ? aboveTop : belowTop;
            }
        }
        else
        {
            if (fitsAbove)
            {
                chosenTop = aboveTop;
            }
            else if (fitsBelow)
            {
                chosenTop = belowTop;
            }
            else
            {
                chosenTop = spaceBelow > spaceAbove ? belowTop : aboveTop;
            }
        }

        return (clampedLeft, Math.Clamp(chosenTop, minTop, maxTop));
    }

    private void ApplyMaxDimensionsForWorkArea(double workAreaDipWidth, double workAreaDipHeight)
    {
        var preliminary = CalculateMaxOverlayDimensions(
            workAreaDipWidth,
            workAreaDipHeight,
            ScreenMarginDip,
            MinWidth);

        bool useHorizontal = ShouldUseHorizontalLayout(_text, preliminary.MaxWidth);
        ApplyCompactLayout(useHorizontal);

        double chromeHeight = useHorizontal ? HorizontalChromeHeightOverheadDip : VerticalChromeHeightOverheadDip;
        if (TranslationLanguages.Visibility == Visibility.Visible)
            chromeHeight += 18.0;

        var (maxW, maxH, maxScrollH) = CalculateMaxOverlayDimensions(
            workAreaDipWidth,
            workAreaDipHeight,
            ScreenMarginDip,
            MinWidth,
            chromeHeightDip: chromeHeight);

        this.MaxWidth = maxW;
        this.MaxHeight = maxH;
        ResultScrollViewer.MaxHeight = maxScrollH;
    }

    private void ApplyCompactLayout(bool useHorizontal)
    {
        if (_appliedHorizontalLayout == useHorizontal) return;
        _appliedHorizontalLayout = useHorizontal;

        if (useHorizontal)
        {
            CardBorder.Padding = new Thickness(14, 9, 8, 9);

            Grid.SetRow(ResultScrollViewer, 0);
            Grid.SetColumn(ResultScrollViewer, 0);
            Grid.SetColumnSpan(ResultScrollViewer, 1);

            Grid.SetRow(ActionDivider, 0);
            Grid.SetColumn(ActionDivider, 1);
            Grid.SetColumnSpan(ActionDivider, 1);
            ActionDivider.Width = 1;
            ActionDivider.Height = 20;
            ActionDivider.Margin = new Thickness(10, 0, 6, 0);
            ActionDivider.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;

            Grid.SetRow(ActionPanel, 0);
            Grid.SetColumn(ActionPanel, 2);
            Grid.SetColumnSpan(ActionPanel, 1);
            ActionPanel.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            CardBorder.Padding = new Thickness(14, 11, 12, 8);

            Grid.SetRow(ResultScrollViewer, 0);
            Grid.SetColumn(ResultScrollViewer, 0);
            Grid.SetColumnSpan(ResultScrollViewer, 3);

            Grid.SetRow(ActionDivider, 2);
            Grid.SetColumn(ActionDivider, 0);
            Grid.SetColumnSpan(ActionDivider, 3);
            ActionDivider.Width = double.NaN;
            ActionDivider.Height = 1;
            ActionDivider.Margin = new Thickness(0, 9, 0, 6);
            ActionDivider.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;

            Grid.SetRow(ActionPanel, 3);
            Grid.SetColumn(ActionPanel, 0);
            Grid.SetColumnSpan(ActionPanel, 3);
            ActionPanel.VerticalAlignment = VerticalAlignment.Center;
        }
    }

    private void OnSystemThemeChanged()
    {
        if (_isClosing) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isClosing)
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

    private (double WidthDip, double HeightDip) EstimateOverlaySizeDip()
    {
        if (ActualWidth > 0 && ActualHeight > 0)
        {
            return (ActualWidth, ActualHeight);
        }

        try
        {
            if (Content is UIElement root)
            {
                root.Measure(new System.Windows.Size(MaxWidth, MaxHeight));
                double w = Math.Max(MinWidth, Math.Min(MaxWidth, root.DesiredSize.Width));
                double h = Math.Max(40.0, Math.Min(MaxHeight, root.DesiredSize.Height));
                return (w, h);
            }
        }
        catch { }

        return (Math.Min(320.0, MaxWidth), Math.Min(120.0, MaxHeight));
    }

    private void ReclampToMonitorWorkArea(bool useAnchor)
    {
        if (_isReclamping || _isClosing || _hwnd == IntPtr.Zero) return;
        if (!NativeMethods.GetWindowRect(_hwnd, out var winRect)) return;

        int winWidth = winRect.Width;
        int winHeight = winRect.Height;
        if (winWidth <= 0 || winHeight <= 0) return;

        _isReclamping = true;
        try
        {
            var (_, workPhys, scaleX, scaleY) = useAnchor && _hasPhysicalAnchor
                ? ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(
                    (int)Math.Round(_anchorPhysRect.Left + _anchorPhysRect.Width / 2.0),
                    (int)Math.Round(_anchorPhysRect.Top + _anchorPhysRect.Height / 2.0))
                : ScreenWorkAreaHelper.GetPhysicalMonitorInfoForWindow(_hwnd);

            ApplyMaxDimensionsForWorkArea(workPhys.Width / scaleX, workPhys.Height / scaleY);

            double marginX = ScreenMarginDip * scaleX;
            double marginY = ScreenMarginDip * scaleY;
            double gapY = AnchorGapDip * scaleY;

            double targetLeft;
            double targetTop;

            if (useAnchor && _hasPhysicalAnchor && _placeAdjacentToAnchor)
            {
                (targetLeft, targetTop) = CalculateAnchoredPosition(
                    _anchorPhysRect,
                    winWidth,
                    winHeight,
                    workPhys,
                    marginX,
                    marginY,
                    gapY,
                    _preferBelow);
            }
            else if (useAnchor && _hasPhysicalAnchor)
            {
                (targetLeft, targetTop) = CalculateClampedPosition(
                    _anchorPhysRect.Left,
                    _anchorPhysRect.Top,
                    winWidth,
                    winHeight,
                    workPhys,
                    marginX,
                    marginY);
            }
            else
            {
                (targetLeft, targetTop) = CalculateClampedPosition(
                    winRect.Left,
                    winRect.Top,
                    winWidth,
                    winHeight,
                    workPhys,
                    marginX,
                    marginY);
            }

            int targetPhysX = (int)Math.Round(targetLeft);
            int targetPhysY = (int)Math.Round(targetTop);

            if (targetPhysX != winRect.Left || targetPhysY != winRect.Top)
            {
                NativeMethods.SetWindowPos(
                    _hwnd,
                    IntPtr.Zero,
                    targetPhysX,
                    targetPhysY,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
        }
        finally
        {
            _isReclamping = false;
        }
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        _isVisibleFlag = false;
        UnregisterMouseHook();
        try
        {
            Close();
        }
        catch { }
    }

    private void RegisterMouseHook()
    {
        if (_isMouseHookRegistered) return;
        _isMouseHookRegistered = true;
        GlobalMouseHookService.Instance.RegisterHandler(_mouseHandler, GlobalMouseMessageFilter.Buttons);
    }

    private void UnregisterMouseHook()
    {
        if (!_isMouseHookRegistered) return;
        _isMouseHookRegistered = false;
        GlobalMouseHookService.Instance.UnregisterHandler(_mouseHandler);
    }

    private bool OnGlobalMouseHookEvent(int msg, NativeMethods.POINT pt, uint mouseData)
    {
        if (!_isPinned && !_isClosing && _isVisibleFlag)
        {
            if (msg == NativeMethods.WM_LBUTTONDOWN ||
                msg == NativeMethods.WM_RBUTTONDOWN ||
                msg == NativeMethods.WM_MBUTTONDOWN)
            {
                if (!ContainsScreenPoint(pt.X, pt.Y))
                {
                    Dispatcher.InvokeAsync(SafeClose);
                }
            }
        }

        return false;
    }

    public bool ContainsScreenPoint(int screenX, int screenY)
    {
        if (!_isVisibleFlag || _hwnd == IntPtr.Zero) return false;

        if (NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            if (screenX >= rect.Left && screenX <= rect.Right &&
                screenY >= rect.Top && screenY <= rect.Bottom)
            {
                return true;
            }
        }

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

    private void OnPinClicked(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        UpdatePinButtonVisual();
    }

    private void UpdatePinButtonVisual()
    {
        if (_isPinned)
        {
            PinButton.Style = _pinActiveButtonStyle;
            PinButton.ToolTip = LocalizationService.Instance["SnapTrans_ToolTip_Unpin"];
            PinIcon.Filled = true;
            this.Topmost = true;
            UiAnimationHelper.AnimateRotate(PinIcon, 0.0, durationMs: 210);
            UiAnimationHelper.AnimatePop(PinButton, fromScale: 0.84, durationMs: 200);
        }
        else
        {
            PinButton.Style = _defaultIconButtonStyle;
            PinButton.ToolTip = LocalizationService.Instance["SnapTrans_ToolTip_Pin"];
            PinIcon.Filled = false;
            UiAnimationHelper.AnimateRotate(PinIcon, -30.0, durationMs: 210);
        }
    }

    private async void OnCopyClicked(object sender, RoutedEventArgs e)
    {
        CopyIcon.Symbol = SymbolRegular.Checkmark24;
        CopyButton.Style = _copiedButtonStyle;
        UiAnimationHelper.AnimatePop(CopyButton, fromScale: 0.74, durationMs: 210);
        try
        {
            await FastClipboardHelper.SetTextAsync(_text);
            await Task.Delay(900);
            if (!_isClosing)
            {
                CopyIcon.Symbol = SymbolRegular.Copy24;
                CopyButton.Style = _defaultIconButtonStyle;
            }
        }
        catch { }
    }

    private void OnSpeakClicked(object sender, RoutedEventArgs e)
    {
        _ttsService?.Speak(_text);
    }
}
