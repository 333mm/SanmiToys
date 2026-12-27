using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SanmiToys.Modules.OmniGlance.Models;

public enum IslandOrientation
{
    Horizontal,
    Vertical,
    Box
}

public enum IslandTheme
{
    Standard,
    LiquidGlass
}

public enum IslandColorMode
{
    Color,
    Monochrome
}

/// <summary>
/// 縦・横・ボックスモード共通の配置スロット。
/// Horizontal: StartStart=左上, CenterStart=上中央, EndStart=右上,
///             StartEnd=左下, CenterEnd=下中央, EndEnd=右下
/// Vertical:   StartStart=左上, StartCenter=左中央, StartEnd=左下,
///             EndStart=右上,   EndCenter=右中央,   EndEnd=右下
/// Box:        8方向すべてのスロットをフルサポート
/// </summary>
public enum IslandPositionSlot
{
    StartStart,
    CenterStart,
    EndStart,
    StartEnd,
    CenterEnd,
    EndEnd,
    StartCenter,
    EndCenter
}

public enum IslandPositionMode
{
    TopCenter,
    TopRight,
    TopLeft,
    BottomCenter,
    BottomRight,
    BottomLeft,
    LeftCenter,
    RightCenter,
    Custom
}

public class OmniGlanceSettings
{
    public bool IsEnabled { get; set; } = false;

    /// <summary>
    /// デスクトップ上のオーバーレイ（横・縦・ボックス）表示を有効化するかどうか。
    /// タスクトレイ表示 (<see cref="EnableTrayIcons"/>) とは独立して ON/OFF 可能。
    /// </summary>
    public bool EnableOverlay { get; set; } = true;

    /// <summary>未指定ならオーバーレイの位置、トレイ単独時はタスクバーの位置に従う。</summary>
    public IslandPositionSlot? NotificationPositionSlot { get; set; }

    // --- 新配置体系 ---
    public IslandOrientation Orientation { get; set; } = IslandOrientation.Horizontal;
    public IslandColorMode ColorMode { get; set; } = IslandColorMode.Color;
    public IslandTheme Theme { get; set; } = IslandTheme.Standard;
    public bool ShowBadgeBackground { get; set; } = false;
    public bool HasMigratedToSlots { get; set; } = false; // 新体系マイグレーション完了フラグ

    // --- 縦・横・ボックスそれぞれの配置記憶 ---
    public IslandPositionSlot HorizontalPositionSlot { get; set; } = IslandPositionSlot.CenterStart;
    public bool HorizontalIsCustomPosition { get; set; } = false;
    public double HorizontalCustomLeft { get; set; } = -1;
    public double HorizontalCustomTop { get; set; } = -1;

    public IslandPositionSlot VerticalPositionSlot { get; set; } = IslandPositionSlot.StartCenter;
    public bool VerticalIsCustomPosition { get; set; } = false;
    public double VerticalCustomLeft { get; set; } = -1;
    public double VerticalCustomTop { get; set; } = -1;

    public IslandPositionSlot BoxPositionSlot { get; set; } = IslandPositionSlot.EndStart;
    public bool BoxIsCustomPosition { get; set; } = false;
    public double BoxCustomLeft { get; set; } = -1;
    public double BoxCustomTop { get; set; } = -1;

    // 現在の Orientation に応じたアクティブプロパティ
    [JsonIgnore]
    public IslandPositionSlot PositionSlot
    {
        get => Orientation switch
        {
            IslandOrientation.Vertical => VerticalPositionSlot,
            IslandOrientation.Box => BoxPositionSlot,
            _ => HorizontalPositionSlot
        };
        set
        {
            switch (Orientation)
            {
                case IslandOrientation.Vertical:
                    VerticalPositionSlot = value;
                    break;
                case IslandOrientation.Box:
                    BoxPositionSlot = value;
                    break;
                default:
                    HorizontalPositionSlot = value;
                    break;
            }
        }
    }

