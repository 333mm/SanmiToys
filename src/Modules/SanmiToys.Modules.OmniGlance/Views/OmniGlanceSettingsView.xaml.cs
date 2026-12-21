using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Core;
using SanmiToys.Modules.OmniGlance.Helpers;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;

namespace SanmiToys.Modules.OmniGlance.Views;

public partial class OmniGlanceSettingsView : UserControl
{
    private readonly OmniGlanceModule _module;
    private bool _isInitializing = true;
    private List<OmniScreenItem> _screens = new();
    private System.Collections.ObjectModel.ObservableCollection<CalendarSubscription> _calendarSubs = new();
    private static readonly string[] _presetColors = new[]
    {
        "#4CC2FF", // スカイブルー
        "#FF6B6B", // コーラルレッド
        "#52C41A", // エメラルドグリーン
        "#FFA940", // アンバーオレンジ
        "#9254DE", // パープル
        "#FF85C0", // ピンク
        "#36CFC9", // シアン
        "#FFD666"  // イエロー
    };

    public OmniGlanceSettingsView(OmniGlanceModule module)
    {
        _module = module;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _module.TraySettingsChanged -= OnExternalTraySettingsChanged;
    }

    private void OnExternalTraySettingsChanged()
    {
        Dispatcher.InvokeAsync(SyncTrayUiFromSettings);
    }

    internal static bool ShouldShowNotificationSettings(bool enableOverlay, bool enableTrayIcons)
        => enableOverlay || enableTrayIcons;

    private void UpdateNotificationSettingsVisibility()
    {
        var s = _module.Settings;
        NotificationSettingsPanel.Visibility = ShouldShowNotificationSettings(s.EnableOverlay, s.EnableTrayIcons)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SyncTrayUiFromSettings()
    {
        _isInitializing = true;
        try
        {
            var s = _module.Settings;
            EnableTrayIconsSwitch.IsChecked = s.EnableTrayIcons;
            TraySubOptionsPanel.Visibility = s.EnableTrayIcons ? Visibility.Visible : Visibility.Collapsed;
            UpdateNotificationSettingsVisibility();
            BuildTrayOrderCards();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isInitializing = true;
        var s = _module.Settings;

        EnableSwitch.IsChecked = _module.IsEnabled;

        _module.TraySettingsChanged -= OnExternalTraySettingsChanged;
        _module.TraySettingsChanged += OnExternalTraySettingsChanged;
        EnableTrayIconsSwitch.IsChecked = s.EnableTrayIcons;
        TraySubOptionsPanel.Visibility = s.EnableTrayIcons ? Visibility.Visible : Visibility.Collapsed;
        BuildTrayOrderCards();

        EnableOverlaySwitch.IsChecked = s.EnableOverlay;
        OverlayOptionsPanel.Visibility = s.EnableOverlay ? Visibility.Visible : Visibility.Collapsed;
        UpdateNotificationSettingsVisibility();
        UpdateAdminSensorBanner();

        InitMonitorCombo();
        UpdatePositionUi();
        ColorModeRadio.IsChecked = s.ColorMode == IslandColorMode.Color;
        MonochromeModeRadio.IsChecked = s.ColorMode == IslandColorMode.Monochrome;
        ShowBadgeBackgroundSwitch.IsChecked = s.ShowBadgeBackground;
        LockPositionSwitch.IsChecked = s.IsPositionLocked;
        AlwaysOnTopSwitch.IsChecked = s.AlwaysOnTop;
        AllowTaskbarPlacementSwitch.IsChecked = s.AllowTaskbarPlacement;
        ScaleSlider.Value = s.IslandScale * 100.0;
        ScaleText.Text = $"{(int)(s.IslandScale * 100)}%";
        AutoExpandSwitch.IsChecked = s.AutoExpandOnHover;
        ClickThroughSwitch.IsChecked = s.IsClickThrough;
        OpacitySlider.Value = s.Opacity * 100.0;
        OpacityText.Text = $"{(int)(s.Opacity * 100)}%";

        ShowClockSwitch.IsChecked = s.ShowClock;
        ClockSubOptionsPanel.Visibility = s.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        ShowSecondsSwitch.IsChecked = s.ShowSeconds;
        ShowPerfSwitch.IsChecked = s.ShowPerformance;
        PerfSubOptionsPanel.Visibility = s.ShowPerformance ? Visibility.Visible : Visibility.Collapsed;
        ShowCpuCheckBox.IsChecked = s.ShowCpuUsage;
        ShowGpuCheckBox.IsChecked = s.ShowGpuUsage;
        ShowRamCheckBox.IsChecked = s.ShowRamUsage;
        ShowPowerCheckBox.IsChecked = s.ShowPowerUsage;
        ShowBatterySwitch.IsChecked = s.ShowBattery;
        BatterySubOptionsPanel.Visibility = s.ShowBattery ? Visibility.Visible : Visibility.Collapsed;
        BatterySubOptionsItemsControl.ItemsSource = _module.BatteryService?.Devices;
        UpdateBatterySubOptionsVisibility();
        if (_module.BatteryService != null)
        {
            _module.BatteryService.Devices.CollectionChanged += (sender, args) =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    UpdateBatterySubOptionsVisibility();
                    if (!_isDraggingTrayCard) BuildTrayOrderCards();
                });
            };
        }

        LowThresholdSlider.Value = s.LowBatteryThreshold;
        LowThresholdText.Text = $"{s.LowBatteryThreshold}%";

        CriticalThresholdSlider.Value = s.CriticalBatteryThreshold;
        CriticalThresholdText.Text = $"{s.CriticalBatteryThreshold}%";
        EnableChargingAlertSwitch.IsChecked = s.EnableChargingStateAlert;

