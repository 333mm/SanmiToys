using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using TextBlock = System.Windows.Controls.TextBlock;

namespace SanmiToys.Host.Views;

/// <summary>
/// アップデート配信検知時にタスクバーの配置端へ沿って表示するモダンな通知トーストウィンドウ。
/// Windows 11 の集中モードや AUMID 制約に左右されず、ワンクリックでアップデートを開始できます。
/// </summary>
public sealed class UpdateNotificationToastWindow : Window
{
    private const double ToastWidth = 344.0;
    private const double ShadowMargin = 16.0;

    private readonly Border _cardBorder;
    private readonly DispatcherTimer _autoCloseTimer;
    private bool _isClosing;

    public UpdateNotificationToastWindow(
        string version,
        Action onUpdateNow,
        Action? onDismiss = null)
    {
        var loc = LocalizationService.Instance;
        bool isDark = !SystemThemeService.Instance.IsAppLightTheme;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = loc.CurrentFontFamily;

        WindowBackdropCompatibilityHelper.EnsureTransparentPopupCompatibility(this);

        Color bgTop = isDark ? Color.FromArgb(242, 34, 37, 46) : Color.FromArgb(246, 255, 255, 255);
        Color bgBottom = isDark ? Color.FromArgb(246, 22, 24, 31) : Color.FromArgb(248, 244, 246, 252);
        Color borderColor = isDark ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(30, 15, 23, 42);
        Color fgColor = isDark ? Color.FromRgb(0xF5, 0xF7, 0xFA) : Color.FromRgb(0x11, 0x18, 0x27);
        Color mutedColor = isDark ? Color.FromArgb(180, 226, 232, 240) : Color.FromArgb(170, 30, 41, 59);
        Color accentColor = Color.FromRgb(0x00, 0x78, 0xD4);

        _cardBorder = new Border
        {
            Width = ToastWidth,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 14, 14),
            Margin = new Thickness(ShadowMargin),
            Background = new LinearGradientBrush(bgTop, bgBottom, 90),
            BorderBrush = new SolidColorBrush(borderColor),
            Effect = new DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 6,
                Opacity = isDark ? 0.50 : 0.20,
                Color = isDark ? Colors.Black : Color.FromRgb(15, 23, 42),
                RenderingBias = RenderingBias.Performance
            }
        };

        var rootStack = new StackPanel();

        // 上段: アイコン + タイトル + バージョンバッジ + 閉じるボタン
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconPlate = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(36, accentColor.R, accentColor.G, accentColor.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(72, accentColor.R, accentColor.G, accentColor.B)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new SymbolIcon
            {
                Symbol = SymbolRegular.ArrowDownload24,
                FontSize = 17,
                Foreground = new SolidColorBrush(accentColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconPlate, 0);
        headerGrid.Children.Add(iconPlate);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = loc["Nav_UpdateNotificationTitle"],
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(fgColor),
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(version))
        {
            titleRow.Children.Add(new Border
            {
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(36, accentColor.R, accentColor.G, accentColor.B)),
                Child = new TextBlock
                {
                    Text = version.StartsWith('v') || version.StartsWith('V') ? version : $"v{version}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(accentColor)
                }
            });
        }

        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock
        {
            Text = string.Format(loc["Nav_UpdateNotificationBody"], version).Replace("\n", " "),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(mutedColor),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });
        Grid.SetColumn(titleStack, 1);
        headerGrid.Children.Add(titleStack);

        var closeBtn = new Button
        {
            Icon = new SymbolIcon { Symbol = SymbolRegular.Dismiss16, FontSize = 12 },
            Appearance = ControlAppearance.Transparent,
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.Hand
        };
        closeBtn.Click += (_, _) =>
        {
            onDismiss?.Invoke();
            CloseSmoothly();
        };
        Grid.SetColumn(closeBtn, 2);
        headerGrid.Children.Add(closeBtn);

        rootStack.Children.Add(headerGrid);

        // 下段: アクションボタン行
        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };

        var laterBtn = new Button
        {
            Content = loc["UpdateToast_Later"],
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 12,
            Cursor = Cursors.Hand
        };
        laterBtn.Click += (_, _) =>
        {
            onDismiss?.Invoke();
            CloseSmoothly();
        };

        var updateBtn = new Button
        {
            Content = loc["Nav_UpdateNow"],
            Icon = new SymbolIcon { Symbol = SymbolRegular.ArrowDownload20, FontSize = 14 },
            Appearance = ControlAppearance.Primary,
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand
        };
        updateBtn.Click += (_, _) =>
        {
            CloseSmoothly();
            onUpdateNow();
        };

        actionPanel.Children.Add(laterBtn);
        actionPanel.Children.Add(updateBtn);
        rootStack.Children.Add(actionPanel);

        _cardBorder.Child = rootStack;
        Content = _cardBorder;

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            CloseSmoothly();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
                NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
                    exStyle | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
            }
        };

        Loaded += (_, _) =>
        {
            PositionNearTaskbar();
            UiAnimationHelper.AnimateEntrance(_cardBorder, offsetY: 16, fromScale: 0.94, durationMs: 240);
            _autoCloseTimer.Start();
        };

        MouseEnter += (_, _) => _autoCloseTimer.Stop();
        MouseLeave += (_, _) =>
        {
            if (!_isClosing)
            {
                _autoCloseTimer.Interval = TimeSpan.FromSeconds(4);
                _autoCloseTimer.Start();
            }
        };
        Closed += (_, _) => _autoCloseTimer.Stop();
    }

    private void PositionNearTaskbar()
    {
        UpdateLayout();
        var workArea = SystemParameters.WorkArea;
        var monitor = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        var edge = ScreenWorkAreaHelper.DetectTaskbarEdge(monitor, workArea);

        double w = ActualWidth > 0 ? ActualWidth : ToastWidth + ShadowMargin * 2;
        double h = ActualHeight > 0 ? ActualHeight : 140;
        const double edgeGap = 12.0;

        double left = edge == TaskbarEdge.Left
            ? workArea.Left - ShadowMargin + edgeGap
            : workArea.Right - w + ShadowMargin - edgeGap;

        double top = edge == TaskbarEdge.Top
            ? workArea.Top - ShadowMargin + edgeGap
            : workArea.Bottom - h + ShadowMargin - edgeGap;

        Left = left;
        Top = top;
    }

    private void CloseSmoothly()
    {
        if (_isClosing) return;
        _isClosing = true;
        _autoCloseTimer.Stop();

        UiAnimationHelper.AnimateFadeOut(_cardBorder, durationMs: 160, toScale: 0.96, onCompleted: () =>
        {
            try { Close(); } catch { }
        });
    }
}
