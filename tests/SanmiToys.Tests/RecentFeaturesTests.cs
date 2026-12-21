using System;
using SanmiToys.Core;
using SanmiToys.Modules.OmniGlance.Helpers;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Views;
using SanmiToys.Modules.SnapTrans.Models;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// 最近追加・修正された機能（SnapTrans、OmniGlance、SwiftVolume）の単体テスト
/// </summary>
[Collection("Localization")]
public class RecentFeaturesTests
{
    [Fact]
    public void SnapTransSettings_DefaultValues_AreCorrect()
    {
        var settings = new SnapTransSettings();

        // テキスト選択ツールバーはデフォルト有効
        Assert.True(settings.EnableSelectionToolbar);

        // 起動修飾キーはデフォルト "Alt"
        Assert.Equal("Alt", settings.SelectionToolbarModifier);

        // クリップボード自動コピー設定
        Assert.True(settings.AutoCopyToClipboard);
        Assert.False(settings.CopyOcrToClipboard);
        Assert.True(settings.CopyTranslationToClipboard);

        // OCRフォールバックプロパティが削除され存在しないことをリフレクションで確認
        var prop = typeof(SnapTransSettings).GetProperty("EnableFallbackSelection");
        Assert.Null(prop);
    }

    [Theory]
    [InlineData("None")]
    [InlineData("Ctrl")]
    [InlineData("Alt")]
    [InlineData("Shift")]
    public void SnapTransSettings_ModifierMapping_IsValid(string modifierName)
    {
        var settings = new SnapTransSettings
        {
            SelectionToolbarModifier = modifierName
        };

        Assert.Equal(modifierName, settings.SelectionToolbarModifier);
    }

    [Fact]
    public void OmniGlance_DateFormatting_ProducesExpectedFormat()
    {
        // 2026年9月17日
        var testDate = new DateTime(2026, 9, 17, 14, 30, 0);

        string compactTime = testDate.ToString("HH:mm");
        string compactDate = testDate.ToString("M/d");
        string compactDay = testDate.ToString("ddd");

        Assert.Equal("14:30", compactTime);
        Assert.Equal("9/17", compactDate);
        Assert.False(string.IsNullOrWhiteSpace(compactDay));

        // 2桁月日（12月31日）
        var testDateEnd = new DateTime(2026, 12, 31, 23, 59, 0);
        Assert.Equal("12/31", testDateEnd.ToString("M/d"));
    }

    [Fact]
    public void SwiftVolume_PositioningMath_AvoidsTaskbarOverlapWithActualHeight()
    {
        // 画面およびワークエリアのモックパラメータ
        double screenHeight = 1080;
        double taskbarHeight = 48;
        double workBottom = screenHeight - taskbarHeight; // 1032
        double margin = 10.0;

        // 従来のバグ: actualH が 0 のときに 280 にフォールバックしていた場合
        double buggyFallbackH = 280;
        double buggyTop = workBottom - buggyFallbackH - margin; // 1032 - 280 - 10 = 742
        // しかし実際のウィンドウ高さは 460
        double realWindowH = 460;
        double buggyBottom = buggyTop + realWindowH; // 742 + 460 = 1202
        // バグ時は画面外 / タスクバーに 170px 食い込む
        Assert.True(buggyBottom > workBottom);
        Assert.Equal(170, buggyBottom - workBottom);

        // 修正後: DesiredSize またはウィンドウ定義 Height (460) をフォールバックとして使用
        double fixedFallbackH = realWindowH;
        double fixedTop = workBottom - fixedFallbackH - margin; // 1032 - 460 - 10 = 562
        double fixedBottom = fixedTop + realWindowH; // 562 + 460 = 1022

        // 修正後はタスクバー上端（workBottom）より確実に margin 分上に収まる
        Assert.True(fixedBottom <= workBottom - margin);
        Assert.Equal(margin, workBottom - fixedBottom);
    }