    [JsonIgnore]
    public bool IsCustomPosition
    {
        get => Orientation switch
        {
            IslandOrientation.Vertical => VerticalIsCustomPosition,
            IslandOrientation.Box => BoxIsCustomPosition,
            _ => HorizontalIsCustomPosition
        };
        set
        {
            switch (Orientation)
            {
                case IslandOrientation.Vertical:
                    VerticalIsCustomPosition = value;
                    break;
                case IslandOrientation.Box:
                    BoxIsCustomPosition = value;
                    break;
                default:
                    HorizontalIsCustomPosition = value;
                    break;
            }
        }
    }

    [JsonIgnore]
    public double CustomLeft
    {
        get => Orientation switch
        {
            IslandOrientation.Vertical => VerticalCustomLeft,
            IslandOrientation.Box => BoxCustomLeft,
            _ => HorizontalCustomLeft
        };
        set
        {
            switch (Orientation)
            {
                case IslandOrientation.Vertical:
                    VerticalCustomLeft = value;
                    break;
                case IslandOrientation.Box:
                    BoxCustomLeft = value;
                    break;
                default:
                    HorizontalCustomLeft = value;
                    break;
            }
        }
    }

    [JsonIgnore]
    public double CustomTop
    {
        get => Orientation switch
        {
            IslandOrientation.Vertical => VerticalCustomTop,
            IslandOrientation.Box => BoxCustomTop,
            _ => HorizontalCustomTop
        };
        set
        {
            switch (Orientation)
            {
                case IslandOrientation.Vertical:
                    VerticalCustomTop = value;
                    break;
                case IslandOrientation.Box:
                    BoxCustomTop = value;
                    break;
                default:
                    HorizontalCustomTop = value;
                    break;
            }
        }
    }

    // --- 旧配置体系（後方互換用） ---
    [JsonPropertyName("PositionSlot")]
    public IslandPositionSlot? LegacyPositionSlot
    {
        get => null;
        set
        {
            if (value.HasValue && !HasMigratedToSlots)
            {
                if (Orientation == IslandOrientation.Vertical)
                    VerticalPositionSlot = value.Value;
                else
                    HorizontalPositionSlot = value.Value;
            }
        }
    }

    [Obsolete("Use Orientation + PositionSlot instead")]
    public IslandPositionMode PositionMode { get; set; } = IslandPositionMode.TopCenter;

    public bool IsPositionLocked { get; set; } = false;

    /// <summary>
    /// ウィンドウを画面最前面に常時表示するかどうか（デフォルト: true）。
    /// </summary>
    public bool AlwaysOnTop { get; set; } = true;

    public bool AllowTaskbarPlacement { get; set; } = false;
    public bool FitToTaskbar { get; set; }
    public string TargetMonitorDeviceName { get; set; } = string.Empty;
    public bool IsClickThrough { get; set; } = false;
    public bool AutoExpandOnHover { get; set; } = false;
    public bool ShowClock { get; set; } = true;
    public bool ShowSeconds { get; set; } = false;
    public bool ShowPerformance { get; set; } = true;
    public bool ShowCpuUsage { get; set; } = true;
    public bool ShowGpuUsage { get; set; } = true;
    public bool ShowRamUsage { get; set; } = true;
    public bool ShowPowerUsage { get; set; } = true;
    public bool ShowBattery { get; set; } = true;
    public List<string> DisabledDeviceIds { get; set; } = new();
    public int LowBatteryThreshold { get; set; } = 20;
    public int CriticalBatteryThreshold { get; set; } = 10;
    public bool? LowBatteryAlertOverride { get; set; }

    internal bool IsLowBatteryAlertEnabled => LowBatteryAlertOverride ??
        (IsBatteryDisplayEnabled() || (EnableOverlay && EnablePulseAnimation));

    private bool? _enableChargingStateAlert;

