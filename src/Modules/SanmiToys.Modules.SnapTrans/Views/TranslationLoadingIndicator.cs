using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Microsoft.Win32;
using SanmiToys.Core.Helpers;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace SanmiToys.Modules.SnapTrans.Views;

/// <summary>
/// SnapTrans の翻訳待ち中（ミニツールバー翻訳・スニッピング OCR/翻訳）に
/// 対象位置のすぐそばへ表示する極小・低負荷の読み込みスピナーインジケーター。
/// フォーカスを奪わずクリック透過で、単一インスタンスを再利用して 0ms で表示・非表示を切り替えます。
/// </summary>
public sealed class TranslationLoadingIndicator : Window
{
    private const double PillSize = 32.0;
    private const double OuterMargin = 5.0;
    private const uint VkEscape = 0x1B;

    private static TranslationLoadingIndicator? _shared;

    private readonly Border _pillBorder;
    private readonly Ellipse _trackRing;
    private readonly Path _spinnerArc;
    private readonly RotateTransform _spinnerRotate;
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isAnimating;
    private Action? _onCancel;
    private IntPtr _escapeHookId = IntPtr.Zero;
    private NativeMethods.LowLevelKeyboardProc? _escapeHookProc;

    /// <summary>
    /// 現在の読み込みインジケーターが表示中かどうか。
    /// </summary>
    public bool IsShowing { get; private set; }

    public TranslationLoadingIndicator()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        WindowBackdropCompatibilityHelper.EnsureTransparentPopupCompatibility(this);

        _spinnerRotate = new RotateTransform(0, 8, 8);

        var spinnerCanvas = new Canvas
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _trackRing = new Ellipse
        {
            Width = 14,
            Height = 14,
            StrokeThickness = 2.0
        };
        Canvas.SetLeft(_trackRing, 1);
        Canvas.SetTop(_trackRing, 1);
        spinnerCanvas.Children.Add(_trackRing);

