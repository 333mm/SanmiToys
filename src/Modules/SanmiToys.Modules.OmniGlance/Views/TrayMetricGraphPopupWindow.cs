using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using Wpf.Ui.Controls;

namespace SanmiToys.Modules.OmniGlance.Views;

/// <summary>
/// タスクトレイの温度・バッテリー残量・パフォーマンスアイコンをクリックした際、
/// タスクバーのすぐ上に iOS バッテリー／ヘルスケア風（案B）のカプセル縦バーグラフを表示するポップアップウィンドウ。
/// </summary>
public sealed class TrayMetricGraphPopupWindow : Window
{
    private const int BucketCount = 24;
    private const double CardWidth = 332.0;
    private const double ShadowMargin = 14.0;

    #region Win32 Monitor & Cursor

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    #endregion

    private sealed record TimeRangeOption(string Label, TimeSpan Window, string StartAxisLabel, string MidAxisLabel);

    private static readonly TimeRangeOption[] PerfRanges =
    {
        new("1m", TimeSpan.FromMinutes(1), "-60s", "-30s"),
        new("15m", TimeSpan.FromMinutes(15), "-15m", "-7m"),
        new("1h", TimeSpan.FromHours(1), "-60m", "-30m")
    };

    private static readonly TimeRangeOption[] BatteryRanges =
    {
        new("1h", TimeSpan.FromHours(1), "-60m", "-30m"),
        new("6h", TimeSpan.FromHours(6), "-6h", "-3h"),
        new("24h", TimeSpan.FromHours(24), "-24h", "-12h")
    };

    private readonly Func<OmniGlanceSettings> _getSettings;
    private readonly Action<OmniGlanceSettings>? _saveSettings;
    private readonly PerformanceMonitorService _perfService;
    private readonly BatteryMonitorService _batteryService;
    private readonly OmniMetricHistoryService _historyService;
    private readonly Action<string>? _navigateAction;
    private readonly DispatcherTimer _refreshTimer;

    private string _metricKey;
    private int _selectedRangeIndex;
    private int? _hoveredBucketIndex;
    private IReadOnlyList<MetricBarBucket> _currentBuckets = Array.Empty<MetricBarBucket>();
    private DateTime _lastRenderUtc = DateTime.UtcNow;
    private bool _isDarkTheme;
    private bool _isClosing;

    // UI パーツ
    private readonly Border _cardBorder;
    private readonly TranslateTransform _cardTranslate;
    private readonly System.Windows.Shapes.Ellipse _accentDot;
    private readonly System.Windows.Controls.TextBlock _titleText;
    private readonly Border _segmentContainer;
    private readonly StackPanel _segmentPanel;
    private readonly System.Windows.Controls.TextBlock _heroValueText;
    private readonly System.Windows.Controls.TextBlock _subtitleText;
    private readonly Border _statusBadgeBorder;
    private readonly System.Windows.Controls.TextBlock _statusBadgeText;
    private readonly System.Windows.Controls.TextBlock _minMaxText;
    private readonly IosCapsuleBarChartControl _barChart;
    private readonly System.Windows.Controls.TextBlock _axisStartText;
    private readonly System.Windows.Controls.TextBlock _axisMidText;
    private readonly System.Windows.Controls.TextBlock _axisEndText;
    private readonly System.Windows.Controls.TextBlock _footerLeftText;
    private readonly System.Windows.Controls.TextBlock _footerRightText;
    private readonly System.Windows.Controls.Button _settingsButton;
    private readonly Border _topDivider;
    private readonly Border _bottomDivider;

    /// <summary>
    /// 現在表示対象となっているメトリクスキー。
    /// </summary>
    public string MetricKey => _metricKey;

    /// <summary>
    /// ポップアップウィンドウを初期化します。
    /// </summary>
    public TrayMetricGraphPopupWindow(
        string metricKey,
        Func<OmniGlanceSettings> getSettings,
        PerformanceMonitorService perfService,
        BatteryMonitorService batteryService,
        OmniMetricHistoryService historyService,
        Action<string>? navigateAction = null,
        Action<OmniGlanceSettings>? saveSettings = null)
    {
        _metricKey = metricKey;
        _getSettings = getSettings;
        _saveSettings = saveSettings;
        _perfService = perfService;
        _batteryService = batteryService;
        _historyService = historyService;
        _navigateAction = navigateAction;
        _selectedRangeIndex = ResolveSavedRangeIndex(metricKey, _getSettings());
        _isDarkTheme = DetectDarkTheme();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = LocalizationService.Instance.CurrentFontFamily;

        _cardTranslate = new TranslateTransform(0, 12);

        _cardBorder = new Border
        {
            Width = CardWidth,
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 13),
            Margin = new Thickness(ShadowMargin),
            Opacity = 0,
            RenderTransform = _cardTranslate,
            SnapsToDevicePixels = true
        };

        var rootStack = new StackPanel();

        // 1. トップバー（アクセントドット + タイトル | セグメント切替）
        var topBar = new Grid();
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        _accentDot = new System.Windows.Shapes.Ellipse
        {
            Width = 9,
            Height = 9,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        titleStack.Children.Add(_accentDot);

        _titleText = new System.Windows.Controls.TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 178
        };
        titleStack.Children.Add(_titleText);