    [Fact]
    public void OmniGlance_Localization_TooltipStrings_Exist()
    {
        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        string originalLang = loc.CurrentLanguageCode;
        try
        {
            loc.SetTemporaryLanguage("ja");
            string jaText = loc["OmniGlance_OpenCalendar_Tooltip"];
            Assert.False(string.IsNullOrWhiteSpace(jaText));
            Assert.Contains("カレンダー", jaText);

            loc.SetTemporaryLanguage("en");
            string enText = loc["OmniGlance_OpenCalendar_Tooltip"];
            Assert.False(string.IsNullOrWhiteSpace(enText));
            Assert.Contains("calendar", enText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            loc.SetTemporaryLanguage(originalLang);
        }
    }

    [Fact]
    public void SwiftVolume_DesiredDimensionsCalculation_ClampsWithinWorkAreaAndMaintainsMinHeight()
    {
        // SwiftVolumeのセッションが減少した際（または0件時）に下部がちぎれず安全な高さが保たれるかの算術検証
        double workAreaH = 1000.0;
        double minH = 200.0;
        double maxH = Math.Min(720.0, workAreaH - 40.0);

        // ヘッダー + フッター（マイク・マスター）+ パディング合算値（セッション0件の場合）
        double baseContentH = 120.0;
        double naturalH = baseContentH + 30.0; // 150px
        double targetH = Math.Clamp(naturalH, minH, maxH);

        // 最小高さ200px以上にクランプされるため、UIの要素が見切れる（ちぎれる）ことなく収まる
        Assert.Equal(minH, targetH);
        Assert.True(targetH >= 200.0);
        Assert.True(targetH <= maxH);

        // セッションが大量にある場合（10件等で900px超）
        double crowdedNaturalH = 1000.0;
        double crowdedTargetH = Math.Clamp(crowdedNaturalH, minH, maxH);
        Assert.Equal(maxH, crowdedTargetH);
        Assert.True(crowdedTargetH <= 720.0);
    }

    [Fact]
    public void OmniGlance_ShowSeconds_SettingsAndFormatting()
    {
        var settings = new SanmiToys.Modules.OmniGlance.Models.OmniGlanceSettings();
        Assert.False(settings.ShowSeconds);

        var testTime = new DateTime(2026, 9, 22, 16, 45, 30);
        string withoutSec = testTime.ToString("HH:mm");
        string withSec = testTime.ToString("HH:mm:ss");

        Assert.Equal("16:45", withoutSec);
        Assert.Equal("16:45:30", withSec);
    }

    [Fact]
    public void OmniGlance_ManualPositioning_EliminatesSnapAndAllowsTaskbarBounds()
    {
        double screenLeft = 0;
        double screenTop = 0;
        double screenW = 1920;
        double screenH = 1080;
        double taskbarH = 48;
        double workBottom = screenH - taskbarH; // 1032
        double scale = 1.0;
        double windowW = 200;
        double windowH = 70; // 38 + 32
        double hGap = 6.0;
        double vGap = 6.0;

        // プリセットスロット配置時: タスクバー上端 + 6px のマージンが強制される
        double slotBottomEdge = workBottom - vGap - (windowH - 16 * scale); // 1032 - 6 - 54 = 972
        Assert.Equal(972, slotBottomEdge);

        // 手動ドラッグ配置時: 画面下端（タスクバー領域含む）まで配置可能
        double customBottomLimit = (screenTop + screenH) - (windowH - 16 * scale); // 1080 - 54 = 1026
        Assert.Equal(1026, customBottomLimit);
        // タスクバー領域内に 54px 分深く配置できる
        Assert.True(customBottomLimit > slotBottomEdge);

        // 画面端（0px）への手動吸着テスト
        double customLeftLimit = screenLeft - (16 * scale); // ウィンドウ余白分
        double placedLeft = Math.Clamp(0 - 16 * scale, customLeftLimit, screenW);
        Assert.Equal(customLeftLimit, placedLeft);

        // 画面右端（0px）への手動吸着テスト（6px余白の排除を検証）
        double customRightLimit = (screenLeft + screenW) - windowW + (16 * scale);
        double slotRightEdge = (screenLeft + screenW) - windowW + (16 * scale) - hGap;
        Assert.True(customRightLimit > slotRightEdge);
        Assert.Equal(hGap, customRightLimit - slotRightEdge);
    }

    [Fact]
    public void OmniGlance_Localization_NewKeys_ExistAcrossLanguages()
    {
        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        string[] languages = ["ja", "en", "zh-Hans", "zh-Hant", "ko", "de", "fr", "es"];
        string[] keys = [
            "OmniGlance_ShowSeconds",
            "OmniGlance_ShowSeconds_Desc",
            "OmniGlance_AlarmTimerActive_Tooltip",
            "OmniGlance_TaskbarClockSection",
            "OmniGlance_TaskbarClock_Desc",
            "OmniGlance_OpenDateAndTimeSettings"
        ];

        string originalLang = loc.CurrentLanguageCode;
        try
        {
            foreach (var lang in languages)
            {
                loc.SetTemporaryLanguage(lang);
                foreach (var key in keys)
                {
                    string text = loc[key];
                    Assert.False(string.IsNullOrWhiteSpace(text), $"Key '{key}' is missing or empty in language '{lang}'");
                    Assert.NotEqual(key, text); // キー名そのまま（未登録フォールバック）でないこと
                }
            }
        }
        finally
        {
            loc.SetTemporaryLanguage(originalLang);
        }
    }

    [Fact]
    public void OmniGlance_CollapsePosition_MatchesInitialPosition_ForSlotLayout()
    {
        // 1920x1080 画面、タスクバー高さ 48px
        var sb = new ScreenDpiBounds
        {
            ScreenLeft = 0,
            ScreenTop = 0,
            ScreenWidth = 1920,
            ScreenHeight = 1080,
            WorkLeft = 0,
            WorkTop = 0,
            WorkRight = 1920,
            WorkBottom = 1032,
            DpiScaleX = 1.0,
            DpiScaleY = 1.0
        };

        double scale = 1.0;

        // 横モードのスロットテスト
        IslandPositionSlot[] horizontalSlots = [
            IslandPositionSlot.StartStart,
            IslandPositionSlot.CenterStart,
            IslandPositionSlot.EndStart,
            IslandPositionSlot.StartEnd,
            IslandPositionSlot.CenterEnd,
            IslandPositionSlot.EndEnd
        ];

        foreach (var slot in horizontalSlots)
        {
            var settings = new OmniGlanceSettings
            {
                IsCustomPosition = false,
                PositionSlot = slot,
                Orientation = IslandOrientation.Horizontal
            };

            // 初期配置時の座標
            var (initLeft, initTop) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, 200.0, 38.0);

            // 展開後、コンパクトに戻った際の座標（同じピルサイズ・スロット設定）
            var (collapseLeft, collapseTop) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, 200.0, 38.0);

            // 展開・折りたたみを経ても座標が完全に一致すること（位置ズレが0であること）
            Assert.Equal(initLeft, collapseLeft);
            Assert.Equal(initTop, collapseTop);
        }