        // 270度未満の美しい丸端アーク（r=7, center=(8,8)）
        var arcGeometry = new PathGeometry();
        var figure = new PathFigure { StartPoint = new Point(8, 1), IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = new Point(15, 8),
            Size = new Size(7, 7),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = false
        });
        arcGeometry.Figures.Add(figure);
        arcGeometry.Freeze();

        _spinnerArc = new Path
        {
            Data = arcGeometry,
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stroke = new LinearGradientBrush(
                Color.FromRgb(0xA7, 0x8B, 0xFA),
                Color.FromRgb(0x7C, 0x3A, 0xED),
                45),
            RenderTransform = _spinnerRotate
        };
        spinnerCanvas.Children.Add(_spinnerArc);

        _pillBorder = new Border
        {
            Width = PillSize,
            Height = PillSize,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(OuterMargin),
            Child = spinnerCanvas,
            SnapsToDevicePixels = true
        };

        Content = _pillBorder;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd != IntPtr.Zero)
            {
                int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
                NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE,
                    exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TRANSPARENT);
            }
        };

        Closed += (_, _) =>
        {
            StopEscapeHook();
            StopSpinner();
            IsShowing = false;
            _onCancel = null;
            if (ReferenceEquals(_shared, this))
            {
                _shared = null;
            }
        };

        ApplyTheme();
    }

    /// <summary>
    /// 共有インジケーターを指定位置に表示します（UI スレッドから呼び出します）。
    /// <paramref name="onCancel"/> が指定されている場合、表示中に Esc キーで処理をキャンセルできます。
    /// </summary>
    public static void ShowShared(double left, double top, Action? onCancel = null)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher == null || app.Dispatcher.HasShutdownStarted) return;

        void ShowCore()
        {
            if (_shared == null)
            {
                _shared = new TranslationLoadingIndicator();
            }
            _shared.ShowAt(left, top, onCancel);
        }

        if (app.Dispatcher.CheckAccess())
        {
            ShowCore();
        }
        else
        {
            app.Dispatcher.InvokeAsync(ShowCore);
        }
    }

    /// <summary>
    /// 共有インジケーターを非表示にします（UI スレッド安全）。
    /// </summary>
    public static void HideShared()
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher == null || app.Dispatcher.HasShutdownStarted) return;

        void HideCore()
        {
            _shared?.HideIndicator();
        }

        if (app.Dispatcher.CheckAccess())
        {
            HideCore();
        }
        else
        {
            app.Dispatcher.InvokeAsync(HideCore);
        }
    }

    /// <summary>
    /// 指定座標に読み込みピルを表示し、スピナーアニメーションを開始します。
    /// </summary>
    public void ShowAt(double left, double top, Action? onCancel = null)
    {
        ApplyTheme();

        _onCancel = onCancel;
        if (_onCancel != null)
        {
            StartEscapeHook();
        }
        else
        {
            StopEscapeHook();
        }

        var vb = SystemInformation.VirtualScreen;
        var (clampedLeft, clampedTop) = ClampPosition(
            left,
            top,
            PillSize + OuterMargin * 2,
            PillSize + OuterMargin * 2,
            new Rect(vb.Left, vb.Top, vb.Width, vb.Height));

        Left = clampedLeft;
        Top = clampedTop;

        if (!IsVisible)
        {
            Show();
        }

        IsShowing = true;
        StartSpinner();

        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
            catch { }
        }
    }

    /// <summary>
    /// 読み込みピルを隠し、スピナーアニメーションを停止して GPU/CPU 負荷をゼロに戻します。
    /// </summary>
    public void HideIndicator()
    {
        IsShowing = false;
        _onCancel = null;
        StopEscapeHook();
        StopSpinner();
        if (IsVisible)
        {
            Hide();
        }
    }

    private void StartEscapeHook()
    {
        if (_escapeHookId != IntPtr.Zero) return;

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
        if (nCode >= 0 && IsShowing)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                if (kbd.vkCode == VkEscape)
                {
                    var cancelAction = _onCancel;
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (IsShowing)
                        {
                            HideIndicator();
                            cancelAction?.Invoke();
                        }
                    });
                }
            }
        }

        return NativeMethods.CallNextHookEx(_escapeHookId, nCode, wParam, lParam);
    }

    /// <summary>
    /// 仮想スクリーン境界内に収まるよう表示座標をクランプします。
    /// </summary>
    internal static (double Left, double Top) ClampPosition(
        double x,
        double y,
        double width,
        double height,
        Rect virtualBounds)
    {
        double maxLeft = Math.Max(virtualBounds.Left + 4, virtualBounds.Right - width - 4);
        double maxTop = Math.Max(virtualBounds.Top + 4, virtualBounds.Bottom - height - 4);
        double clampedLeft = Math.Clamp(x, virtualBounds.Left + 4, maxLeft);
        double clampedTop = Math.Clamp(y, virtualBounds.Top + 4, maxTop);
        return (clampedLeft, clampedTop);
    }

    private void StartSpinner()
    {
        if (_isAnimating) return;
        _isAnimating = true;

        var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(720))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    private void StopSpinner()
    {
        if (!_isAnimating) return;
        _isAnimating = false;
        _spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinnerRotate.Angle = 0;
    }

    private static readonly SolidColorBrush DarkBgBrush = CreateFrozenBrush(Color.FromArgb(228, 28, 30, 38));
    private static readonly SolidColorBrush DarkBorderBrush = CreateFrozenBrush(Color.FromArgb(46, 255, 255, 255));
    private static readonly SolidColorBrush DarkTrackBrush = CreateFrozenBrush(Color.FromArgb(44, 255, 255, 255));
    private static readonly DropShadowEffect DarkShadowEffect = CreateFrozenShadow(Colors.Black, 0.35);

    private static readonly SolidColorBrush LightBgBrush = CreateFrozenBrush(Color.FromArgb(236, 255, 255, 255));
    private static readonly SolidColorBrush LightBorderBrush = CreateFrozenBrush(Color.FromArgb(30, 15, 23, 42));
    private static readonly SolidColorBrush LightTrackBrush = CreateFrozenBrush(Color.FromArgb(28, 15, 23, 42));
    private static readonly DropShadowEffect LightShadowEffect = CreateFrozenShadow(Color.FromRgb(15, 23, 42), 0.16);

    private bool? _appliedDarkTheme;

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static DropShadowEffect CreateFrozenShadow(Color color, double opacity)
    {
        var eff = new DropShadowEffect
        {
            BlurRadius = 10,
            ShadowDepth = 2,
            Opacity = opacity,
            Color = color,
            RenderingBias = RenderingBias.Performance
        };
        eff.Freeze();
        return eff;
    }

    private void ApplyTheme()
    {
        bool isDark = DetectDarkTheme();
        if (_appliedDarkTheme == isDark) return;
        _appliedDarkTheme = isDark;

        if (isDark)
        {
            _pillBorder.Background = DarkBgBrush;
            _pillBorder.BorderBrush = DarkBorderBrush;
            _trackRing.Stroke = DarkTrackBrush;
            _pillBorder.Effect = DarkShadowEffect;
        }
        else
        {
            _pillBorder.Background = LightBgBrush;
            _pillBorder.BorderBrush = LightBorderBrush;
            _trackRing.Stroke = LightTrackBrush;
            _pillBorder.Effect = LightShadowEffect;
        }
    }

    private static bool DetectDarkTheme() => !SanmiToys.Core.Services.SystemThemeService.Instance.IsAppLightTheme;
}
