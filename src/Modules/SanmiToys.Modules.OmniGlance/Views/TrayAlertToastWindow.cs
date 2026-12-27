using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Core;
using SanmiToys.Modules.OmniGlance.Helpers;
using SanmiToys.Modules.OmniGlance.Models;
using Wpf.Ui.Controls;

namespace SanmiToys.Modules.OmniGlance.Views;

/// <summary>
/// Windows タスクバーの配置辺を表します。
/// </summary>
public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right
}

/// <summary>
/// OmniGlance のオーバーレイが無効なときに、
/// バッテリー低下・CPU/GPU 高温・メモリ逼迫などの各種警告通知をタスクバー位置に準じて表示するトーストウィンドウ。
/// </summary>
public sealed class TrayAlertToastWindow : Window
{
    private const double ShadowMargin = 14.0;
    private const double ToastMinWidth = 290.0;
    private const double ToastMaxWidth = 400.0;

    #region Win32 Taskbar & Monitor

    private const uint ABM_GETTASKBARPOS = 0x00000005;
    private const uint ABE_LEFT = 0;
    private const uint ABE_TOP = 1;
    private const uint ABE_RIGHT = 2;
    private const uint ABE_BOTTOM = 3;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    #endregion

    private readonly Func<OmniGlanceSettings> _getSettings;
    private readonly Border _pillBorder;
    private readonly TranslateTransform _slideTransform;
    private readonly SymbolIcon _alertIcon;
    private readonly System.Windows.Controls.TextBlock _titleText;
    private readonly System.Windows.Controls.TextBlock _messageText;
    private readonly System.Windows.Controls.TextBlock _levelText;
    private readonly DispatcherTimer _dismissTimer;
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isClosing;