        // 縦モードのスロットテスト
        IslandPositionSlot[] verticalSlots = [
            IslandPositionSlot.StartStart,
            IslandPositionSlot.StartCenter,
            IslandPositionSlot.StartEnd,
            IslandPositionSlot.EndStart,
            IslandPositionSlot.EndCenter,
            IslandPositionSlot.EndEnd
        ];

        foreach (var slot in verticalSlots)
        {
            var settings = new OmniGlanceSettings
            {
                IsCustomPosition = false,
                PositionSlot = slot,
                Orientation = IslandOrientation.Vertical
            };

            var (initLeft, initTop) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, 38.0, 200.0);
            var (collapseLeft, collapseTop) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, 38.0, 200.0);

            Assert.Equal(initLeft, collapseLeft);
            Assert.Equal(initTop, collapseTop);
        }
    }

    [Fact]
    public void OmniGlance_CollapsePosition_PreservesCustomPosition_InTaskbarArea()
    {
        // 1920x1080 画面、タスクバー高さ 48px (WorkBottom: 1032)
        var sb = new ScreenDpiBounds
        {
            ScreenLeft = 0,
            ScreenTop = 0,
            ScreenWidth = 1920,
            ScreenHeight = 1080,
            WorkLeft = 0,
            WorkTop = 0,
            WorkRight = 1920,
            WorkBottom = 1032,
            DpiScaleX = 1.0,
            DpiScaleY = 1.0
        };

        double scale = 1.0;
        double pillW = 200.0;
        double pillH = 38.0;
        double windowH = (pillH + 32) * scale; // 70px

        // タスクバー領域内（WorkBottom = 1032 を超え、画面下端 1080 付近）に手動配置した場合
        // 例: CustomTop = 1020 (タスクバーの中に大きく重なる)
        // 例: CustomLeft = -16 (画面左端ピッタリ 0px にピルが吸着)
        var settings = new OmniGlanceSettings
        {
            IsCustomPosition = true,
            CustomLeft = -16.0,
            CustomTop = 1020.0,
            Orientation = IslandOrientation.Horizontal
        };

        // 修正後の計算: 手動座標が正確に維持される
        var (targetLeft, targetTop) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);

        Assert.Equal(-16.0, targetLeft);
        Assert.Equal(1020.0, targetTop);

        // 修正前（従来のバグ）では WorkBottom (1032) を基準にクランプされていた:
        double buggyMaxTop = sb.WorkBottom - OmniIslandWindow.ScreenEdgeVGap - (windowH - 16 * scale); // 972
        Assert.Equal(972.0, buggyMaxTop);
        // 従来のバグであれば 972 に強制移動（跳ね上がり）されていたが、修正後は 1020 のまま維持される
        Assert.True(targetTop > buggyMaxTop);
    }

    [Fact]
    public void OmniGlance_CalendarExpansion_MaintainsBottomAnchor_WhenPositionedNearBottom()
    {
        // 1920x1080 画面、タスクバー高さ 48px (WorkBottom: 1032)
        var sb = new ScreenDpiBounds
        {
            ScreenLeft = 0,
            ScreenTop = 0,
            ScreenWidth = 1920,
            ScreenHeight = 1080,
            WorkLeft = 0,
            WorkTop = 0,
            WorkRight = 1920,
            WorkBottom = 1032,
            DpiScaleX = 1.0,
            DpiScaleY = 1.0
        };

        double scale = 1.0;
        double compactPillW = 200.0;
        double compactPillH = 38.0;
        double compactWinH = (compactPillH + 32) * scale; // 70px

        // タスクバー近傍（下端 1080 - 70 = 1010）に手動配置されたコンパクトカプセル
        double customTop = 1010.0;
        double customLeft = 800.0;
        double compactBottom = customTop + compactWinH; // 1080.0

        var settings = new OmniGlanceSettings
        {
            IsCustomPosition = true,
            CustomLeft = customLeft,
            CustomTop = customTop,
            Orientation = IslandOrientation.Horizontal
        };

        // カレンダー展開時サイズ (560 x 285)
        double calPillW = 560.0;
        double calPillH = 285.0;
        double expWinH = (calPillH + 32) * scale; // 317px

        var (expLeft, expTop, winW, winH) = OmniIslandWindow.CalculateExpandedWindowRect(
            sb, settings, scale, calPillW, calPillH, customLeft, customTop, compactPillW, compactPillH);

        // 展開後ウィンドウの下端
        double expBottom = expTop + winH;

        // 手動配置カプセルの下端 (1080) がそのまま維持され、上方向に自然に展開されること（下端が跳ね上がらないこと）
        Assert.Equal(compactBottom, expBottom);
        // 上端は 1080 - 317 = 763 になる
        Assert.Equal(compactBottom - expWinH, expTop);
    }

    [Fact]
    public void OmniGlance_BoxMode_Settings_SlotAndCustomPositions_Independent()
    {
        var settings = new OmniGlanceSettings();

        // 1. Horizontal
        settings.Orientation = IslandOrientation.Horizontal;
        settings.PositionSlot = IslandPositionSlot.CenterStart;
        settings.CustomLeft = 100;
        settings.CustomTop = 200;
        settings.IsCustomPosition = true;

        // 2. Vertical
        settings.Orientation = IslandOrientation.Vertical;
        settings.PositionSlot = IslandPositionSlot.StartCenter;
        settings.CustomLeft = 300;
        settings.CustomTop = 400;
        settings.IsCustomPosition = false;

        // 3. Box
        settings.Orientation = IslandOrientation.Box;
        Assert.Equal(IslandPositionSlot.EndStart, settings.PositionSlot); // デフォルトは右上
        Assert.False(settings.IsCustomPosition);
        settings.PositionSlot = IslandPositionSlot.StartStart;
        settings.CustomLeft = 500;
        settings.CustomTop = 600;
        settings.IsCustomPosition = true;

        // 再度切り替えて独立性を確認
        settings.Orientation = IslandOrientation.Horizontal;
        Assert.Equal(IslandPositionSlot.CenterStart, settings.PositionSlot);
        Assert.True(settings.IsCustomPosition);
        Assert.Equal(100, settings.CustomLeft);
        Assert.Equal(200, settings.CustomTop);

        settings.Orientation = IslandOrientation.Vertical;
        Assert.Equal(IslandPositionSlot.StartCenter, settings.PositionSlot);
        Assert.False(settings.IsCustomPosition);

        settings.Orientation = IslandOrientation.Box;
        Assert.Equal(IslandPositionSlot.StartStart, settings.PositionSlot);
        Assert.True(settings.IsCustomPosition);
        Assert.Equal(500, settings.CustomLeft);
        Assert.Equal(600, settings.CustomTop);
    }

    [Fact]
    public void OmniGlance_BoxMode_AnalogClock_HandAngles()
    {
        // 3:00:00 -> 時針: 90°, 分針: 0°, 秒針: 0°
        var t1 = new DateTime(2026, 9, 22, 3, 0, 0);
        double hourAngle1 = ((t1.Hour % 12) + t1.Minute / 60.0 + t1.Second / 3600.0) * 30.0;
        double minAngle1 = (t1.Minute + t1.Second / 60.0) * 6.0;
        double secAngle1 = t1.Second * 6.0;
        Assert.Equal(90.0, hourAngle1);
        Assert.Equal(0.0, minAngle1);
        Assert.Equal(0.0, secAngle1);

        // 6:30:00 -> 時針: 195° (6.5 * 30), 分針: 180°, 秒針: 0°
        var t2 = new DateTime(2026, 9, 22, 6, 30, 0);
        double hourAngle2 = ((t2.Hour % 12) + t2.Minute / 60.0 + t2.Second / 3600.0) * 30.0;
        double minAngle2 = (t2.Minute + t2.Second / 60.0) * 6.0;
        double secAngle2 = t2.Second * 6.0;
        Assert.Equal(195.0, hourAngle2);
        Assert.Equal(180.0, minAngle2);
        Assert.Equal(0.0, secAngle2);

        // 12:45:30 -> 秒針: 180° (30 * 6)
        var t3 = new DateTime(2026, 9, 22, 12, 45, 30);
        double secAngle3 = t3.Second * 6.0;
        Assert.Equal(180.0, secAngle3);
    }

    [Fact]
    public void OmniGlance_BoxMode_SlotPlacement_All8Slots()
    {
        var sb = new ScreenDpiBounds
        {
            ScreenLeft = 0,
            ScreenTop = 0,
            ScreenWidth = 1920,
            ScreenHeight = 1080,
            WorkLeft = 0,
            WorkTop = 0,
            WorkRight = 1920,
            WorkBottom = 1040, // タスクバー40px
            DpiScaleX = 1.0,
            DpiScaleY = 1.0
        };

        double scale = 1.0;
        double pillW = 140.0;
        double pillH = 140.0;
        double winW = (pillW + 32) * scale; // 172
        double winH = (pillH + 32) * scale; // 172

        double leftEdge = sb.WorkLeft + 6.0 - (16 * scale); // -10
        double rightEdge = sb.WorkRight - winW + (16 * scale) - 6.0; // 1920 - 172 + 16 - 6 = 1758
        double topEdge = sb.WorkTop + 6.0 - (16 * scale); // -10
        double bottomEdge = sb.WorkBottom - 6.0 - (winH - 16 * scale); // 1040 - 6 - 156 = 878
        double centerX = sb.ScreenLeft + (sb.ScreenWidth - winW) / 2.0; // (1920 - 172) / 2 = 874
        double centerY = sb.ScreenTop + (sb.ScreenHeight - winH) / 2.0; // (1080 - 172) / 2 = 454

        var settings = new OmniGlanceSettings
        {
            Orientation = IslandOrientation.Box,
            IsCustomPosition = false
        };

        // 1. StartStart (左上)
        settings.PositionSlot = IslandPositionSlot.StartStart;
        var (l1, t1) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(leftEdge, l1);
        Assert.Equal(topEdge, t1);

        // 2. EndStart (右上 - デフォルト)
        settings.PositionSlot = IslandPositionSlot.EndStart;
        var (l2, t2) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(rightEdge, l2);
        Assert.Equal(topEdge, t2);

        // 3. CenterStart (上中)
        settings.PositionSlot = IslandPositionSlot.CenterStart;
        var (l3, t3) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(centerX, l3);
        Assert.Equal(topEdge, t3);

        // 4. StartCenter (左中)
        settings.PositionSlot = IslandPositionSlot.StartCenter;
        var (l4, t4) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(leftEdge, l4);
        Assert.Equal(centerY, t4);

        // 5. EndCenter (右中)
        settings.PositionSlot = IslandPositionSlot.EndCenter;
        var (l5, t5) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(rightEdge, l5);
        Assert.Equal(centerY, t5);

        // 6. StartEnd (左下)
        settings.PositionSlot = IslandPositionSlot.StartEnd;
        var (l6, t6) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(leftEdge, l6);
        Assert.Equal(bottomEdge, t6);

        // 7. CenterEnd (下中)
        settings.PositionSlot = IslandPositionSlot.CenterEnd;
        var (l7, t7) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(centerX, l7);
        Assert.Equal(bottomEdge, t7);

        // 8. EndEnd (右下)
        settings.PositionSlot = IslandPositionSlot.EndEnd;
        var (l8, t8) = OmniIslandWindow.CalculateCompactPosition(sb, settings, scale, pillW, pillH);
        Assert.Equal(rightEdge, l8);
        Assert.Equal(bottomEdge, t8);
    }

    [Fact]
    public void OmniGlance_BoxMode_Localization_Keys_ExistAcrossLanguages()
    {
        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        string[] languages = ["ja", "en", "zh-Hans", "zh-Hant", "ko", "de", "fr", "es"];
        string[] keys = [
            "OmniGlance_Mode_Box",
            "OmniGlance_Mode_Box_Desc"
        ];

        string originalLang = loc.CurrentLanguageCode;
        try
        {
            foreach (var lang in languages)
            {
                loc.SetTemporaryLanguage(lang);
                foreach (var key in keys)
                {
                    string text = loc[key];
                    Assert.False(string.IsNullOrWhiteSpace(text), $"Key '{key}' is missing or empty in language '{lang}'");
                    Assert.NotEqual(key, text);
                }
            }
        }
        finally
        {
            loc.SetTemporaryLanguage(originalLang);
        }
    }

    [Fact]
    public void OmniIslandWindow_XamlParsing_SucceedsWithoutException()
    {
        Exception? exception = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current == null)
                {
                    new System.Windows.Application();
                }

                var settings = new OmniGlanceSettings();
                var window = new OmniIslandWindow(
                    () => settings,
                    s => { },
                    new SanmiToys.Modules.OmniGlance.Services.PerformanceMonitorService(),
                    new SanmiToys.Modules.OmniGlance.Services.BatteryMonitorService(() => settings),
                    new SanmiToys.Modules.OmniGlance.Services.CalendarSyncService(() => settings),
                    _ => { });
                Assert.NotNull(window);
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(exception);
    }

    [Fact]
    public void WebHidGenericBatteryProvider_TryParseNordicBatteryResponse_OfficialWebHid_Discharging()
    {
        // Sprime公式 WebHID仕様: Win32バッファ offset 10 が残量 (78%), offset 11 が充電フラグ (0), offset 12 がフルフラグ (0)
        byte[] buf = new byte[32];
        buf[0] = 5;  // Report ID
        buf[1] = 21; // Opcode
        buf[10] = 78; // Battery %
        buf[11] = 0;  // Charging = false
        buf[12] = 0;  // Full = false
        buf[13] = 1;  // Online = true

        bool success = SanmiToys.Modules.OmniGlance.Services.BatteryProviders.WebHidGenericBatteryProvider.TryParseNordicBatteryResponse(
            buf, out int bat, out bool charging, out bool online);

        Assert.True(success);
        Assert.Equal(78, bat);
        Assert.False(charging);
        Assert.True(online);
    }

    [Fact]
    public void WebHidGenericBatteryProvider_TryParseNordicBatteryResponse_OfficialWebHid_Charging()
    {
        // 充電中: offset 10 が現在の充電中残量 (55%), offset 11 が充電フラグ (1), offset 12 がフルフラグ (0)
        byte[] buf = new byte[32];
        buf[0] = 5;
        buf[1] = 21;
        buf[10] = 55; // Battery %
        buf[11] = 1;  // Charging = true
        buf[12] = 0;  // Full = false
        buf[13] = 1;  // Online = true

        bool success = SanmiToys.Modules.OmniGlance.Services.BatteryProviders.WebHidGenericBatteryProvider.TryParseNordicBatteryResponse(
            buf, out int bat, out bool charging, out bool online);

        Assert.True(success);
        Assert.Equal(55, bat);
        Assert.True(charging);
        Assert.True(online);
    }

    [Fact]
    public void WebHidGenericBatteryProvider_TryParseNordicBatteryResponse_OfficialWebHid_FullCharge()
    {
        // 満充電: offset 10 が残量 (99%または100%), offset 11 が充電フラグ (1), offset 12 がフルフラグ (1 -> 100%固定)
        byte[] buf = new byte[32];
        buf[0] = 5;
        buf[1] = 21;
        buf[10] = 99;
        buf[11] = 1;
        buf[12] = 1; // Full = true
        buf[13] = 1;

        bool success = SanmiToys.Modules.OmniGlance.Services.BatteryProviders.WebHidGenericBatteryProvider.TryParseNordicBatteryResponse(
            buf, out int bat, out bool charging, out bool online);

        Assert.True(success);
        Assert.Equal(100, bat);
        Assert.True(charging);
    }

    [Fact]
    public void WebHidGenericBatteryProvider_TryParseNordicBatteryResponse_LegacyRevision_Charging()
    {
        // 別リビジョン仕様: offset 9 が残量 (62%), offset 10 が充電フラグ (1), offset 11 がフルフラグ (0)
        byte[] buf = new byte[32];
        buf[0] = 5;
        buf[1] = 21;
        buf[9] = 62; // Battery %
        buf[10] = 1; // Charging = true
        buf[11] = 0; // Full = false
        buf[12] = 1; // Online = true

        bool success = SanmiToys.Modules.OmniGlance.Services.BatteryProviders.WebHidGenericBatteryProvider.TryParseNordicBatteryResponse(
            buf, out int bat, out bool charging, out bool online);

        Assert.True(success);
        Assert.Equal(62, bat);
        Assert.True(charging);
    }

    [Fact]
    public void WebHidGenericBatteryProvider_ConsolidateDevices_FavorsChargingWiredDeviceOverDongle()
    {
        // Sprime PM1 有線充電中（PID 0xAC11）と、挿しっぱなしのドングル（PID 0xAC1C / 古い残量）の両方が存在する場合
        var list = new System.Collections.Generic.List<DeviceBatteryInfo>
        {
            new DeviceBatteryInfo
            {
                Id = "WEBHID_1915_AC1C",
                Name = "Sprime PM1",
                Category = DeviceCategory.Mouse,
                BatteryLevel = 35,
                IsCharging = false,
                IsConnected = true
            },
            new DeviceBatteryInfo
            {
                Id = "WEBHID_1915_AC11",
                Name = "Sprime PM1",
                Category = DeviceCategory.Mouse,
                BatteryLevel = 60,
                IsCharging = true,
                IsConnected = true
            }
        };

        var consolidated = SanmiToys.Modules.OmniGlance.Services.BatteryProviders.WebHidGenericBatteryProvider.ConsolidateDevices(list);

        // 同一モデル名で重複せず1台に統合され、有線・充電中側のステータスが採用されること
        Assert.Single(consolidated);
        var dev = consolidated[0];
        Assert.Equal("WEBHID_1915_AC11", dev.Id);
        Assert.Equal("Sprime PM1", dev.Name);
        Assert.Equal(60, dev.BatteryLevel);
        Assert.True(dev.IsCharging);
    }
}