        var selectedPosition = NotificationSlotsGrid.Children.OfType<RadioButton>()
            .FirstOrDefault(button => Equals(button.Tag, s.NotificationPositionSlot));
        (selectedPosition ?? NotificationPositionAuto).IsChecked = true;
        PulseAnimSwitch.IsChecked = s.EnablePulseAnimation;

        // パフォーマンス警告設定
        EnableAlertSoundSwitch.IsChecked = s.EnableAlertSound;
        EnableCpuTempAlertSwitch.IsChecked = s.EnableCpuTempAlert;
        CpuTempThresholdSlider.Value = s.CpuTempAlertThreshold;
        CpuTempThresholdText.Text = $"{s.CpuTempAlertThreshold}°C";

        EnableGpuTempAlertSwitch.IsChecked = s.EnableGpuTempAlert;
        GpuTempThresholdSlider.Value = s.GpuTempAlertThreshold;
        GpuTempThresholdText.Text = $"{s.GpuTempAlertThreshold}°C";

        EnableMemoryAlertSwitch.IsChecked = s.EnableMemoryAlert;
        MemoryThresholdSlider.Value = s.MemoryAlertThreshold;
        MemoryThresholdText.Text = $"{s.MemoryAlertThreshold}%";

        DemoDevicesSwitch.IsChecked = s.EnableDemoDevices;

        // 後方互換移行
        if (s.CalendarSubscriptions.Count == 0 && !string.IsNullOrWhiteSpace(s.GoogleCalendarIcalUrl))
        {
            s.CalendarSubscriptions.Add(new CalendarSubscription
            {
                Name = LocalizationService.Instance["Calendar_Cal_Google"],
                Url = s.GoogleCalendarIcalUrl,
                ColorHex = "#4CC2FF",
                IsEnabled = true
            });
        }

        // Google カレンダー連携
        GoogleSyncSwitch.IsChecked = s.GoogleSyncEnabled;
        GoogleClientIdBox.Text = s.GoogleClientId;
        GoogleClientSecretBox.Text = s.GoogleClientSecret;
        UpdateGoogleAccountUi();

        // iPhone / iCloud カレンダー連携
        ICloudSyncSwitch.IsChecked = s.ICloudSyncEnabled;
        ICloudAppleIdBox.Text = s.ICloudAppleId;
        ICloudAppPwBox.Text = SecurityHelper.DecryptString(s.ICloudAppSpecificPasswordEncrypted);
        ICloudCalendarNameBox.Text = s.ICloudCalendarName;
        UpdateICloudAccountUi();

        _calendarSubs = new System.Collections.ObjectModel.ObservableCollection<CalendarSubscription>(s.CalendarSubscriptions);
        CalendarsItemsControl.ItemsSource = _calendarSubs;

        UpdateCalendarStatus();