    public TrayAlertToastWindow(Func<OmniGlanceSettings> getSettings)
    {
        _getSettings = getSettings;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = LocalizationService.Instance.CurrentFontFamily;

        WindowBackdropCompatibilityHelper.EnsureTransparentPopupCompatibility(this);

        _slideTransform = new TranslateTransform(0, 14);

        _pillBorder = new Border
        {
            MinWidth = ToastMinWidth,
            MaxWidth = ToastMaxWidth,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14, 11, 14, 11),
            Margin = new Thickness(ShadowMargin),
            Opacity = 0,
            RenderTransform = _slideTransform,
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Effect = new DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 4,
                Opacity = 0.45,
                Color = Colors.Black,
                RenderingBias = RenderingBias.Performance
            }
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 左: アイコンバッジ
        _alertIcon = new SymbolIcon
        {
            Symbol = SymbolRegular.Warning24,
            FontSize = 18,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconBadge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(0x36, 255, 255, 255)),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _alertIcon
        };
        Grid.SetColumn(iconBadge, 0);
        grid.Children.Add(iconBadge);

        // 中央: タイトル & メッセージ
        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        _titleText = new System.Windows.Controls.TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _messageText = new System.Windows.Controls.TextBlock
        {
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        textStack.Children.Add(_titleText);
        textStack.Children.Add(_messageText);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // 右: レベル数値ピル
        _levelText = new System.Windows.Controls.TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var levelBadge = new Border
        {
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Padding = new Thickness(9, 0, 9, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x36, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _levelText
        };
        Grid.SetColumn(levelBadge, 2);
        grid.Children.Add(levelBadge);

        _pillBorder.Child = grid;
        _pillBorder.MouseLeftButtonUp += (_, _) => DismissWithFade();
        Content = _pillBorder;

        _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        _dismissTimer.Tick += (_, _) =>
        {
            _dismissTimer.Stop();
            DismissWithFade();
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd != IntPtr.Zero)
            {
                int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
                NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE,
                    exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
            }
        };

        Closed += (_, _) => _dismissTimer.Stop();
    }

    /// <summary>
    /// 指定された位置に通知を表示し、設定に応じて効果音・パルスアニメーションを実行します。
    /// </summary>
    public void ShowAlert(IslandAlertInfo alert)
    {
        if (_isClosing) return;

        var settings = _getSettings();

        Color alertBgColor = alert.Type switch
        {
            IslandAlertType.CriticalBattery or IslandAlertType.CpuTemperature or IslandAlertType.GpuTemperature
                => Color.FromRgb(0xD9, 0x36, 0x3E),
            IslandAlertType.LowBattery or IslandAlertType.MemoryUsage
                => Color.FromRgb(0xD9, 0x6B, 0x00),
            IslandAlertType.ChargingStarted or IslandAlertType.ChargingStopped or IslandAlertType.ChargingCompleted
                => alert.AlertColor,
            _ => alert.AlertColor
        };

        _pillBorder.Background = new SolidColorBrush(Color.FromArgb(242, alertBgColor.R, alertBgColor.G, alertBgColor.B));
        _alertIcon.Symbol = alert.Symbol;
        _titleText.Text = alert.Title;
        _messageText.Text = alert.Message;
        _levelText.Text = string.IsNullOrWhiteSpace(alert.LevelText) ? alert.BadgeText : alert.LevelText;

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        var (edge, workArea) = GetTaskbarEdgeAndWorkArea();
        double w = ActualWidth > 0 ? ActualWidth : ToastMinWidth + ShadowMargin * 2;
        double h = ActualHeight > 0 ? ActualHeight : 62 + ShadowMargin * 2;
        var (left, top) = settings.NotificationPositionSlot is { } slot
            ? NotificationPlacement.Calculate(slot, workArea, w, h, ShadowMargin, 12)
            : CalculateToastPosition(edge, workArea, w, h, ShadowMargin);

        Left = left;
        Top = top;

        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }
            catch { }
        }

        var entranceEdge = settings.NotificationPositionSlot switch
        {
            IslandPositionSlot.StartStart or IslandPositionSlot.CenterStart or IslandPositionSlot.EndStart => TaskbarEdge.Top,
            IslandPositionSlot.StartCenter => TaskbarEdge.Left,
            IslandPositionSlot.EndCenter => TaskbarEdge.Right,
            null => edge,
            _ => TaskbarEdge.Bottom
        };
        PlayEntranceAnimation(entranceEdge, settings.EnablePulseAnimation);

        if (settings.EnableAlertSound)
        {
            OmniGlanceSoundPlayer.PlayNotificationSound(alert.Type);
        }

        _dismissTimer.Stop();
        _dismissTimer.Start();
    }

    /// <summary>
    /// タスクバーの辺とモニター作業領域からトースト通知の表示座標（DIP）を算出します。
    /// </summary>
    internal static (double Left, double Top) CalculateToastPosition(
        TaskbarEdge edge,
        Rect workArea,
        double toastWidth,
        double toastHeight,
        double shadowMargin = ShadowMargin)
    {
        const double edgeGap = 10.0;
        const double cornerGap = 12.0;

        return edge switch
        {
            TaskbarEdge.Top => (
                Math.Max(workArea.Left - shadowMargin + cornerGap, workArea.Right - toastWidth + shadowMargin - cornerGap),
                workArea.Top - shadowMargin + edgeGap
            ),
            TaskbarEdge.Left => (
                workArea.Left - shadowMargin + edgeGap,
                Math.Max(workArea.Top - shadowMargin + cornerGap, workArea.Bottom - toastHeight + shadowMargin - cornerGap)
            ),
            TaskbarEdge.Right => (
                Math.Max(workArea.Left - shadowMargin + cornerGap, workArea.Right - toastWidth + shadowMargin - edgeGap),
                Math.Max(workArea.Top - shadowMargin + cornerGap, workArea.Bottom - toastHeight + shadowMargin - cornerGap)
            ),
            _ => (
                Math.Max(workArea.Left - shadowMargin + cornerGap, workArea.Right - toastWidth + shadowMargin - cornerGap),
                Math.Max(workArea.Top - shadowMargin + cornerGap, workArea.Bottom - toastHeight + shadowMargin - edgeGap)
            )
        };
    }

    /// <summary>
    /// スクリーン全体矩形と作業領域の差分からタスクバーの配置辺を推論します（フォールバック用）。
    /// </summary>
    internal static TaskbarEdge DetectTaskbarEdgeFromBounds(Rect screenBounds, Rect workArea)
    {
        if (workArea.Top > screenBounds.Top + 4) return TaskbarEdge.Top;
        if (workArea.Left > screenBounds.Left + 4) return TaskbarEdge.Left;
        if (workArea.Right < screenBounds.Right - 4) return TaskbarEdge.Right;
        return TaskbarEdge.Bottom;
    }

    private static (TaskbarEdge Edge, Rect WorkArea) GetTaskbarEdgeAndWorkArea()
    {
        try
        {
            var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            if (SHAppBarMessage(ABM_GETTASKBARPOS, ref abd) != IntPtr.Zero)
            {
                TaskbarEdge edge = abd.uEdge switch
                {
                    ABE_LEFT => TaskbarEdge.Left,
                    ABE_TOP => TaskbarEdge.Top,
                    ABE_RIGHT => TaskbarEdge.Right,
                    _ => TaskbarEdge.Bottom
                };

                RECT rc = abd.rc;
                IntPtr hMon = MonitorFromRect(ref rc, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
                {
                    double scaleX = 1.0;
                    double scaleY = 1.0;
                    if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0)
                    {
                        scaleX = Math.Max(0.5, dpiX / 96.0);
                        scaleY = Math.Max(0.5, dpiY / 96.0);
                    }

                    var workArea = new Rect(
                        mi.rcWork.Left / scaleX,
                        mi.rcWork.Top / scaleY,
                        (mi.rcWork.Right - mi.rcWork.Left) / scaleX,
                        (mi.rcWork.Bottom - mi.rcWork.Top) / scaleY);
                    return (edge, workArea);
                }
            }
        }
        catch { }

        var fallbackWork = SystemParameters.WorkArea;
        var fallbackScreen = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        return (DetectTaskbarEdgeFromBounds(fallbackScreen, fallbackWork), fallbackWork);
    }

    private void PlayEntranceAnimation(TaskbarEdge edge, bool enablePulse)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        double startX = edge == TaskbarEdge.Left ? -16 : (edge == TaskbarEdge.Right ? 16 : 0);
        double startY = edge == TaskbarEdge.Top ? -14 : (edge == TaskbarEdge.Bottom ? 14 : 0);

        _slideTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(startX, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        _slideTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(startY, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        if (enablePulse)
        {
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            fadeIn.Completed += (_, _) =>
            {
                if (_isClosing) return;
                var pulse = new DoubleAnimation(1.0, 0.78, TimeSpan.FromMilliseconds(650))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                _pillBorder.BeginAnimation(OpacityProperty, pulse);
            };
            _pillBorder.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            _pillBorder.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        }
    }

    private void DismissWithFade()
    {
        if (_isClosing) return;
        _isClosing = true;
        _dismissTimer.Stop();

        var fadeOut = new DoubleAnimation(_pillBorder.Opacity, 0, TimeSpan.FromMilliseconds(180));
        fadeOut.Completed += (_, _) =>
        {
            try { Close(); } catch { }
        };
        _pillBorder.BeginAnimation(OpacityProperty, fadeOut);
    }
}