        Grid.SetColumn(titleStack, 0);
        topBar.Children.Add(titleStack);

        _segmentPanel = new StackPanel { Orientation = Orientation.Horizontal };
        _segmentContainer = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _segmentPanel
        };
        Grid.SetColumn(_segmentContainer, 1);
        topBar.Children.Add(_segmentContainer);

        rootStack.Children.Add(topBar);

        // 2. ヒーロー数値 + ステータスバッジ行
        var heroGrid = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var heroLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        _heroValueText = new System.Windows.Controls.TextBlock
        {
            FontSize = 30,
            FontWeight = FontWeights.Bold,
            LineHeight = 32,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };
        _subtitleText = new System.Windows.Controls.TextBlock
        {
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        heroLeft.Children.Add(_heroValueText);
        heroLeft.Children.Add(_subtitleText);
        Grid.SetColumn(heroLeft, 0);
        heroGrid.Children.Add(heroLeft);

        var heroRight = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _statusBadgeText = new System.Windows.Controls.TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        _statusBadgeBorder = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3, 8, 3),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = _statusBadgeText
        };
        _minMaxText = new System.Windows.Controls.TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        heroRight.Children.Add(_statusBadgeBorder);
        heroRight.Children.Add(_minMaxText);
        Grid.SetColumn(heroRight, 1);
        heroGrid.Children.Add(heroRight);

        rootStack.Children.Add(heroGrid);

        _topDivider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 10) };
        rootStack.Children.Add(_topDivider);

        // 3. iOS カプセル縦バーグラフ本体
        _barChart = new IosCapsuleBarChartControl
        {
            Height = 104,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _barChart.HoveredIndexChanged += OnChartHoveredIndexChanged;
        rootStack.Children.Add(_barChart);

        // 時間軸（左・中央・右）
        var axisGrid = new Grid { Margin = new Thickness(2, 4, 2, 0) };
        axisGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        axisGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        axisGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _axisStartText = new System.Windows.Controls.TextBlock { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Left };
        _axisMidText = new System.Windows.Controls.TextBlock { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center };
        _axisEndText = new System.Windows.Controls.TextBlock { FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(_axisStartText, 0);
        Grid.SetColumn(_axisMidText, 1);
        Grid.SetColumn(_axisEndText, 2);
        axisGrid.Children.Add(_axisStartText);
        axisGrid.Children.Add(_axisMidText);
        axisGrid.Children.Add(_axisEndText);
        rootStack.Children.Add(axisGrid);

        _bottomDivider = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 8) };
        rootStack.Children.Add(_bottomDivider);

        // 4. フッター行（警告ライン | 平均値 + 設定ボタン）
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _footerLeftText = new System.Windows.Controls.TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_footerLeftText, 0);
        footerGrid.Children.Add(_footerLeftText);

        var footerRightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        _footerRightText = new System.Windows.Controls.TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        footerRightStack.Children.Add(_footerRightText);

        _settingsButton = new System.Windows.Controls.Button
        {
            Content = new SymbolIcon { Symbol = SymbolRegular.Settings16, FontSize = 13 },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 2, 2, 2),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = LocalizationService.Instance["OmniGlance_Graph_OpenSettings"]
        };
        _settingsButton.Click += (_, _) =>
        {
            _navigateAction?.Invoke("OmniGlance");
            SafeClose();
        };
        footerRightStack.Children.Add(_settingsButton);

        Grid.SetColumn(footerRightStack, 1);
        footerGrid.Children.Add(footerRightStack);
        rootStack.Children.Add(footerGrid);

        _cardBorder.Child = rootStack;
        Content = _cardBorder;

        ApplyThemePalette();
        RebuildSegmentButtons();
        RefreshContent();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _refreshTimer.Tick += (_, _) => RefreshContent();

        Loaded += (_, _) =>
        {
            PositionAboveCursor();
            PlayShowAnimation();
            _refreshTimer.Start();
        };

        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };
        Closed += (_, _) => _refreshTimer.Stop();
    }

    /// <summary>
    /// 表示対象メトリクスを切り替え、カーソル直上へ再配置します。
    /// </summary>
    public void SwitchMetric(string metricKey)
    {
        if (string.IsNullOrWhiteSpace(metricKey)) return;

        _metricKey = metricKey;
        _hoveredBucketIndex = null;
        _selectedRangeIndex = ResolveSavedRangeIndex(_metricKey, _getSettings());

        _isDarkTheme = DetectDarkTheme();
        ApplyThemePalette();
        RebuildSegmentButtons();
        RefreshContent();
        PositionAboveCursor();
        PlayShowAnimation();
    }

    /// <summary>
    /// 設定に保存されている表示レンジ文字列から対象メトリクスのセグメントインデックスを解決します。
    /// </summary>
    internal static int ResolveSavedRangeIndex(string metricKey, OmniGlanceSettings? settings)
    {
        var ranges = IsBatteryKey(metricKey) ? BatteryRanges : PerfRanges;
        string? savedLabel = IsBatteryKey(metricKey)
            ? settings?.TrayGraphBatteryRange
            : settings?.TrayGraphPerfRange;

        if (string.IsNullOrWhiteSpace(savedLabel))
        {
            return 0;
        }

        string trimmed = savedLabel.Trim();
        for (int i = 0; i < ranges.Length; i++)
        {
            if (ranges[i].Label.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// 選択された表示レンジを設定モデルへ反映し、保存コールバック経由で永続化します。
    /// </summary>
    internal static void SaveSelectedRange(
        string metricKey,
        int rangeIndex,
        OmniGlanceSettings settings,
        Action<OmniGlanceSettings>? saveSettings)
    {
        if (settings == null) return;

        bool isBattery = IsBatteryKey(metricKey);
        var ranges = isBattery ? BatteryRanges : PerfRanges;
        int clamped = Math.Clamp(rangeIndex, 0, ranges.Length - 1);
        string label = ranges[clamped].Label;

        if (isBattery)
        {
            if (string.Equals(settings.TrayGraphBatteryRange, label, StringComparison.Ordinal)) return;
            settings.TrayGraphBatteryRange = label;
        }
        else
        {
            if (string.Equals(settings.TrayGraphPerfRange, label, StringComparison.Ordinal)) return;
            settings.TrayGraphPerfRange = label;
        }

        saveSettings?.Invoke(settings);
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        _refreshTimer.Stop();
        try { Close(); } catch { }
    }

    private static bool IsBatteryKey(string key) =>
        key.StartsWith(OmniTrayIconManager.KeyBatteryPrefix, StringComparison.Ordinal);

    private TimeRangeOption[] GetRangesForCurrentMetric() =>
        IsBatteryKey(_metricKey) ? BatteryRanges : PerfRanges;

    private void ApplyThemePalette()
    {
        if (_isDarkTheme)
        {
            _cardBorder.Background = new LinearGradientBrush(
                Color.FromArgb(236, 36, 38, 46),
                Color.FromArgb(244, 21, 22, 28),
                90);
            _cardBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
            _cardBorder.Effect = new DropShadowEffect
            {
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.52,
                Color = Colors.Black
            };

            var fg = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
            var muted = new SolidColorBrush(Color.FromArgb(160, 235, 235, 245));
            var divider = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));

            _titleText.Foreground = fg;
            _heroValueText.Foreground = fg;
            _subtitleText.Foreground = muted;
            _minMaxText.Foreground = muted;
            _axisStartText.Foreground = muted;
            _axisMidText.Foreground = muted;
            _axisEndText.Foreground = muted;
            _footerLeftText.Foreground = muted;
            _settingsButton.Foreground = muted;
            _topDivider.Background = divider;
            _bottomDivider.Background = divider;
            _segmentContainer.Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255));
        }
        else
        {
            _cardBorder.Background = new LinearGradientBrush(
                Color.FromArgb(242, 255, 255, 255),
                Color.FromArgb(246, 244, 246, 251),
                90);
            _cardBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(28, 15, 23, 42));
            _cardBorder.Effect = new DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 5,
                Opacity = 0.18,
                Color = Color.FromRgb(15, 23, 42)
            };

            var fg = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));
            var muted = new SolidColorBrush(Color.FromArgb(156, 30, 41, 59));
            var divider = new SolidColorBrush(Color.FromArgb(22, 15, 23, 42));

            _titleText.Foreground = fg;
            _heroValueText.Foreground = fg;
            _subtitleText.Foreground = muted;
            _minMaxText.Foreground = muted;
            _axisStartText.Foreground = muted;
            _axisMidText.Foreground = muted;
            _axisEndText.Foreground = muted;
            _footerLeftText.Foreground = muted;
            _settingsButton.Foreground = muted;
            _topDivider.Background = divider;
            _bottomDivider.Background = divider;
            _segmentContainer.Background = new SolidColorBrush(Color.FromArgb(18, 15, 23, 42));
        }
    }

    private void RebuildSegmentButtons()
    {
        _segmentPanel.Children.Clear();
        var ranges = GetRangesForCurrentMetric();
        if (_selectedRangeIndex >= ranges.Length) _selectedRangeIndex = 0;

        for (int i = 0; i < ranges.Length; i++)
        {
            int capturedIdx = i;
            bool isSelected = i == _selectedRangeIndex;

            var btn = new System.Windows.Controls.Button
            {
                Content = ranges[i].Label,
                FontSize = 11,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Medium,
                Padding = new Thickness(7, 2.5, 7, 2.5),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Foreground = isSelected
                    ? new SolidColorBrush(_isDarkTheme ? Colors.White : Color.FromRgb(0x0F, 0x17, 0x2A))
                    : new SolidColorBrush(_isDarkTheme ? Color.FromArgb(165, 235, 235, 245) : Color.FromArgb(155, 30, 41, 59)),
                Background = isSelected
                    ? new SolidColorBrush(_isDarkTheme ? Color.FromArgb(52, 255, 255, 255) : Colors.White)
                    : Brushes.Transparent
            };

            // ボタン角丸テンプレート
            var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background")
            {
                RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
            });
            borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding")
            {
                RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
            });
            var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            contentFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            contentFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(contentFactory);
            template.VisualTree = borderFactory;
            btn.Template = template;

            btn.Click += (_, _) =>
            {
                if (_selectedRangeIndex != capturedIdx)
                {
                    _selectedRangeIndex = capturedIdx;
                    _hoveredBucketIndex = null;
                    SaveSelectedRange(_metricKey, _selectedRangeIndex, _getSettings(), _saveSettings);
                    RebuildSegmentButtons();
                    RefreshContent();
                    PlayBarGrowthAnimation();
                }
            };

            _segmentPanel.Children.Add(btn);
        }
    }

    private void OnChartHoveredIndexChanged(int? bucketIndex)
    {
        if (_hoveredBucketIndex != bucketIndex)
        {
            _hoveredBucketIndex = bucketIndex;
            UpdateHeroAndSummaryOnly();
        }
    }

    private void RefreshContent()
    {
        var ranges = GetRangesForCurrentMetric();
        var range = ranges[Math.Clamp(_selectedRangeIndex, 0, ranges.Length - 1)];
        bool isBattery = IsBatteryKey(_metricKey);

        _lastRenderUtc = DateTime.UtcNow;

        // 最新値が表示時点で未記録なら1件補完
        EnsureCurrentSnapshotRecorded(_lastRenderUtc);

        _currentBuckets = _historyService.GetBuckets(
            _metricKey,
            range.Window,
            BucketCount,
            carryForwardLastKnown: isBattery,
            nowUtc: _lastRenderUtc);

        var meta = ResolveMetricMeta();
        var stats = _historyService.GetStats(_metricKey, range.Window, _lastRenderUtc);
        var loc = LocalizationService.Instance;

        _accentDot.Fill = new SolidColorBrush(meta.AccentColor);
        _titleText.Text = meta.Title;

        _axisStartText.Text = range.StartAxisLabel;
        _axisMidText.Text = range.MidAxisLabel;
        _axisEndText.Text = loc["OmniGlance_Graph_Now"];

        _footerLeftText.Text = meta.WarnThreshold.HasValue
            ? string.Format(loc["OmniGlance_Graph_AlertLine"], FormatValue(meta.WarnThreshold.Value, meta.Unit))
            : meta.SecondaryFooterText;

        double avgVal = stats.Avg ?? meta.CurrentValue;
        _footerRightText.Text = $"{loc["OmniGlance_Graph_Avg"]}: {FormatValue(avgVal, meta.Unit)}";
        _footerRightText.Foreground = new SolidColorBrush(meta.AccentColor);

        double minVal = stats.Min ?? meta.CurrentValue;
        double maxVal = stats.Max ?? meta.CurrentValue;
        _minMaxText.Text = $"{loc["OmniGlance_Graph_Min"]} {FormatValue(minVal, meta.Unit)} · {loc["OmniGlance_Graph_Max"]} {FormatValue(maxVal, meta.Unit)}";

        _barChart.UpdateData(
            _currentBuckets,
            meta.MaxScale,
            meta.WarnThreshold,
            meta.AccentColor,
            meta.WarnLineColor,
            _isDarkTheme,
            _hoveredBucketIndex);

        UpdateHeroAndSummaryOnly(meta);
    }

    private void EnsureCurrentSnapshotRecorded(DateTime nowUtc)
    {
        if (_historyService.GetLatestSample(_metricKey) != null) return;

        if (IsBatteryKey(_metricKey))
        {
            string devId = _metricKey[OmniTrayIconManager.KeyBatteryPrefix.Length..];
            var dev = _batteryService.Devices.FirstOrDefault(d => d.Id == devId);
            if (dev != null)
            {
                _historyService.RecordSample(_metricKey, dev.BatteryLevel, dev.IsCharging, nowUtc);
            }
        }
        else
        {
            _historyService.RecordPerformanceSnapshot(_perfService.PerformanceInfo, nowUtc);
        }
    }

    private void UpdateHeroAndSummaryOnly(MetricDisplayMeta? precomputedMeta = null)
    {
        var meta = precomputedMeta ?? ResolveMetricMeta();
        var loc = LocalizationService.Instance;

        double shownVal = meta.CurrentValue;
        string shownSub = meta.Subtitle;
        bool shownCharging = meta.IsCharging;

        if (_hoveredBucketIndex.HasValue
            && _hoveredBucketIndex.Value >= 0
            && _hoveredBucketIndex.Value < _currentBuckets.Count
            && _currentBuckets[_hoveredBucketIndex.Value].HasData
            && _currentBuckets[_hoveredBucketIndex.Value].Value.HasValue)
        {
            var bucket = _currentBuckets[_hoveredBucketIndex.Value];
            shownVal = bucket.Value!.Value;
            shownCharging = bucket.IsCharging;
            string offsetText = FormatRelativeOffset(_lastRenderUtc - bucket.EndUtc, loc);
            string localClock = bucket.EndUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            shownSub = $"{string.Format(loc["OmniGlance_Graph_RecordedAt"], offsetText)} · {localClock}";
        }

        _heroValueText.Text = FormatValue(shownVal, meta.Unit);
        _subtitleText.Text = shownSub;

        Color badgeColor = meta.BadgeColor;
        string badgeLabel = meta.BadgeText;
        if (meta.IsBattery)
        {
            if (shownCharging)
            {
                badgeColor = Color.FromRgb(0x30, 0xD1, 0x58);
                badgeLabel = loc["OmniGlance_Graph_Status_Charging"];
            }
            else if (meta.WarnThreshold.HasValue && shownVal <= meta.WarnThreshold.Value)
            {
                badgeColor = Color.FromRgb(0xFF, 0x9F, 0x0A);
                badgeLabel = loc["OmniGlance_Graph_Status_LowBattery"];
            }
            else
            {
                badgeColor = meta.AccentColor;
                badgeLabel = loc["OmniGlance_Graph_Status_Discharging"];
            }
        }

        _statusBadgeBorder.Background = new SolidColorBrush(Color.FromArgb(44, badgeColor.R, badgeColor.G, badgeColor.B));
        _statusBadgeText.Foreground = new SolidColorBrush(badgeColor);
        _statusBadgeText.Text = badgeLabel;
    }

    internal static string FormatRelativeOffset(TimeSpan age, LocalizationService loc)
    {
        if (age.TotalSeconds < 3) return loc["OmniGlance_Graph_Now"];
        if (age.TotalSeconds < 60) return $"-{(int)Math.Round(age.TotalSeconds)}s";
        if (age.TotalMinutes < 60) return $"-{(int)Math.Round(age.TotalMinutes)}m";
        return $"-{age.TotalHours:F1}h";
    }

    private static string FormatValue(double val, string unit)
    {
        return $"{Math.Round(val)}{unit}";
    }

    private sealed record MetricDisplayMeta(
        string Title,
        string Subtitle,
        double CurrentValue,
        string Unit,
        double MaxScale,
        double? WarnThreshold,
        Color AccentColor,
        Color WarnLineColor,
        string BadgeText,
        Color BadgeColor,
        string SecondaryFooterText,
        bool IsBattery,
        bool IsCharging);

    private MetricDisplayMeta ResolveMetricMeta()
    {
        var s = _getSettings();
        var perf = _perfService.PerformanceInfo;
        var loc = LocalizationService.Instance;

        if (IsBatteryKey(_metricKey))
        {
            string devId = _metricKey[OmniTrayIconManager.KeyBatteryPrefix.Length..];
            var dev = _batteryService.Devices.FirstOrDefault(d => d.Id == devId);
            int level = dev?.BatteryLevel ?? (int)Math.Round(_historyService.GetLatestSample(_metricKey)?.Value ?? 0);
            bool charging = dev?.IsCharging ?? false;
            string name = dev?.Name ?? loc["OmniGlance_Tray_Battery"];

            Color accent = charging
                ? Color.FromRgb(0x30, 0xD1, 0x58)
                : level <= s.CriticalBatteryThreshold
                    ? Color.FromRgb(0xFF, 0x45, 0x3A)
                    : level <= s.LowBatteryThreshold
                        ? Color.FromRgb(0xFF, 0x9F, 0x0A)
                        : Color.FromRgb(0x30, 0xD1, 0x58);

            string badge = charging
                ? loc["OmniGlance_Graph_Status_Charging"]
                : level <= s.LowBatteryThreshold
                    ? loc["OmniGlance_Graph_Status_LowBattery"]
                    : loc["OmniGlance_Graph_Status_Discharging"];

            return new MetricDisplayMeta(
                Title: name,
                Subtitle: dev != null ? $"{dev.Category}" : loc["OmniGlance_Tray_Battery"],
                CurrentValue: level,
                Unit: "%",
                MaxScale: 100.0,
                WarnThreshold: s.LowBatteryThreshold,
                AccentColor: accent,
                WarnLineColor: Color.FromRgb(0xFF, 0x9F, 0x0A),
                BadgeText: badge,
                BadgeColor: accent,
                SecondaryFooterText: string.Empty,
                IsBattery: true,
                IsCharging: charging);
        }

        return _metricKey switch
        {
            OmniTrayIconManager.KeyCpuTemp => new MetricDisplayMeta(
                Title: loc["OmniGlance_Tray_CpuTemp"],
                Subtitle: perf.IsCpuTempEstimated
                    ? $"CPU {Math.Round(perf.CpuUsage)}% · {loc["OmniGlance_Graph_EstimatedAdminHint"]}"
                    : $"CPU {Math.Round(perf.CpuUsage)}%",
                CurrentValue: perf.CpuTemperature,
                Unit: "°C",
                MaxScale: Math.Max(100.0, s.CpuTempAlertThreshold + 15),
                WarnThreshold: s.CpuTempAlertThreshold,
                AccentColor: Color.FromRgb(0xFF, 0x9F, 0x0A),
                WarnLineColor: Color.FromRgb(0xFF, 0x45, 0x3A),
                BadgeText: perf.CpuTemperature >= s.CpuTempAlertThreshold
                    ? loc["OmniGlance_Graph_Status_Hot"]
                    : loc["OmniGlance_Graph_Status_Normal"],
                BadgeColor: perf.CpuTemperature >= s.CpuTempAlertThreshold
                    ? Color.FromRgb(0xFF, 0x45, 0x3A)
                    : Color.FromRgb(0x30, 0xD1, 0x58),
                SecondaryFooterText: string.Empty,
                IsBattery: false,
                IsCharging: false),

            OmniTrayIconManager.KeyGpuTemp => new MetricDisplayMeta(
                Title: loc["OmniGlance_Tray_GpuTemp"],
                Subtitle: perf.IsGpuTempEstimated
                    ? $"GPU {Math.Round(perf.GpuUsage)}% · {loc["OmniGlance_Graph_EstimatedAdminHint"]}"
                    : $"GPU {Math.Round(perf.GpuUsage)}%",
                CurrentValue: perf.GpuTemperature,
                Unit: "°C",
                MaxScale: Math.Max(100.0, s.GpuTempAlertThreshold + 15),
                WarnThreshold: s.GpuTempAlertThreshold,
                AccentColor: Color.FromRgb(0xFF, 0x37, 0x5F),
                WarnLineColor: Color.FromRgb(0xFF, 0x45, 0x3A),
                BadgeText: perf.GpuTemperature >= s.GpuTempAlertThreshold
                    ? loc["OmniGlance_Graph_Status_Hot"]
                    : loc["OmniGlance_Graph_Status_Normal"],
                BadgeColor: perf.GpuTemperature >= s.GpuTempAlertThreshold
                    ? Color.FromRgb(0xFF, 0x45, 0x3A)
                    : Color.FromRgb(0x30, 0xD1, 0x58),
                SecondaryFooterText: string.Empty,
                IsBattery: false,
                IsCharging: false),

            OmniTrayIconManager.KeyCpuUsage => new MetricDisplayMeta(
                Title: loc["OmniGlance_Tray_CpuUsage"],
                Subtitle: $"CPU {Math.Round(perf.CpuTemperature)}°C",
                CurrentValue: perf.CpuUsage,
                Unit: "%",
                MaxScale: 100.0,
                WarnThreshold: 90.0,
                AccentColor: Color.FromRgb(0x0A, 0x84, 0xFF),
                WarnLineColor: Color.FromRgb(0xFF, 0x45, 0x3A),
                BadgeText: perf.CpuUsage >= 90.0
                    ? loc["OmniGlance_Graph_Status_High"]
                    : loc["OmniGlance_Graph_Status_Normal"],
                BadgeColor: perf.CpuUsage >= 90.0
                    ? Color.FromRgb(0xFF, 0x45, 0x3A)
                    : Color.FromRgb(0x30, 0xD1, 0x58),
                SecondaryFooterText: string.Empty,
                IsBattery: false,
                IsCharging: false),

            OmniTrayIconManager.KeyGpuUsage => new MetricDisplayMeta(
                Title: loc["OmniGlance_Tray_GpuUsage"],
                Subtitle: $"GPU {Math.Round(perf.GpuTemperature)}°C",
                CurrentValue: perf.GpuUsage,
                Unit: "%",
                MaxScale: 100.0,
                WarnThreshold: 90.0,
                AccentColor: Color.FromRgb(0x5E, 0x5C, 0xE6),
                WarnLineColor: Color.FromRgb(0xFF, 0x45, 0x3A),
                BadgeText: perf.GpuUsage >= 90.0
                    ? loc["OmniGlance_Graph_Status_High"]
                    : loc["OmniGlance_Graph_Status_Normal"],
                BadgeColor: perf.GpuUsage >= 90.0
                    ? Color.FromRgb(0xFF, 0x45, 0x3A)
                    : Color.FromRgb(0x30, 0xD1, 0x58),
                SecondaryFooterText: string.Empty,
                IsBattery: false,
                IsCharging: false),

            OmniTrayIconManager.KeyPowerUsage => new MetricDisplayMeta(
                Title: loc["OmniGlance_Tray_PowerUsage"],
                Subtitle: perf.IsEstimatedPower
                    ? $"{perf.PowerSourceText} · {loc["OmniGlance_Graph_EstimatedAdminHint"]}"
                    : perf.PowerSourceText,
                CurrentValue: perf.PowerUsageWatts,
                Unit: "W",
                MaxScale: Math.Max(100.0, Math.Ceiling(Math.Max(perf.PowerUsageWatts, 80.0) / 25.0) * 25.0),
                WarnThreshold: null,
                AccentColor: Color.FromRgb(0xBF, 0x5A, 0xF2),
                WarnLineColor: Color.FromRgb(0xFF, 0x45, 0x3A),
                BadgeText: perf.IsEstimatedPower ? loc["OmniGlance_Sensor_EstimatedSuffix"].Trim('(', ')') : perf.PowerSourceText,
                BadgeColor: Color.FromRgb(0xBF, 0x5A, 0xF2),
                SecondaryFooterText: perf.PowerSourceText,
                IsBattery: false,
                IsCharging: false),

            _ => new MetricDisplayMeta(
                Title: loc["OmniGlance_Tray_RamUsage"],
                Subtitle: perf.MemoryDetailText,
                CurrentValue: perf.RamUsage,
                Unit: "%",
                MaxScale: 100.0,
                WarnThreshold: s.MemoryAlertThreshold,
                AccentColor: Color.FromRgb(0x0A, 0x84, 0xFF),
                WarnLineColor: Color.FromRgb(0xFF, 0x45, 0x3A),
                BadgeText: perf.RamUsage >= s.MemoryAlertThreshold
                    ? loc["OmniGlance_Graph_Status_High"]
                    : loc["OmniGlance_Graph_Status_Normal"],
                BadgeColor: perf.RamUsage >= s.MemoryAlertThreshold
                    ? Color.FromRgb(0xFF, 0x45, 0x3A)
                    : Color.FromRgb(0x30, 0xD1, 0x58),
                SecondaryFooterText: string.Empty,
                IsBattery: false,
                IsCharging: false),
        };
    }

    private void PositionAboveCursor()
    {
        UpdateLayout();
        double w = ActualWidth > 0 ? ActualWidth : CardWidth + ShadowMargin * 2;
        double h = ActualHeight > 0 ? ActualHeight : 284;

        Rect workArea = SystemParameters.WorkArea;
        double cursorDipX = workArea.Right - w / 2.0;
        double cursorDipY = workArea.Bottom;

        if (GetCursorPos(out var pt))
        {
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            double scaleX = 1.0;
            double scaleY = 1.0;

            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0)
            {
                scaleX = Math.Max(0.5, dpiX / 96.0);
                scaleY = Math.Max(0.5, dpiY / 96.0);
            }
            else
            {
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    scaleX = 1.0 / source.CompositionTarget.TransformFromDevice.M11;
                    scaleY = 1.0 / source.CompositionTarget.TransformFromDevice.M22;
                }
            }

            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
            {
                workArea = new Rect(
                    mi.rcWork.Left / scaleX,
                    mi.rcWork.Top / scaleY,
                    (mi.rcWork.Right - mi.rcWork.Left) / scaleX,
                    (mi.rcWork.Bottom - mi.rcWork.Top) / scaleY);
            }

            cursorDipX = pt.X / scaleX;
            cursorDipY = pt.Y / scaleY;
        }

        var (left, top) = CalculatePopupPosition(cursorDipX, cursorDipY, w, h, workArea, ShadowMargin);
        Left = left;
        Top = top;
    }

    /// <summary>
    /// クリックされたトレイアイコン（カーソル位置）のすぐ上にポップアップを収めるための座標を算出します。
    /// </summary>
    internal static (double Left, double Top) CalculatePopupPosition(
        double cursorDipX,
        double cursorDipY,
        double popupWidth,
        double popupHeight,
        Rect workArea,
        double shadowMargin = ShadowMargin)
    {
        double minLeft = workArea.Left - shadowMargin + 8;
        double maxLeft = Math.Max(minLeft, workArea.Right - popupWidth + shadowMargin - 8);
        double left = Math.Clamp(cursorDipX - popupWidth / 2.0, minLeft, maxLeft);

        // タスクバーが画面下部にある場合は作業領域の下端直上、上部にある場合は上端直下に配置
        bool isBottomTaskbar = cursorDipY >= workArea.Top + workArea.Height / 2.0;
        double top = isBottomTaskbar
            ? workArea.Bottom - popupHeight + shadowMargin - 8
            : workArea.Top - shadowMargin + 8;

        return (left, top);
    }

    private void PlayShowAnimation()
    {
        UiAnimationHelper.AnimateEntrance(_cardBorder, offsetY: 14, fromScale: 0.93, durationMs: 220);
        PlayBarGrowthAnimation();
    }

    private void PlayBarGrowthAnimation()
    {
        _barChart.RenderTransformOrigin = new Point(0.5, 1.0);
        var (scale, _, _) = UiAnimationHelper.EnsureTransforms(_barChart, centerOrigin: false);
        if (!UiAnimationHelper.IsAnimationEnabled)
        {
            scale.ScaleY = 1.0;
            return;
        }

        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
        ease.Freeze();
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    private static bool DetectDarkTheme() => !SystemThemeService.Instance.IsAppLightTheme;

    /// <summary>
    /// iOS バッテリー／ヘルスケア風の丸角カプセル縦バーグラフ描画コントロール。
    /// ホバー位置に応じたスクラブハイライトと警告ライン描画をサポートします。
    /// </summary>
    private sealed class IosCapsuleBarChartControl : FrameworkElement
    {
        private IReadOnlyList<MetricBarBucket> _buckets = Array.Empty<MetricBarBucket>();
        private double _maxScale = 100.0;
        private double? _warnThreshold;
        private Color _accentColor = Color.FromRgb(0x30, 0xD1, 0x58);
        private Color _warnLineColor = Color.FromRgb(0xFF, 0x45, 0x3A);
        private bool _isDarkTheme = true;
        private int? _hoveredIndex;

        public event Action<int?>? HoveredIndexChanged;

        public IosCapsuleBarChartControl()
        {
            Cursor = Cursors.Hand;
        }

        public void UpdateData(
            IReadOnlyList<MetricBarBucket> buckets,
            double maxScale,
            double? warnThreshold,
            Color accentColor,
            Color warnLineColor,
            bool isDarkTheme,
            int? hoveredIndex)
        {
            _buckets = buckets;
            _maxScale = Math.Max(1.0, maxScale);
            _warnThreshold = warnThreshold;
            _accentColor = accentColor;
            _warnLineColor = warnLineColor;
            _isDarkTheme = isDarkTheme;
            _hoveredIndex = hoveredIndex;
            InvalidateVisual();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_buckets.Count == 0 || ActualWidth <= 0) return;

            const double padL = 2.0;
            const double padR = 2.0;
            double plotW = Math.Max(1.0, ActualWidth - padL - padR);
            double x = Math.Clamp(e.GetPosition(this).X - padL, 0, plotW - 0.01);
            int idx = (int)(x / (plotW / _buckets.Count));
            idx = Math.Clamp(idx, 0, _buckets.Count - 1);

            int? target = _buckets[idx].HasData ? idx : null;
            if (_hoveredIndex != target)
            {
                _hoveredIndex = target;
                InvalidateVisual();
                HoveredIndexChanged?.Invoke(target);
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredIndex.HasValue)
            {
                _hoveredIndex = null;
                InvalidateVisual();
                HoveredIndexChanged?.Invoke(null);
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);

            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 4 || h <= 4) return;

            // ヒットテスト用の透明背景
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

            const double padL = 2.0;
            const double padR = 2.0;
            const double padT = 8.0;
            const double padB = 4.0;
            double plotW = w - padL - padR;
            double plotH = h - padT - padB;
            if (plotW <= 0 || plotH <= 0) return;

            // 1. 破線グリッド（上・中・下）
            var gridColor = _isDarkTheme
                ? Color.FromArgb(24, 255, 255, 255)
                : Color.FromArgb(24, 15, 23, 42);
            var dashedGridPen = new Pen(new SolidColorBrush(gridColor), 1.0)
            {
                DashStyle = new DashStyle(new[] { 2.0, 3.0 }, 0)
            };
            var solidBasePen = new Pen(new SolidColorBrush(gridColor), 1.0);

            dc.DrawLine(dashedGridPen, new Point(padL, padT), new Point(w - padR, padT));
            dc.DrawLine(dashedGridPen, new Point(padL, padT + plotH / 2.0), new Point(w - padR, padT + plotH / 2.0));
            dc.DrawLine(solidBasePen, new Point(padL, h - padB), new Point(w - padR, h - padB));

            // 2. 警告ライン
            if (_warnThreshold.HasValue && _warnThreshold.Value > 0 && _warnThreshold.Value <= _maxScale)
            {
                double wy = padT + (1.0 - _warnThreshold.Value / _maxScale) * plotH;
                var warnPen = new Pen(new SolidColorBrush(Color.FromArgb(135, _warnLineColor.R, _warnLineColor.G, _warnLineColor.B)), 1.0)
                {
                    DashStyle = new DashStyle(new[] { 3.5, 3.0 }, 0)
                };
                dc.DrawLine(warnPen, new Point(padL, wy), new Point(w - padR, wy));
            }

            if (_buckets.Count == 0) return;

            // 3. 24本の iOS カプセル縦バー
            double slotW = plotW / _buckets.Count;
            double barW = Math.Max(4.0, slotW - 4.4);
            double radius = barW / 2.0;
            var emptySlotBrush = new SolidColorBrush(_isDarkTheme
                ? Color.FromArgb(18, 255, 255, 255)
                : Color.FromArgb(18, 15, 23, 42));
            var chargingColor = Color.FromRgb(0x30, 0xD1, 0x58);

            // 最新データを持つ最後のインデックスを特定
            int lastDataIdx = -1;
            for (int i = _buckets.Count - 1; i >= 0; i--)
            {
                if (_buckets[i].HasData)
                {
                    lastDataIdx = i;
                    break;
                }
            }

            for (int i = 0; i < _buckets.Count; i++)
            {
                var bucket = _buckets[i];
                double x = padL + i * slotW + (slotW - barW) / 2.0;

                if (!bucket.HasData || !bucket.Value.HasValue)
                {
                    double stubH = Math.Min(4.0, barW);
                    double stubY = padT + plotH - stubH;
                    dc.DrawRoundedRectangle(emptySlotBrush, null, new Rect(x, stubY, barW, stubH), stubH / 2.0, stubH / 2.0);
                    continue;
                }

                double ratio = Math.Clamp(bucket.Value.Value / _maxScale, 0.08, 1.0);
                double barH = Math.Max(barW, ratio * plotH);
                double y = padT + (plotH - barH);

                Color baseColor = bucket.IsCharging ? chargingColor : _accentColor;
                byte alpha;
                if (_hoveredIndex.HasValue)
                {
                    alpha = _hoveredIndex.Value == i ? (byte)255 : (byte)96;
                }
                else
                {
                    alpha = i == lastDataIdx ? (byte)255 : (byte)214;
                }

                var barBrush = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
                dc.DrawRoundedRectangle(barBrush, null, new Rect(x, y, barW, barH), radius, radius);
            }
        }
    }
}
