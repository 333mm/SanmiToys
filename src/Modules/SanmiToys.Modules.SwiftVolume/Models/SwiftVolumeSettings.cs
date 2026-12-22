namespace SanmiToys.Modules.SwiftVolume.Models;

public class SwiftVolumeSettings
{
    public bool IsEnabled { get; set; } = false;
    public bool ShowHud { get; set; } = true;
    public double HudDurationSeconds { get; set; } = 1.2;
    public int HudPosition { get; set; } = 0; // 0:中央, 1:上部, 2:下部, 3:左上, 4:右上, 5:左下, 6:右下
    public int HudSize { get; set; } = 1;     // 0:小, 1:中, 2:大
    public bool ShowDeviceSwitchHud { get; set; } = true;
    public bool OpenAtCursor { get; set; } = true;
    public bool MiddleClickMuteAll { get; set; } = true;

    // マイクトレイアイコン設定
    public bool ShowMicTrayIcon { get; set; } = true;
    public bool EnableMicGlow { get; set; } = true;
    public bool PlayMicMuteSound { get; set; } = true;

    // 低遅延マイクモニタリング (サイドトーン) 設定
    public bool EnableMicMonitoring { get; set; } = false;
    public int MicMonitoringVolumePercent { get; set; } = 80;
    public string MicMonitoringOutputDeviceId { get; set; } = "";
    public string MicMonitoringInputDeviceId { get; set; } = "";
    public bool EnableMicNoiseGate { get; set; } = false;
    public int MicNoiseGateThresholdDb { get; set; } = -45;

    // タスクバーホイール音量調整設定
    public bool EnableTaskbarVolumeWheel { get; set; } = false;
    public bool TaskbarWheelTrayIconOnly { get; set; } = false;

    // アプリ音量リストの並び順（アプリ表示名リスト）
    public System.Collections.Generic.List<string> AppSortOrder { get; set; } = new();

    // ホットキー設定（キーボード機能のみ）
    public bool HotkeyOpenMixerEnabled { get; set; } = true;
    public string HotkeyOpenMixer { get; set; } = "V";
    public bool HotkeyOpenMixerCtrl { get; set; } = true;
    public bool HotkeyOpenMixerAlt { get; set; } = false;
    public bool HotkeyOpenMixerShift { get; set; } = true;
    public bool HotkeyOpenMixerWin { get; set; } = false;

    public bool HotkeyMuteEnabled { get; set; } = false;
    public string HotkeyMute { get; set; } = "None";
    public bool HotkeyMuteCtrl { get; set; } = false;
    public bool HotkeyMuteAlt { get; set; } = false;
    public bool HotkeyMuteShift { get; set; } = false;
    public bool HotkeyMuteWin { get; set; } = false;

    public bool HotkeyMicMuteEnabled { get; set; } = false;
    public string HotkeyMicMute { get; set; } = "None";
    public bool HotkeyMicMuteCtrl { get; set; } = false;
    public bool HotkeyMicMuteAlt { get; set; } = false;
    public bool HotkeyMicMuteShift { get; set; } = false;
    public bool HotkeyMicMuteWin { get; set; } = false;

    // 音量未登録アプリの初期音量 (0 - 100%, デフォルト: 30%)
    public int DefaultAppVolumePercent { get; set; } = 30;
    public System.Collections.Generic.List<string> InitializedAppVolumeSessions { get; set; } = new();

    // 過去の二重管理音量情報（AppVolumes, DeviceMasterVolumes）のクリーンリセットフラグ
    public bool VolumeDataResetV2 { get; set; } = false;

    // デバイス別アプリ音量の永続化 (互換性用、Windows音量ミキサー準拠設計によりOS側で管理)
    public System.Collections.Generic.Dictionary<string, float> AppVolumes { get; set; } = new();

    // デバイス別マスター音量の永続化 (互換性用、OS側で管理)
    public System.Collections.Generic.Dictionary<string, float> DeviceMasterVolumes { get; set; } = new();
}
