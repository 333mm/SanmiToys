using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Helpers;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using Wpf.Ui.Controls;

namespace SanmiToys.Modules.OmniGlance.Views;

/// <summary>
/// タスクトレイアイコンのすぐ上にポップアップし、アイコンと数字のセットを
/// 横ドラッグで直感的に並べ替え・個別格納できるクイックバー。
/// </summary>
public sealed class TrayQuickReorderWindow : Window
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private readonly Func<OmniGlanceSettings> _getSettings;
    private readonly Action<OmniGlanceSettings> _saveSettings;
    private readonly PerformanceMonitorService _perfService;
    private readonly BatteryMonitorService _batteryService;
    private readonly Action<bool> _onSettingsApplied;

    private readonly StackPanel _itemsPanel;
    private Border? _draggedCard;
    private bool _isDragging;
    private Point _dragStartPos;

    public TrayQuickReorderWindow(
        Func<OmniGlanceSettings> getSettings,
        Action<OmniGlanceSettings> saveSettings,
        PerformanceMonitorService perfService,
        BatteryMonitorService batteryService,
        Action<bool> onSettingsApplied)
    {
        _getSettings = getSettings;
        _saveSettings = saveSettings;
        _perfService = perfService;
        _batteryService = batteryService;
        _onSettingsApplied = onSettingsApplied;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var loc = LocalizationService.Instance;

        var rootBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(242, 24, 26, 32)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(8)
        };
        rootBorder.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 16,
            ShadowDepth = 3,
            Opacity = 0.55,
            Color = Colors.Black
        };

        var outerStack = new StackPanel();

        // ヘッダー行
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hintText = new System.Windows.Controls.TextBlock
        {
            Text = loc["OmniGlance_Tray_ReorderHint"],
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB0, 0xB8, 0xC4)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        Grid.SetColumn(hintText, 0);
        headerGrid.Children.Add(hintText);

        var closeBtn = new System.Windows.Controls.Button
        {
            Content = new SymbolIcon { Symbol = SymbolRegular.Dismiss16, FontSize = 12, Foreground = Brushes.White },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        closeBtn.Click += (_, _) => Close();
        Grid.SetColumn(closeBtn, 1);
        headerGrid.Children.Add(closeBtn);

        outerStack.Children.Add(headerGrid);

        // 横並びアイテムパネル
        _itemsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal
        };
        outerStack.Children.Add(_itemsPanel);

        rootBorder.Child = outerStack;
        Content = rootBorder;

        BuildCards();

        Loaded += (_, _) =>
        {
            PositionNearCursor();
            SanmiToys.Core.Helpers.UiAnimationHelper.AnimateEntrance(rootBorder, offsetY: 12, fromScale: 0.94, durationMs: 210);
        };
        Deactivated += (_, _) =>
        {
            try { Close(); } catch { }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
    }

    private void PositionNearCursor()
    {
        UpdateLayout();
        var workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : 420;
        double h = ActualHeight > 0 ? ActualHeight : 96;

        double cursorX = workArea.Right - w / 2;
        double cursorY = workArea.Bottom;
        if (GetCursorPos(out var pt))
        {
            var source = PresentationSource.FromVisual(this);
            double scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            double scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
            cursorX = pt.X * scaleX;
            cursorY = pt.Y * scaleY;
        }

        double left = Math.Clamp(cursorX - w / 2.0, workArea.Left + 4, Math.Max(workArea.Left + 4, workArea.Right - w - 4));
        double top = cursorY > workArea.Top + workArea.Height / 2.0
            ? workArea.Bottom - h - 4
            : workArea.Top + 4;

        Left = left;
        Top = top;
    }

    private void BuildCards()
    {
        _itemsPanel.Children.Clear();
        var s = _getSettings();
        var perf = _perfService.PerformanceInfo;
        var loc = LocalizationService.Instance;

        var connectedBatteries = _batteryService.Devices
            .Where(d => d.IsConnected && !s.DisabledDeviceIds.Contains(d.Id))
            .ToList();
        var batteryMap = connectedBatteries.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var order = OmniTrayIconManager.NormalizeOrder(s.TrayItemOrder, connectedBatteries.Select(d => d.Id));

        foreach (var key in order)
        {
            string shortLabel;
            ImageSource iconImage;
            string valueStr;
            bool isEnabled;
            Action<bool> setter;

            if (key.StartsWith(OmniTrayIconManager.KeyBatteryPrefix, StringComparison.Ordinal))
            {
                string devId = key[OmniTrayIconManager.KeyBatteryPrefix.Length..];
                if (!batteryMap.TryGetValue(devId, out var dev)) continue;

                shortLabel = dev.Name.Length > 8 ? dev.Name[..8] : dev.Name;
                Color fg = dev.IsCharging ? Color.FromRgb(0x22, 0xC5, 0x5E) : Colors.White;
                iconImage = OmniMetricIconFactory.CreateDeviceCategoryImage(dev.Category, fg, dev.IsCharging);
                valueStr = $"{dev.BatteryLevel}%";
                isEnabled = s.TrayShowBattery && !s.TrayHiddenBatteryIds.Contains(devId);
                setter = v =>
                {
                    if (v)
                    {
                        s.TrayShowBattery = true;
                        s.TrayHiddenBatteryIds.Remove(devId);
                    }
                    else if (!s.TrayHiddenBatteryIds.Contains(devId))
                    {
                        s.TrayHiddenBatteryIds.Add(devId);
                    }
                };
            }
            else if (key == OmniTrayIconManager.KeyBattery)
            {
                continue;
            }
            else
            {
                (shortLabel, valueStr, isEnabled, setter) = key switch
                {
                    OmniTrayIconManager.KeyCpuUsage => ("CPU", $"{Math.Round(perf.CpuUsage)}%", s.TrayShowCpuUsage, (Action<bool>)(v => s.TrayShowCpuUsage = v)),
                    OmniTrayIconManager.KeyCpuTemp => ("CPU℃", $"{Math.Round(perf.CpuTemperature)}℃", s.TrayShowCpuTemp, (Action<bool>)(v => s.TrayShowCpuTemp = v)),
                    OmniTrayIconManager.KeyGpuUsage => ("GPU", $"{Math.Round(perf.GpuUsage)}%", s.TrayShowGpuUsage, (Action<bool>)(v => s.TrayShowGpuUsage = v)),
                    OmniTrayIconManager.KeyGpuTemp => ("GPU℃", $"{Math.Round(perf.GpuTemperature)}℃", s.TrayShowGpuTemp, (Action<bool>)(v => s.TrayShowGpuTemp = v)),
                    OmniTrayIconManager.KeyPowerUsage => ("W", $"{Math.Round(perf.PowerUsageWatts)}W", s.TrayShowPowerUsage, (Action<bool>)(v => s.TrayShowPowerUsage = v)),
                    _ => ("RAM", $"{Math.Round(perf.RamUsage)}%", s.TrayShowRamUsage, (Action<bool>)(v => s.TrayShowRamUsage = v)),
                };
                iconImage = OmniMetricIconFactory.CreateFixedSymbolImage(key, Colors.White, Colors.White);
            }

            var card = new Border
            {
                Tag = key,
                MinWidth = 64,
                Background = new SolidColorBrush(isEnabled ? Color.FromArgb(48, 255, 255, 255) : Color.FromArgb(16, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(isEnabled ? Color.FromArgb(90, 96, 165, 250) : Color.FromArgb(40, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 6, 0),
                Opacity = isEnabled ? 1.0 : 0.45,
                Cursor = Cursors.SizeWE
            };

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

            // [アイコン + 数字] 1セット表示
            var pairRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            pairRow.Children.Add(new System.Windows.Controls.Image
            {
                Source = iconImage,
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            });
            pairRow.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = valueStr,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            });
            stack.Children.Add(pairRow);

            // 下部: ラベル + 表示/格納トグルボタン
            var bottomRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            bottomRow.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = shortLabel,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB0, 0xB8, 0xC4)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            });

            var eyeIcon = new SymbolIcon
            {
                Symbol = isEnabled ? SymbolRegular.Eye24 : SymbolRegular.EyeOff24,
                FontSize = 11,
                Foreground = new SolidColorBrush(isEnabled ? Color.FromRgb(0x60, 0xA5, 0xFA) : Color.FromRgb(0x9C, 0xA3, 0xAF))
            };
            var toggleBtn = new System.Windows.Controls.Button
            {
                Content = eyeIcon,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
                Cursor = Cursors.Hand,
                ToolTip = loc["OmniGlance_Tray_HideThisSet"]
            };
            string capturedToggleKey = key;
            toggleBtn.Click += (_, _) =>
            {
                isEnabled = !isEnabled;
                setter(isEnabled);
                _saveSettings(s);
                _onSettingsApplied(true);
                card.Opacity = isEnabled ? 1.0 : 0.45;
                card.Background = new SolidColorBrush(isEnabled ? Color.FromArgb(48, 255, 255, 255) : Color.FromArgb(16, 255, 255, 255));
                card.BorderBrush = new SolidColorBrush(isEnabled ? Color.FromArgb(90, 96, 165, 250) : Color.FromArgb(40, 255, 255, 255));
                eyeIcon.Symbol = isEnabled ? SymbolRegular.Eye24 : SymbolRegular.EyeOff24;
                eyeIcon.Foreground = new SolidColorBrush(isEnabled ? Color.FromRgb(0x60, 0xA5, 0xFA) : Color.FromRgb(0x9C, 0xA3, 0xAF));
                if (isEnabled && OmniTrayIconManager.RequiresElevationForAccurateReading(capturedToggleKey))
                {
                    SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
                }
            };
            bottomRow.Children.Add(toggleBtn);
            stack.Children.Add(bottomRow);

            card.Child = stack;

            void EndDrag()
            {
                if (_draggedCard == card)
                {
                    card.Opacity = isEnabled ? 1.0 : 0.45;
                    if (_isDragging)
                    {
                        _isDragging = false;
                        var reorderedKeys = _itemsPanel.Children
                            .OfType<Border>()
                            .Select(b => b.Tag as string)
                            .Where(k => !string.IsNullOrEmpty(k))
                            .Cast<string>()
                            .ToList();
                        s.TrayItemOrder = OmniTrayIconManager.MergeReorderedKeys(s.TrayItemOrder, reorderedKeys);
                        _saveSettings(s);
                        _onSettingsApplied(true);
                    }
                    _draggedCard = null;
                }
                if (card.IsMouseCaptured) card.ReleaseMouseCapture();
            }

            card.PreviewMouseLeftButtonDown += (_, ce) =>
            {
                if (ce.OriginalSource is DependencyObject dep && FindAncestorButton(dep) != null)
                {
                    return;
                }
                _draggedCard = card;
                _isDragging = false;
                _dragStartPos = ce.GetPosition(_itemsPanel);
                card.CaptureMouse();
                ce.Handled = true;
            };

            card.PreviewMouseMove += (_, ce) =>
            {
                if (_draggedCard == card && card.IsMouseCaptured)
                {
                    Point pos = ce.GetPosition(_itemsPanel);
                    if (!_isDragging && Math.Abs(pos.X - _dragStartPos.X) >= SystemParameters.MinimumHorizontalDragDistance)
                    {
                        _isDragging = true;
                        card.Opacity = 0.6;
                    }

                    if (_isDragging)
                    {
                        int curIdx = _itemsPanel.Children.IndexOf(card);
                        var bounds = new List<(double Start, double Length)>(_itemsPanel.Children.Count);
                        for (int i = 0; i < _itemsPanel.Children.Count; i++)
                        {
                            if (_itemsPanel.Children[i] is FrameworkElement elem)
                            {
                                var topLeft = elem.TranslatePoint(new Point(0, 0), _itemsPanel);
                                bounds.Add((topLeft.X, elem.ActualWidth));
                            }
                            else
                            {
                                bounds.Add((0, 0));
                            }
                        }

                        int targetIdx = OmniTrayIconManager.CalculateDragTargetIndex(curIdx, pos.X, bounds);
                        if (targetIdx >= 0 && targetIdx != curIdx)
                        {
                            int movedDir = targetIdx > curIdx ? -1 : 1;
                            _itemsPanel.Children.Remove(card);
                            _itemsPanel.Children.Insert(targetIdx, card);
                            _itemsPanel.UpdateLayout();

                            // 入れ替わった隣接チップをスムーズスプリングでスライド整列
                            int displacedIdx = targetIdx + movedDir;
                            if (displacedIdx >= 0 && displacedIdx < _itemsPanel.Children.Count
                                && _itemsPanel.Children[displacedIdx] is UIElement displaced)
                            {
                                SanmiToys.Core.Helpers.UiAnimationHelper.AnimateSlideFade(displaced, offsetX: -movedDir * 16.0, offsetY: 0, durationMs: 170);
                            }
                        }
                        ce.Handled = true;
                    }
                }
            };

            card.PreviewMouseLeftButtonUp += (_, ce) =>
            {
                if (_draggedCard == card)
                {
                    EndDrag();
                    ce.Handled = true;
                }
            };
            card.LostMouseCapture += (_, _) =>
            {
                if (_draggedCard == card) EndDrag();
            };

            _itemsPanel.Children.Add(card);
        }
    }

    private static System.Windows.Controls.Button? FindAncestorButton(DependencyObject? obj)
    {
        while (obj != null)
        {
            if (obj is System.Windows.Controls.Button btn) return btn;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return null;
    }
}
