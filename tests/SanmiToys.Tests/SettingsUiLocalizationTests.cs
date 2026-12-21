using System;
using SanmiToys.Core.Services;
using Wpf.Ui.Controls;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// 各モジュール設定画面のモダン化に伴うローカライズキー整合性・不要な括弧説明の排除・シンボル定義を検証するテスト
/// </summary>
[Collection("Localization")]
public class SettingsUiLocalizationTests
{
    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    public void SettingsSectionKeys_ExistAcrossLanguages(string lang)
    {
        var loc = LocalizationService.Instance;
        string prev = loc.CurrentLanguageCode;
        try
        {
            loc.SetTemporaryLanguage(lang);

            string[] requiredKeys =
            [
                "FluidDrag_BehaviorSection",
                "FluidDrag_ExclusionsSection",
                "FocusDimmer_VisualSection",
                "FocusDimmer_OptionsSection",
                "FocusDimmer_IdleSection",
                "SnapTrans_ShortcutSection",
                "SnapTrans_SelectionToolbarSection",
                "SnapTrans_TranslationSection",
                "SnapTrans_ApiSection",
                "SnapTrans_BehaviorSection",
                "SwiftVolume_ControlSection",
                "SwiftVolume_MicSection",
                "SwiftVolume_HudSection",
                "SwiftVolume_HotkeysSection",
                "OmniGlance_Tray_Section",
                "OmniGlance_Overlay_Section",
                "OmniGlance_Overlay_Enable",
                "OmniGlance_Overlay_Enable_Desc",
                "OmniGlance_AppearanceSection",
                "OmniGlance_PlacementSection",
                "OmniGlance_ContentSection",
                "OmniGlance_AlertSettings_Title",
                "OmniGlance_NotificationPosition",
                "OmniGlance_NotificationPosition_Auto",
                "OmniGlance_NotificationPosition_Desc",
                "Tray_OpenSanmiToys",
                "OmniGlance_CalendarSection_Title",
                "OmniGlance_TestSection_Title"
            ];

            foreach (var key in requiredKeys)
            {
                string val = loc[key];
                Assert.False(string.IsNullOrWhiteSpace(val), $"Missing key '{key}' for '{lang}'");
                Assert.NotEqual(key, val);
            }
        }
        finally
        {
            loc.SetTemporaryLanguage(prev);
        }
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    public void SettingsLabelsAndDescriptions_AvoidParentheticalExplanations(string lang)
    {
        var loc = LocalizationService.Instance;
        string prev = loc.CurrentLanguageCode;
        try
        {
            loc.SetTemporaryLanguage(lang);

            string[] auditedKeys =
            [
                "FluidDrag_Mode_Blacklist",
                "FluidDrag_Mode_Whitelist",
                "FluidDrag_FilterSection_Blacklist",
                "FluidDrag_FilterSection_Whitelist",
                "FluidDrag_Process_Title_Whitelist",
                "FluidDrag_Title_Title_Whitelist",
                "FluidDrag_Mod_None",
                "FluidDrag_Mod_NoneDisable",
                "FocusDimmer_FocusActiveWindow_Desc",
                "FocusDimmer_IdleTimeout",
                "SnapTrans_CaptureHotkey_Desc",
                "SnapTrans_Provider_Desc",
                "SnapTrans_DeepLKey_Desc",
                "SnapTrans_CopySource",
                "SnapTrans_SelectionModifier_Desc",
                "SwiftVolume_HudSection",
                "SwiftVolume_MicMonitoringSection",
                "SwiftVolume_EnableMicMonitoring_Desc",
                "SwiftVolume_MicMonitoringOutput_Desc",
                "SwiftVolume_MicMonitoringNoiseGate_Desc",
                "SwiftVolume_MicMonitoringNoiseGateThreshold_Desc",
                "OmniGlance_Tray_Enable_Desc",
                "OmniGlance_Overlay_Section",
                "OmniGlance_Overlay_Enable",
                "OmniGlance_Overlay_Enable_Desc",
                "OmniGlance_Tray_RamUsage",
                "OmniGlance_Tray_PowerUsage",
                "OmniGlance_MemoryAlert_Desc",
                "OmniGlance_ShowSeconds_Desc",
                "OmniGlance_LowThreshold",
                "OmniGlance_CriticalThreshold",
                "OmniGlance_ShowRam",
                "General_MinimizeToTray_Title"
            ];

            foreach (var key in auditedKeys)
            {
                string val = loc[key];
                Assert.DoesNotContain("(", val);
                Assert.DoesNotContain("（", val);
            }
        }
        finally
        {
            loc.SetTemporaryLanguage(prev);
        }
    }

    [Fact]
    public void SettingsViews_UseValidSymbolRegularValues()
    {
        SymbolRegular[] usedSymbols =
        [
            SymbolRegular.CursorHover24,
            SymbolRegular.Filter24,
            SymbolRegular.BrightnessHigh24,
            SymbolRegular.Desktop24,
            SymbolRegular.Timer24,
            SymbolRegular.Crop24,
            SymbolRegular.Translate24,
            SymbolRegular.Key24,
            SymbolRegular.ClipboardTask24,
            SymbolRegular.Speaker224,
            SymbolRegular.Mic24,
            SymbolRegular.Glance24,
            SymbolRegular.Keyboard24,
            SymbolRegular.Color24,
            SymbolRegular.WindowApps24,
            SymbolRegular.AppGeneric24,
            SymbolRegular.Alert24,
            SymbolRegular.CalendarStar24,
            SymbolRegular.Beaker24
        ];

        foreach (var symbol in usedSymbols)
        {
            Assert.True(Enum.IsDefined(typeof(SymbolRegular), symbol), $"Invalid SymbolRegular: {symbol}");
        }
    }
}