        _isInitializing = false;
    }

    private bool _adminBannerInstallsPawnIo;
    private bool _isInstallingPawnIo;

    private void UpdateAdminSensorBanner()
    {
        var loc = LocalizationService.Instance;
        bool isAdmin = SanmiToys.Core.Helpers.ElevationHelper.IsRunningAsAdministrator;
        _adminBannerInstallsPawnIo = false;

        if (isAdmin)
        {
            if (HardwareSensorReader.IsPawnIoInstalled())
            {
                AdminBannerIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.ShieldCheckmark24;
                AdminBannerIcon.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                AdminBannerTitle.Text = loc["OmniGlance_AdminSensor_ActiveTitle"];
                AdminBannerDesc.Text = loc["OmniGlance_AdminSensor_ActiveDesc"];
                RestartAsAdminBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                _adminBannerInstallsPawnIo = true;
                AdminBannerIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.ShieldError24;
                AdminBannerIcon.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                AdminBannerTitle.Text = loc["OmniGlance_AdminSensor_PawnIoTitle"];
                AdminBannerDesc.Text = loc["OmniGlance_AdminSensor_PawnIoDesc"];
                RestartAsAdminBtn.Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowDownload24 };
                RestartAsAdminBtn.Content = loc["OmniGlance_AdminSensor_PawnIoBtn"];
                RestartAsAdminBtn.IsEnabled = !_isInstallingPawnIo;
                RestartAsAdminBtn.Visibility = Visibility.Visible;
            }
        }
        else
        {
            AdminBannerIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.ShieldError24;
            AdminBannerIcon.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            AdminBannerTitle.Text = loc["OmniGlance_AdminSensor_NeededTitle"];
            AdminBannerDesc.Text = loc["OmniGlance_AdminSensor_NeededDesc"];
            RestartAsAdminBtn.Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.Shield24 };
            RestartAsAdminBtn.Content = loc["OmniGlance_AdminSensor_RestartBtn"];
            RestartAsAdminBtn.IsEnabled = true;
            RestartAsAdminBtn.Visibility = Visibility.Visible;
        }
    }

    private async void OnRestartAsAdminClicked(object sender, RoutedEventArgs e)
    {
        if (_adminBannerInstallsPawnIo)
        {
            if (_isInstallingPawnIo) return;
            _isInstallingPawnIo = true;
            RestartAsAdminBtn.IsEnabled = false;
            var loc = LocalizationService.Instance;

            try
            {
                RestartAsAdminBtn.Content = loc["OmniGlance_AdminSensor_PawnIoDownloading"];
                var result = await PawnIoInstallerService.InstallAsync(phase =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        RestartAsAdminBtn.Content = phase == "installing"
                            ? loc["OmniGlance_AdminSensor_PawnIoInstalling"]
                            : loc["OmniGlance_AdminSensor_PawnIoDownloading"];
                    });
                });

                if (result.Success)
                {
                    RestartAsAdminBtn.Content = loc["OmniGlance_AdminSensor_PawnIoRestarting"];
                    SettingsService.Instance.Flush();
                    await System.Threading.Tasks.Task.Delay(350);
                    SanmiToys.Core.Helpers.ElevationHelper.RestartAsAdministrator("OmniGlance");
                    return;
                }

                var openWeb = System.Windows.MessageBox.Show(
                    loc["OmniGlance_AdminSensor_PawnIoFailedBody"],
                    loc["OmniGlance_AdminSensor_PawnIoFailedTitle"],
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (openWeb == MessageBoxResult.Yes)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = PawnIoInstallerService.OfficialWebsiteUrl,
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
            }
            finally
            {
                _isInstallingPawnIo = false;
                UpdateAdminSensorBanner();
            }
            return;
        }

        bool prevFlag = SettingsService.Instance.GetGeneralSetting("RunAsAdminOnStartup", false);
        SettingsService.Instance.SetGeneralSetting("RunAsAdminOnStartup", true);
        SettingsService.Instance.Flush();

        if (!SanmiToys.Core.Helpers.ElevationHelper.RestartAsAdministrator("OmniGlance"))
        {
            // UAC キャンセル時は設定を元に戻す
            SettingsService.Instance.SetGeneralSetting("RunAsAdminOnStartup", prevFlag);
        }
    }

    private void Save()
    {
        if (_isInitializing) return;
        _module.SaveSettings();
        _module.UpdateOverlay();
    }

    private void OnEnableChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.IsEnabled = EnableSwitch.IsChecked ?? false;
    }

    private Border? _draggedTrayCard;
    private bool _isDraggingTrayCard;
    private Point _trayDragStartPos;

    private void OnEnableTrayIconsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = EnableTrayIconsSwitch.IsChecked == true;
        _module.Settings.EnableTrayIcons = enabled;
        TraySubOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateNotificationSettingsVisibility();
        Save();
        if (enabled && (_module.Settings.TrayShowCpuTemp || _module.Settings.TrayShowGpuTemp || _module.Settings.TrayShowPowerUsage))
        {
            SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
        }
    }

    private void OnEnableOverlayChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = EnableOverlaySwitch.IsChecked == true;
        _module.Settings.EnableOverlay = enabled;
        OverlayOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateNotificationSettingsVisibility();
        Save();
    }

    private void BuildTrayOrderCards()
    {
        TrayOrderItemsPanel.Children.Clear();
        var s = _module.Settings;
        var loc = LocalizationService.Instance;

        var connectedBatteries = (_module.BatteryService?.Devices ?? Enumerable.Empty<DeviceBatteryInfo>())
            .Where(d => d.IsConnected && !s.DisabledDeviceIds.Contains(d.Id))
            .ToList();
        var batteryMap = connectedBatteries.ToDictionary(d => d.Id, StringComparer.Ordinal);
        var order = OmniTrayIconManager.NormalizeOrder(s.TrayItemOrder, connectedBatteries.Select(d => d.Id));

        var fgColor = (FindResource("TextFillColorPrimaryBrush") as SolidColorBrush)?.Color ?? Colors.White;

        foreach (var key in order)
        {
            string title;
            ImageSource iconImage;
            string sampleNum;
            bool isChecked;
            Action<bool> setter;

            if (key.StartsWith(OmniTrayIconManager.KeyBatteryPrefix, StringComparison.Ordinal))
            {
                string devId = key[OmniTrayIconManager.KeyBatteryPrefix.Length..];
                if (!batteryMap.TryGetValue(devId, out var dev)) continue;

                title = dev.Name;
                Color devColor = dev.IsCharging ? Color.FromRgb(0x22, 0xC5, 0x5E) : fgColor;
                iconImage = OmniMetricIconFactory.CreateDeviceCategoryImage(dev.Category, devColor, dev.IsCharging);
                sampleNum = $"{dev.BatteryLevel}%";
                isChecked = s.TrayShowBattery && !s.TrayHiddenBatteryIds.Contains(devId);
                setter = v =>
                {
                    if (v)
                    {
                        s.TrayShowBattery = true;
                        s.TrayHiddenBatteryIds.Remove(devId);
                    }
                    else
                    {
                        if (!s.TrayHiddenBatteryIds.Contains(devId))
                        {
                            s.TrayHiddenBatteryIds.Add(devId);
                        }
                    }
                };
            }
            else if (key == OmniTrayIconManager.KeyBattery)
            {
                // バッテリーデバイスが1台も検出されていない場合のプレースホルダ
                title = loc["OmniGlance_Tray_Battery"];
                iconImage = OmniMetricIconFactory.CreateDeviceCategoryImage(DeviceCategory.Generic, fgColor, false);
                sampleNum = "--%";
                isChecked = s.TrayShowBattery;
                setter = v => s.TrayShowBattery = v;
            }
            else
            {
                (title, sampleNum, isChecked, setter) = key switch
                {
                    OmniTrayIconManager.KeyCpuUsage => (loc["OmniGlance_Tray_CpuUsage"], "24%", s.TrayShowCpuUsage, (Action<bool>)(v => s.TrayShowCpuUsage = v)),
                    OmniTrayIconManager.KeyCpuTemp => (loc["OmniGlance_Tray_CpuTemp"], "52℃", s.TrayShowCpuTemp, (Action<bool>)(v => s.TrayShowCpuTemp = v)),
                    OmniTrayIconManager.KeyGpuUsage => (loc["OmniGlance_Tray_GpuUsage"], "18%", s.TrayShowGpuUsage, (Action<bool>)(v => s.TrayShowGpuUsage = v)),
                    OmniTrayIconManager.KeyGpuTemp => (loc["OmniGlance_Tray_GpuTemp"], "48℃", s.TrayShowGpuTemp, (Action<bool>)(v => s.TrayShowGpuTemp = v)),
                    OmniTrayIconManager.KeyPowerUsage => (loc["OmniGlance_Tray_PowerUsage"], "45W", s.TrayShowPowerUsage, (Action<bool>)(v => s.TrayShowPowerUsage = v)),
                    _ => (loc["OmniGlance_Tray_RamUsage"], "64%", s.TrayShowRamUsage, (Action<bool>)(v => s.TrayShowRamUsage = v)),
                };
                iconImage = OmniMetricIconFactory.CreateFixedSymbolImage(key, fgColor, fgColor);
            }

            var card = new Border
            {
                Tag = key,
                Background = (Brush)FindResource("SubtleFillColorSecondaryBrush"),
                BorderBrush = (Brush)FindResource("ControlElevationBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 12, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = System.Windows.Input.Cursors.SizeNS
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dragIcon = new Wpf.Ui.Controls.SymbolIcon
            {
                Symbol = Wpf.Ui.Controls.SymbolRegular.ReOrderDotsVertical16,
                FontSize = 14,
                Foreground = (Brush)FindResource("TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Grid.SetColumn(dragIcon, 0);
            grid.Children.Add(dragIcon);

            // アイコン + 数字の1組1セットプレビュー
            var previewSet = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            previewSet.Children.Add(new Image
            {
                Source = iconImage,
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            });
            previewSet.Children.Add(new TextBlock
            {
                Text = sampleNum,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetColumn(previewSet, 1);
            grid.Children.Add(previewSet);

            var label = new TextBlock
            {
                Text = title,
                FontSize = 13,
                Foreground = (Brush)FindResource("TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 2);
            grid.Children.Add(label);

            var check = new CheckBox
            {
                IsChecked = isChecked,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            string capturedKey = key;
            check.Checked += (_, _) =>
            {
                if (_isInitializing) return;
                setter(true);
                Save();
                if (OmniTrayIconManager.RequiresElevationForAccurateReading(capturedKey))
                {
                    SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
                }
            };
            check.Unchecked += (_, _) => { if (_isInitializing) return; setter(false); Save(); };
            Grid.SetColumn(check, 3);
            grid.Children.Add(check);

            card.Child = grid;

            void EndTrayDrag()
            {
                if (_draggedTrayCard == card)
                {
                    card.Opacity = 1.0;
                    if (_isDraggingTrayCard)
                    {
                        _isDraggingTrayCard = false;
                        var newOrder = TrayOrderItemsPanel.Children
                            .OfType<Border>()
                            .Select(b => b.Tag as string)
                            .Where(k => !string.IsNullOrEmpty(k))
                            .Cast<string>()
                            .ToList();
                        _module.Settings.TrayItemOrder = OmniTrayIconManager.MergeReorderedKeys(_module.Settings.TrayItemOrder, newOrder);
                        _module.SaveSettings();
                        _module.UpdateOverlay(forceRebuildTrayOrder: true);
                    }
                    _draggedTrayCard = null;
                }
                if (card.IsMouseCaptured) card.ReleaseMouseCapture();
            }

            card.PreviewMouseLeftButtonDown += (cs, ce) =>
            {
                if (ce.OriginalSource is DependencyObject dep && FindAncestorCheckBox(dep) != null)
                {
                    return;
                }
                _draggedTrayCard = card;
                _isDraggingTrayCard = false;
                _trayDragStartPos = ce.GetPosition(TrayOrderItemsPanel);
                card.CaptureMouse();
                ce.Handled = true;
            };

            card.PreviewMouseMove += (cs, ce) =>
            {
                if (_draggedTrayCard == card && card.IsMouseCaptured)
                {
                    Point pos = ce.GetPosition(TrayOrderItemsPanel);
                    if (!_isDraggingTrayCard && Math.Abs(pos.Y - _trayDragStartPos.Y) >= SystemParameters.MinimumVerticalDragDistance)
                    {
                        _isDraggingTrayCard = true;
                        card.Opacity = 0.6;
                    }

                    if (_isDraggingTrayCard)
                    {
                        int curIdx = TrayOrderItemsPanel.Children.IndexOf(card);
                        var bounds = new List<(double Start, double Length)>(TrayOrderItemsPanel.Children.Count);
                        for (int i = 0; i < TrayOrderItemsPanel.Children.Count; i++)
                        {
                            if (TrayOrderItemsPanel.Children[i] is FrameworkElement elem)
                            {
                                var topLeft = elem.TranslatePoint(new Point(0, 0), TrayOrderItemsPanel);
                                bounds.Add((topLeft.Y, elem.ActualHeight));
                            }
                            else
                            {
                                bounds.Add((0, 0));
                            }
                        }

                        int targetIdx = OmniTrayIconManager.CalculateDragTargetIndex(curIdx, pos.Y, bounds);
                        if (targetIdx >= 0 && targetIdx != curIdx)
                        {
                            TrayOrderItemsPanel.Children.Remove(card);
                            TrayOrderItemsPanel.Children.Insert(targetIdx, card);
                            TrayOrderItemsPanel.UpdateLayout();
                        }
                        ce.Handled = true;
                    }
                }
            };

            card.PreviewMouseLeftButtonUp += (_, ce) =>
            {
                if (_draggedTrayCard == card)
                {
                    EndTrayDrag();
                    ce.Handled = true;
                }
            };
            card.LostMouseCapture += (_, _) =>
            {
                if (_draggedTrayCard == card) EndTrayDrag();
            };

            TrayOrderItemsPanel.Children.Add(card);
        }
    }

    private static CheckBox? FindAncestorCheckBox(DependencyObject? obj)
    {
        while (obj != null)
        {
            if (obj is CheckBox cb) return cb;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return null;
    }

    private bool _isUpdatingUi = false;

    private void InitMonitorCombo()
    {
        _screens = OmniScreenHelper.GetAllScreens();
        MonitorComboBox.Items.Clear();
        int selectedIndex = 0;
        for (int i = 0; i < _screens.Count; i++)
        {
            var sc = _screens[i];
            MonitorComboBox.Items.Add(sc.FriendlyName);
            if (!string.IsNullOrEmpty(_module.Settings.TargetMonitorDeviceName) &&
                sc.DeviceName.Equals(_module.Settings.TargetMonitorDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = i;
            }
            else if (string.IsNullOrEmpty(_module.Settings.TargetMonitorDeviceName) && sc.IsPrimary)
            {
                selectedIndex = i;
            }
        }
        if (MonitorComboBox.Items.Count > 0)
        {
            MonitorComboBox.SelectedIndex = selectedIndex;
        }
    }

    private void SyncMonitorComboSelection()
    {
        if (MonitorComboBox.Items.Count == 0 || _screens.Count == 0) return;
        string targetDev = _module.Settings.TargetMonitorDeviceName;
        for (int i = 0; i < _screens.Count; i++)
        {
            var sc = _screens[i];
            if (!string.IsNullOrEmpty(targetDev) && sc.DeviceName.Equals(targetDev, StringComparison.OrdinalIgnoreCase))
            {
                if (MonitorComboBox.SelectedIndex != i) MonitorComboBox.SelectedIndex = i;
                return;
            }
            if (string.IsNullOrEmpty(targetDev) && sc.IsPrimary)
            {
                if (MonitorComboBox.SelectedIndex != i) MonitorComboBox.SelectedIndex = i;
                return;
            }
        }
    }

    private void OnMonitorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isUpdatingUi) return;
        int idx = MonitorComboBox.SelectedIndex;
        if (idx >= 0 && idx < _screens.Count)
        {
            var screen = _screens[idx];
            _module.Settings.TargetMonitorDeviceName = screen.DeviceName;
            _module.Settings.IsCustomPosition = false; // モニター変更時はスロット基準に移動
            Save();
        }
    }

    private void UpdatePositionUi()
    {
        _isUpdatingUi = true;
        try
        {
            var s = _module.Settings;
            SyncMonitorComboSelection();
            bool isVert = s.Orientation == IslandOrientation.Vertical;
            bool isBox = s.Orientation == IslandOrientation.Box;

            HorizontalModeRadio.IsChecked = (!isVert && !isBox);
            VerticalModeRadio.IsChecked = isVert;
            BoxModeRadio.IsChecked = isBox;

            HorizontalSlotsGrid.Visibility = (!isVert && !isBox) ? Visibility.Visible : Visibility.Collapsed;
            VerticalSlotsGrid.Visibility = isVert ? Visibility.Visible : Visibility.Collapsed;
            BoxSlotsGrid.Visibility = isBox ? Visibility.Visible : Visibility.Collapsed;

            if (isBox)
            {
                SlotB_StartStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartStart);
                SlotB_CenterStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.CenterStart);
                SlotB_EndStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndStart);
                SlotB_StartCenter.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartCenter);
                SlotB_EndCenter.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndCenter);
                SlotB_StartEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartEnd);
                SlotB_CenterEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.CenterEnd);
                SlotB_EndEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndEnd);
            }
            else if (isVert)
            {
                SlotV_StartStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartStart);
                SlotV_StartCenter.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartCenter);
                SlotV_StartEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartEnd);
                SlotV_EndStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndStart);
                SlotV_EndCenter.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndCenter);
                SlotV_EndEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndEnd);
            }
            else
            {
                SlotH_StartStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartStart);
                SlotH_CenterStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.CenterStart);
                SlotH_EndStart.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndStart);
                SlotH_StartEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.StartEnd);
                SlotH_CenterEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.CenterEnd);
                SlotH_EndEnd.IsChecked = (!s.IsCustomPosition && s.PositionSlot == IslandPositionSlot.EndEnd);
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void OnOrientationChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isUpdatingUi) return;

        IslandOrientation newOrient;
        if (sender == BoxModeRadio || BoxModeRadio.IsChecked == true)
        {
            newOrient = IslandOrientation.Box;
        }
        else if (sender == VerticalModeRadio || VerticalModeRadio.IsChecked == true)
        {
            newOrient = IslandOrientation.Vertical;
        }
        else
        {
            newOrient = IslandOrientation.Horizontal;
        }

        // 表示モード切り替え: 各モードの前回保存位置（スロットまたはカスタム位置）が自動復元される
        _module.Settings.Orientation = newOrient;
        _module.Settings.HasMigratedToSlots = true;

        UpdatePositionUi();
        Save();
    }

    private void OnColorModeChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isUpdatingUi) return;
        _module.Settings.ColorMode = (ColorModeRadio.IsChecked == true)
            ? IslandColorMode.Color
            : IslandColorMode.Monochrome;
        Save();
    }

    private void OnShowBadgeBackgroundChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isUpdatingUi) return;
        _module.Settings.ShowBadgeBackground = ShowBadgeBackgroundSwitch.IsChecked ?? true;
        Save();
    }

    private void OnSlotCheckboxClicked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isUpdatingUi) return;

        if (sender == SlotH_StartStart || sender == SlotV_StartStart || sender == SlotB_StartStart)
            _module.Settings.PositionSlot = IslandPositionSlot.StartStart;
        else if (sender == SlotH_CenterStart || sender == SlotB_CenterStart)
            _module.Settings.PositionSlot = IslandPositionSlot.CenterStart;
        else if (sender == SlotH_EndStart || sender == SlotV_EndStart || sender == SlotB_EndStart)
            _module.Settings.PositionSlot = IslandPositionSlot.EndStart;
        else if (sender == SlotH_StartEnd || sender == SlotV_StartEnd || sender == SlotB_StartEnd)
            _module.Settings.PositionSlot = IslandPositionSlot.StartEnd;
        else if (sender == SlotH_CenterEnd || sender == SlotB_CenterEnd)
            _module.Settings.PositionSlot = IslandPositionSlot.CenterEnd;
        else if (sender == SlotH_EndEnd || sender == SlotV_EndEnd || sender == SlotB_EndEnd)
            _module.Settings.PositionSlot = IslandPositionSlot.EndEnd;
        else if (sender == SlotV_StartCenter || sender == SlotB_StartCenter)
            _module.Settings.PositionSlot = IslandPositionSlot.StartCenter;
        else if (sender == SlotV_EndCenter || sender == SlotB_EndCenter)
            _module.Settings.PositionSlot = IslandPositionSlot.EndCenter;

        _module.Settings.IsCustomPosition = false;
        _module.Settings.CustomLeft = -1;
        _module.Settings.CustomTop = -1;
        _module.Settings.HasMigratedToSlots = true;

        UpdatePositionUi();
        Save();
    }

    private void OnLockPositionChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.IsPositionLocked = LockPositionSwitch.IsChecked ?? false;
        Save();
    }

    private void OnAlwaysOnTopChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.AlwaysOnTop = AlwaysOnTopSwitch.IsChecked ?? true;
        Save();
    }

    private void OnAllowTaskbarPlacementChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.AllowTaskbarPlacement = AllowTaskbarPlacementSwitch.IsChecked ?? false;
        Save();
    }

    private void OnScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)ScaleSlider.Value;
        ScaleText.Text = $"{val}%";
        _module.Settings.IslandScale = val / 100.0;
        Save();
    }

    private void OnAutoExpandChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.AutoExpandOnHover = AutoExpandSwitch.IsChecked ?? true;
        Save();
    }

    private void OnClickThroughChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.IsClickThrough = ClickThroughSwitch.IsChecked ?? false;
        Save();
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)OpacitySlider.Value;
        OpacityText.Text = $"{val}%";
        _module.Settings.Opacity = val / 100.0;
        Save();
    }

    private void OnShowClockChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool isClockEnabled = ShowClockSwitch.IsChecked ?? true;
        _module.Settings.ShowClock = isClockEnabled;
        ClockSubOptionsPanel.Visibility = isClockEnabled ? Visibility.Visible : Visibility.Collapsed;
        Save();
    }

    private void OnShowSecondsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.ShowSeconds = ShowSecondsSwitch.IsChecked ?? false;
        Save();
    }

    private void OnOpenDateAndTimeSettingsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:dateandtime") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnShowPerfChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool isPerfEnabled = ShowPerfSwitch.IsChecked ?? true;
        _module.Settings.ShowPerformance = isPerfEnabled;
        PerfSubOptionsPanel.Visibility = isPerfEnabled ? Visibility.Visible : Visibility.Collapsed;
        Save();
    }

    private void OnPerfSubOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool prevPower = _module.Settings.ShowPowerUsage;
        _module.Settings.ShowCpuUsage = ShowCpuCheckBox.IsChecked ?? true;
        _module.Settings.ShowGpuUsage = ShowGpuCheckBox.IsChecked ?? true;
        _module.Settings.ShowRamUsage = ShowRamCheckBox.IsChecked ?? true;
        _module.Settings.ShowPowerUsage = ShowPowerCheckBox.IsChecked ?? true;
        Save();
        if (!prevPower && _module.Settings.ShowPowerUsage)
        {
            SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
        }
    }

    private void UpdateBatterySubOptionsVisibility()
    {
        var devs = _module.BatteryService?.Devices;
        bool hasDevs = devs != null && devs.Count > 0;
        NoDevicesDetectedText.Visibility = hasDevs ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnShowBatteryChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.ShowBattery = ShowBatterySwitch.IsChecked ?? true;
        BatterySubOptionsPanel.Visibility = _module.Settings.ShowBattery ? Visibility.Visible : Visibility.Collapsed;
        Save();
    }

    private void OnBatteryDeviceOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        var devs = _module.BatteryService?.Devices;
        if (devs == null) return;

        if (sender is CheckBox cb && cb.DataContext is DeviceBatteryInfo targetDev)
        {
            targetDev.IsOptionEnabled = (cb.IsChecked == true);
        }

        _module.Settings.DisabledDeviceIds.Clear();
        foreach (var dev in devs)
        {
            if (!dev.IsOptionEnabled)
            {
                if (!string.IsNullOrWhiteSpace(dev.Id)) _module.Settings.DisabledDeviceIds.Add(dev.Id);
                if (!string.IsNullOrWhiteSpace(dev.Name) && !_module.Settings.DisabledDeviceIds.Contains(dev.Name))
                {
                    _module.Settings.DisabledDeviceIds.Add(dev.Name);
                }
            }
        }
        Save();
    }
    private void OnLowThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)LowThresholdSlider.Value;
        LowThresholdText.Text = $"{val}%";
        _module.Settings.LowBatteryThreshold = val;
        Save();
    }

    private void OnCriticalThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)CriticalThresholdSlider.Value;
        CriticalThresholdText.Text = $"{val}%";
        _module.Settings.CriticalBatteryThreshold = val;
        Save();
    }

    private void OnEnableChargingAlertChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.EnableChargingStateAlert = EnableChargingAlertSwitch.IsChecked ?? false;
        Save();
    }

    private void OnNotificationPositionChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || e.OriginalSource is not RadioButton choice) return;
        _module.Settings.NotificationPositionSlot = (IslandPositionSlot?)choice.Tag;
        Save();
    }

    private void OnPulseAnimChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.EnablePulseAnimation = PulseAnimSwitch.IsChecked ?? true;
        Save();
    }

    private void OnEnableAlertSoundChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.EnableAlertSound = EnableAlertSoundSwitch.IsChecked ?? true;
        Save();
    }

    private void OnTestAlertSoundClicked(object sender, RoutedEventArgs e)
    {
        OmniGlanceSoundPlayer.PlayAlertSound();
    }

    private void OnEnableCpuTempAlertChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = EnableCpuTempAlertSwitch.IsChecked ?? true;
        _module.Settings.EnableCpuTempAlert = enabled;
        Save();
        if (enabled)
        {
            SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
        }
    }

    private void OnCpuTempThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)CpuTempThresholdSlider.Value;
        CpuTempThresholdText.Text = $"{val}°C";
        _module.Settings.CpuTempAlertThreshold = val;
        Save();
    }

    private void OnEnableGpuTempAlertChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = EnableGpuTempAlertSwitch.IsChecked ?? true;
        _module.Settings.EnableGpuTempAlert = enabled;
        Save();
        if (enabled)
        {
            SanmiToys.Core.Helpers.ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
        }
    }

    private void OnGpuTempThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)GpuTempThresholdSlider.Value;
        GpuTempThresholdText.Text = $"{val}°C";
        _module.Settings.GpuTempAlertThreshold = val;
        Save();
    }

    private void OnEnableMemoryAlertChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.EnableMemoryAlert = EnableMemoryAlertSwitch.IsChecked ?? true;
        Save();
    }

    private void OnMemoryThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        int val = (int)MemoryThresholdSlider.Value;
        MemoryThresholdText.Text = $"{val}%";
        _module.Settings.MemoryAlertThreshold = val;
        Save();
    }

    private void OnDemoDevicesChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.EnableDemoDevices = DemoDevicesSwitch.IsChecked ?? true;
        Save();
        _ = _module.RefreshBatteryScanAsync();
    }

    private void OnTestAlertClicked(object sender, RoutedEventArgs e)
    {
        _module.TriggerTestBatteryAlert();
    }

    private void OnTestBatteryAlertClicked(object sender, RoutedEventArgs e)
    {
        _module.TriggerTestBatteryAlert();
    }

    private void OnTestCpuAlertClicked(object sender, RoutedEventArgs e)
    {
        _module.TriggerTestCpuTempAlert();
    }

    private void OnTestGpuAlertClicked(object sender, RoutedEventArgs e)
    {
        _module.TriggerTestGpuTempAlert();
    }

    private void OnTestMemoryAlertClicked(object sender, RoutedEventArgs e)
    {
        _module.TriggerTestMemoryAlert();
    }

    private void OnAddCalendarClicked(object sender, RoutedEventArgs e)
    {
        string color = _presetColors[_calendarSubs.Count % _presetColors.Length];
        string baseCalName = LocalizationService.Instance["OmniGlance_ICloudDefaultName"]
            .Replace("iCloud ", "")
            .Replace("iCloud", "")
            .Replace("de ", "")
            .Trim();
        var newSub = new CalendarSubscription
        {
            Name = $"{baseCalName} {_calendarSubs.Count + 1}",
            Url = string.Empty,
            ColorHex = color,
            IsEnabled = true
        };
        _calendarSubs.Add(newSub);
        _module.Settings.CalendarSubscriptions = _calendarSubs.ToList();
        Save();
    }

    private void OnCalendarColorClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is CalendarSubscription sub)
        {
            // 次のプリセットカラーに循環切り替え
            int curIdx = Array.IndexOf(_presetColors, sub.ColorHex);
            int nextIdx = (curIdx + 1) % _presetColors.Length;
            sub.ColorHex = _presetColors[nextIdx];
            _module.Settings.CalendarSubscriptions = _calendarSubs.ToList();
            Save();
            _ = _module.SyncCalendarAsync();
        }
    }

    private void OnCalendarItemChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.CalendarSubscriptions = _calendarSubs.ToList();
        Save();
        _ = _module.SyncCalendarAsync();
    }

    private void OnCalendarItemNameOrUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.CalendarSubscriptions = _calendarSubs.ToList();
        Save();
    }

    private void OnDeleteCalendarClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is CalendarSubscription sub)
        {
            _calendarSubs.Remove(sub);
            _module.Settings.CalendarSubscriptions = _calendarSubs.ToList();
            Save();
            _ = _module.SyncCalendarAsync();
        }
    }

    private async void OnCalendarSyncNowClicked(object sender, RoutedEventArgs e)
    {
        CalendarSyncNowBtn.IsEnabled = false;
        CalendarStatusText.Text = LocalizationService.Instance["OmniGlance_CalendarSyncing"];

        await _module.SyncCalendarAsync();
        UpdateCalendarStatus();

        CalendarSyncNowBtn.IsEnabled = true;
    }

    private void UpdateCalendarStatus()
    {
        CalendarStatusText.Text = _module.CalendarService?.LastSyncStatus ?? LocalizationService.Instance["OmniGlance_Status_Unsynced"];
        UpdateGoogleAccountUi();
        UpdateICloudAccountUi();
    }

    private void OnGoogleSyncChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.GoogleSyncEnabled = GoogleSyncSwitch.IsChecked ?? false;
        Save();
        _ = _module.SyncCalendarAsync();
    }

    private void OnGoogleCredentialsChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.GoogleClientId = GoogleClientIdBox.Text.Trim();
        _module.Settings.GoogleClientSecret = GoogleClientSecretBox.Text.Trim();
        Save();
    }


    private void OnOpenGoogleCalendarWebClicked(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://calendar.google.com/calendar/u/0/r/settings");
    }

    private async void OnGoogleLoginClicked(object sender, RoutedEventArgs e)
    {
        string cid = GoogleClientIdBox.Text.Trim();
        string csecret = GoogleClientSecretBox.Text.Trim();

        GoogleLoginBtn.IsEnabled = false;
        GoogleLoginResultText.Text = "ブラウザを開いて認証を待機しています...";
        GoogleLoginResultText.Foreground = (Brush)FindResource("AccentTextFillColorPrimaryBrush") ?? Brushes.DodgerBlue;
        GoogleLoginResultText.Visibility = Visibility.Visible;

        if (_module.CalendarService != null)
        {
            var (success, msg) = await _module.CalendarService.GoogleAuth.SignInAsync(
                string.IsNullOrWhiteSpace(cid) ? null : cid,
                string.IsNullOrWhiteSpace(csecret) ? null : csecret);

            if (success)
            {
                GoogleLoginResultText.Text = msg;
                GoogleLoginResultText.Foreground = Brushes.ForestGreen;
                UpdateGoogleAccountUi();
                await _module.SyncCalendarAsync();
                UpdateCalendarStatus();
            }
            else
            {
                GoogleLoginResultText.Text = $"ログイン失敗: {msg}";
                GoogleLoginResultText.Foreground = Brushes.Tomato;
            }
        }

        GoogleLoginBtn.IsEnabled = true;
    }

    private void OnGoogleLogoutClicked(object sender, RoutedEventArgs e)
    {
        _module.CalendarService?.GoogleAuth.SignOut();
        UpdateGoogleAccountUi();
        GoogleLoginResultText.Text = "ログアウトしました。";
        GoogleLoginResultText.Foreground = Brushes.Gray;
        GoogleLoginResultText.Visibility = Visibility.Visible;
        _ = _module.SyncCalendarAsync();
        UpdateCalendarStatus();
    }

    private void UpdateGoogleAccountUi()
    {
        var s = _module.Settings;
        bool isSignedIn = _module.CalendarService?.GoogleAuth.IsSignedIn == true;
        if (isSignedIn)
        {
            GoogleAccountStatusText.Text = string.Format(LocalizationService.Instance["OmniGlance_Status_Connected"], s.GoogleAccountEmail);
            GoogleAccountStatusText.Foreground = Brushes.DodgerBlue;
            GoogleLoginBtn.Visibility = Visibility.Collapsed;
            GoogleLogoutBtn.Visibility = Visibility.Visible;
        }
        else
        {
            GoogleAccountStatusText.Text = LocalizationService.Instance["OmniGlance_Status_NotLinked"];
            GoogleAccountStatusText.Foreground = (Brush)FindResource("TextFillColorSecondaryBrush") ?? Brushes.Gray;
            GoogleLoginBtn.Visibility = Visibility.Visible;
            GoogleLogoutBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void OnICloudSyncChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.ICloudSyncEnabled = ICloudSyncSwitch.IsChecked ?? false;
        Save();
        _ = _module.SyncCalendarAsync();
    }

    private void OnICloudCredentialsChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing) return;
        _module.Settings.ICloudAppleId = ICloudAppleIdBox.Text.Trim();
        _module.Settings.ICloudAppSpecificPasswordEncrypted = SecurityHelper.EncryptString(ICloudAppPwBox.Text.Trim());
        _module.Settings.ICloudCalendarName = !string.IsNullOrWhiteSpace(ICloudCalendarNameBox.Text.Trim())
            ? ICloudCalendarNameBox.Text.Trim()
            : LocalizationService.Instance["OmniGlance_ICloudDefaultName"];
        Save();
    }

    private void UpdateICloudAccountUi()
    {
        var s = _module.Settings;
        if (!string.IsNullOrWhiteSpace(s.ICloudAppleId) && !string.IsNullOrWhiteSpace(s.ICloudAppSpecificPasswordEncrypted))
        {
            ICloudAccountStatusText.Text = string.Format(LocalizationService.Instance["OmniGlance_Status_Connected"], s.ICloudAppleId);
            ICloudAccountStatusText.Foreground = Brushes.ForestGreen;
        }
        else
        {
            ICloudAccountStatusText.Text = LocalizationService.Instance["OmniGlance_Status_NotLinked"];
            ICloudAccountStatusText.Foreground = (Brush)FindResource("TextFillColorSecondaryBrush") ?? Brushes.Gray;
        }
    }

    private async void OnICloudTestClicked(object sender, RoutedEventArgs e)
    {
        string appleId = ICloudAppleIdBox.Text.Trim();
        string appPw = ICloudAppPwBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(appleId) || string.IsNullOrWhiteSpace(appPw))
        {
            ICloudTestResultText.Text = "エラー: Apple ID と App用パスワードを入力してください。";
            ICloudTestResultText.Foreground = Brushes.Tomato;
            ICloudTestResultText.Visibility = Visibility.Visible;
            return;
        }

        ICloudTestBtn.IsEnabled = false;
        ICloudTestResultText.Text = "iCloud CalDAV サーバーに接続中...";
        ICloudTestResultText.Foreground = (Brush)FindResource("AccentTextFillColorPrimaryBrush") ?? Brushes.DodgerBlue;
        ICloudTestResultText.Visibility = Visibility.Visible;

        using var client = new ICloudCalDavClient(appleId, appPw);
        var (success, msg, calendars) = await client.TestConnectionAsync();

        if (success)
        {
            string calSummary = calendars.Count > 0
                ? string.Join(", ", calendars.Select(c => c.Name))
                : "検出成功";

            if (calendars.Count > 0 && string.IsNullOrWhiteSpace(ICloudCalendarNameBox.Text.Trim()))
            {
                ICloudCalendarNameBox.Text = calendars[0].Name;
                _module.Settings.ICloudCalendarUrl = calendars[0].Url;
                _module.Settings.ICloudCalendarName = calendars[0].Name;
                Save();
            }

            ICloudTestResultText.Text = $"接続成功: {calendars.Count}件のカレンダーを検出 ({calSummary})";
            ICloudTestResultText.Foreground = Brushes.ForestGreen;
            UpdateICloudAccountUi();

            await _module.SyncCalendarAsync();
            UpdateCalendarStatus();
        }
        else
        {
            ICloudTestResultText.Text = $"接続失敗: {msg}";
            ICloudTestResultText.Foreground = Brushes.Tomato;
        }

        ICloudTestBtn.IsEnabled = true;
    }

    private void OnOpenAppleIdSecurityClicked(object sender, RoutedEventArgs e)
    {
        OpenUrl("https://appleid.apple.com/account/manage");
    }

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