    /// <summary>
    /// 各デバイスの充電開始・充電終了時にアラート通知を表示するかどうか。
    /// 未設定（デフォルト）の場合は、オーバーレイまたはタスクトレイでバッテリー表示が ON のとき自動的に ON になります。
    /// </summary>
    public bool EnableChargingStateAlert
    {
        get => _enableChargingStateAlert ?? IsBatteryDisplayEnabled();
        set => _enableChargingStateAlert = value;
    }

    /// <summary>
    /// オーバーレイまたはタスクトレイのいずれかでバッテリー表示が有効かどうかを返します。
    /// </summary>
    public bool IsBatteryDisplayEnabled()
        => (EnableOverlay && ShowBattery) || (EnableTrayIcons && TrayShowBattery);

    public bool EnablePulseAnimation { get; set; } = false;
    public bool EnableDemoDevices { get; set; } = false;

    // パフォーマンス警告設定
    public bool EnableAlertSound { get; set; } = true;
    public bool EnableCpuTempAlert { get; set; } = true;
    public int CpuTempAlertThreshold { get; set; } = 80;
    public bool EnableGpuTempAlert { get; set; } = true;
    public int GpuTempAlertThreshold { get; set; } = 80;
    public bool EnableMemoryAlert { get; set; } = true;
    public int MemoryAlertThreshold { get; set; } = 85;

    public double IslandScale { get; set; } = 1.2;
    public double Opacity { get; set; } = 0.95;

    // レガシー iCal URL
    public string GoogleCalendarIcalUrl { get; set; } = string.Empty;
    public List<CalendarSubscription> CalendarSubscriptions { get; set; } = new();
    public List<CalendarEvent> CustomEvents { get; set; } = new();
    public bool AutoSyncCalendar { get; set; } = true;
    public int CalendarSyncIntervalMinutes { get; set; } = 30;

    // Google Calendar API (OAuth 2.0)
    public string GoogleClientId { get; set; } = string.Empty;
    public string GoogleClientSecret { get; set; } = string.Empty;
    public string GoogleRefreshTokenEncrypted { get; set; } = string.Empty;
    public string GoogleAccountEmail { get; set; } = string.Empty;
    public bool GoogleSyncEnabled { get; set; } = false;

    // iPhone (iCloud CalDAV)
    public string ICloudAppleId { get; set; } = string.Empty;
    public string ICloudAppSpecificPasswordEncrypted { get; set; } = string.Empty;
    public string ICloudCalendarUrl { get; set; } = string.Empty;
    public string ICloudCalendarName { get; set; } = "iCloud カレンダー";
    public bool ICloudSyncEnabled { get; set; } = false;

    // タスクトレイアイコン表示モード（本体OFFでも単独使用可能）
    public bool EnableTrayIcons { get; set; } = false;
    public bool TrayShowCpuUsage { get; set; } = true;
    public bool TrayShowCpuTemp { get; set; } = true;
    public bool TrayShowGpuUsage { get; set; } = false;
    public bool TrayShowGpuTemp { get; set; } = false;
    public bool TrayShowRamUsage { get; set; } = true;
    public bool TrayShowPowerUsage { get; set; } = false;
    public bool TrayShowBattery { get; set; } = true;
    public List<string> TrayHiddenBatteryIds { get; set; } = new();
    public List<string> TrayItemOrder { get; set; } = new()
    {
        "CpuUsage",
        "CpuTemp",
        "GpuUsage",
        "GpuTemp",
        "RamUsage",
        "PowerUsage",
        "Battery"
    };

    /// <summary>
    /// タスクトレイグラフポップアップのパフォーマンス指標（温度・使用率・RAM・電力）用表示レンジ（"1m" / "15m" / "1h"）。
    /// </summary>
    public string TrayGraphPerfRange { get; set; } = "1m";

    /// <summary>
    /// タスクトレイグラフポップアップのバッテリー残量用表示レンジ（"1h" / "6h" / "24h"）。
    /// </summary>
    public string TrayGraphBatteryRange { get; set; } = "1h";
}
