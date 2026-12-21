using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// タスクトレイアイコンのドラッグ＆ドロップ並び替えおよび物理スロット再バインドの単体テスト。
/// </summary>
public class TrayReorderTests
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    [Fact]
    public void CalculateDragTargetIndex_IsMonotonicAndDoesNotOscillate_ForUniformAndUnequalCards()
    {
        // 不均一幅カード: [A(64), B(100), C(64), D(120)] (間隔6px)
        var widths = new List<double> { 64, 100, 64, 120 };

        static List<(double Start, double Length)> BuildBounds(IReadOnlyList<double> sizes, double gap = 6.0)
        {
            var result = new List<(double Start, double Length)>(sizes.Count);
            double cursor = 0;
            foreach (double len in sizes)
            {
                result.Add((cursor, len));
                cursor += len + gap;
            }
            return result;
        }

        // B (index 1, width 100) を C (index 2, mid=208) を越える位置 212 へドラッグ
        var initialBounds = BuildBounds(widths);
        int target = OmniTrayIconManager.CalculateDragTargetIndex(1, 212, initialBounds);
        Assert.Equal(2, target);

        // レイアウト更新後に同じポインタ座標 212 で再計算しても index 2 のまま振動しないこと
        double moved = widths[1];
        widths.RemoveAt(1);
        widths.Insert(target, moved);
        var updatedBounds = BuildBounds(widths);
        int reEvaluated = OmniTrayIconManager.CalculateDragTargetIndex(target, 212, updatedBounds);
        Assert.Equal(target, reEvaluated);

        // さらに左端 (pointer=10) へドラッグしてもレイアウト更新後に index 0 で安定すること
        int targetLeft = OmniTrayIconManager.CalculateDragTargetIndex(target, 10, updatedBounds);
        Assert.Equal(0, targetLeft);

        moved = widths[target];
        widths.RemoveAt(target);
        widths.Insert(targetLeft, moved);
        var leftBounds = BuildBounds(widths);
        Assert.Equal(0, OmniTrayIconManager.CalculateDragTargetIndex(0, 10, leftBounds));
    }

    [Fact]
    public void MergeReorderedKeys_PreservesDisconnectedBatteryKeysAndAppliesNewOrder()
    {
        var existingOrder = new List<string>
        {
            OmniTrayIconManager.KeyCpuUsage,
            OmniTrayIconManager.KeyBatteryPrefix + "OFFLINE_MOUSE",
            OmniTrayIconManager.KeyCpuTemp,
            OmniTrayIconManager.KeyBatteryPrefix + "ONLINE_KB",
            OmniTrayIconManager.KeyGpuTemp
        };

        var displayedAfterDrag = new List<string>
        {
            OmniTrayIconManager.KeyBatteryPrefix + "ONLINE_KB",
            OmniTrayIconManager.KeyGpuTemp,
            OmniTrayIconManager.KeyCpuUsage,
            OmniTrayIconManager.KeyCpuTemp
        };

        var merged = OmniTrayIconManager.MergeReorderedKeys(existingOrder, displayedAfterDrag);

        Assert.Equal(new[]
        {
            OmniTrayIconManager.KeyBatteryPrefix + "ONLINE_KB",
            OmniTrayIconManager.KeyBatteryPrefix + "OFFLINE_MOUSE",
            OmniTrayIconManager.KeyGpuTemp,
            OmniTrayIconManager.KeyCpuUsage,
            OmniTrayIconManager.KeyCpuTemp
        }, merged);
    }

    [Fact]
    public void MergeReorderedKeys_ReplacesGenericBatteryPlaceholderWhenSpecificBatteryExists()
    {
        var existingOrder = new List<string>
        {
            OmniTrayIconManager.KeyCpuTemp,
            OmniTrayIconManager.KeyBattery,
            OmniTrayIconManager.KeyGpuTemp
        };

        var displayedAfterDrag = new List<string>
        {
            OmniTrayIconManager.KeyGpuTemp,
            OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1",
            OmniTrayIconManager.KeyCpuTemp
        };

        var merged = OmniTrayIconManager.MergeReorderedKeys(existingOrder, displayedAfterDrag);

        Assert.Equal(displayedAfterDrag, merged);
    }

    [Fact]
    public void OmniTrayIconManager_ReorderSameCount_RebindsInPlaceWithoutDeleteOrAdd()
    {
        RunOnSta(() =>
        {
            var settings = new OmniGlanceSettings
            {
                IsEnabled = true,
                EnableTrayIcons = true,
                TrayShowCpuUsage = false,
                TrayShowCpuTemp = true,
                TrayShowGpuUsage = false,
                TrayShowGpuTemp = true,
                TrayShowRamUsage = false,
                TrayShowPowerUsage = false,
                TrayShowBattery = true,
                TrayItemOrder = new List<string>
                {
                    OmniTrayIconManager.KeyCpuTemp,
                    OmniTrayIconManager.KeyGpuTemp,
                    OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1"
                }
            };

            using var perf = new PerformanceMonitorService(() => settings);
            using var bat = new BatteryMonitorService(() => settings);
            bat.Devices.Add(new DeviceBatteryInfo
            {
                Id = "MOUSE_1",
                Name = "Gaming Mouse",
                Category = DeviceCategory.Mouse,
                BatteryLevel = 82,
                IsConnected = true
            });

            var shellCalls = new List<(uint Msg, uint Id)>();
            using var manager = new OmniTrayIconManager(
                () => settings,
                _ => { },
                perf,
                bat)
            {
                RunOnCurrentThreadForTest = true,
                ShellNotifyOverride = (msg, id) =>
                {
                    shellCalls.Add((msg, id));
                    return true;
                }
            };

            // 1. 初期起動: 右端から (Value -> Icon) の順で NIM_ADD されること
            manager.Start();

            var initialAdds = shellCalls.Where(c => c.Msg == NIM_ADD).Select(c => c.Id).ToList();
            Assert.Equal(new uint[] { 4502, 4501, 4504, 4503, 4506, 4505 }, initialAdds);

            var initialBindings = manager.GetActiveSlotBindingsForTest();
            Assert.Equal(new[]
            {
                OmniTrayIconManager.KeyCpuTemp,
                OmniTrayIconManager.KeyGpuTemp,
                OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1"
            }, initialBindings.Select(b => b.BoundKey).ToArray());

            // 2. D&D で並び替え: バッテリーを先頭へ移動
            shellCalls.Clear();
            settings.TrayItemOrder = new List<string>
            {
                OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1",
                OmniTrayIconManager.KeyCpuTemp,
                OmniTrayIconManager.KeyGpuTemp
            };
            manager.ApplySettings(forceRebuildOrder: true);

            // 並び替え時に NIM_DELETE / NIM_ADD を一切発行せず、NIM_MODIFY のみで差し替えること
            Assert.DoesNotContain(shellCalls, c => c.Msg == NIM_DELETE);
            Assert.DoesNotContain(shellCalls, c => c.Msg == NIM_ADD);
            Assert.True(shellCalls.Count(c => c.Msg == NIM_MODIFY) >= 6);

            var reorderedBindings = manager.GetActiveSlotBindingsForTest();
            Assert.Equal(new[]
            {
                OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1",
                OmniTrayIconManager.KeyCpuTemp,
                OmniTrayIconManager.KeyGpuTemp
            }, reorderedBindings.Select(b => b.BoundKey).ToArray());

            // クリック時のキー解決も新しい並び順に追従していること（左端 4505/4506 -> バッテリー、右端 4501/4502 -> GPU温度）
            Assert.Equal(OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", manager.FindOrderKeyBySlotId(4505));
            Assert.Equal(OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", manager.FindOrderKeyBySlotId(4506));
            Assert.Equal(OmniTrayIconManager.KeyCpuTemp, manager.FindOrderKeyBySlotId(4503));
            Assert.Equal(OmniTrayIconManager.KeyGpuTemp, manager.FindOrderKeyBySlotId(4501));
        });
    }

    [Fact]
    public void OmniTrayIconManager_IncreaseAndDecreaseCount_OnlyAddsOrRemovesDeltaSlots()
    {
        RunOnSta(() =>
        {
            var settings = new OmniGlanceSettings
            {
                IsEnabled = true,
                EnableTrayIcons = true,
                TrayShowCpuUsage = false,
                TrayShowCpuTemp = true,
                TrayShowGpuUsage = false,
                TrayShowGpuTemp = true,
                TrayShowRamUsage = false,
                TrayShowPowerUsage = false,
                TrayShowBattery = false,
                TrayItemOrder = new List<string>
                {
                    OmniTrayIconManager.KeyRamUsage,
                    OmniTrayIconManager.KeyCpuTemp,
                    OmniTrayIconManager.KeyGpuTemp
                }
            };

            using var perf = new PerformanceMonitorService(() => settings);
            using var bat = new BatteryMonitorService(() => settings);
            var shellCalls = new List<(uint Msg, uint Id)>();
            using var manager = new OmniTrayIconManager(
                () => settings,
                _ => { },
                perf,
                bat)
            {
                RunOnCurrentThreadForTest = true,
                ShellNotifyOverride = (msg, id) =>
                {
                    shellCalls.Add((msg, id));
                    return true;
                }
            };

            manager.Start();
            Assert.Equal(
                new[] { OmniTrayIconManager.KeyCpuTemp, OmniTrayIconManager.KeyGpuTemp },
                manager.GetActiveSlotBindingsForTest().Select(b => b.BoundKey).ToArray());

            // RAM を先頭に追加 (2 -> 3): 既存スロットは削除せず、左端スロット (4506, 4505) のみ追加
            shellCalls.Clear();
            settings.TrayShowRamUsage = true;
            manager.ApplySettings();

            Assert.DoesNotContain(shellCalls, c => c.Msg == NIM_DELETE);
            Assert.Equal(new uint[] { 4506, 4505 }, shellCalls.Where(c => c.Msg == NIM_ADD).Select(c => c.Id).ToArray());
            Assert.Equal(
                new[] { OmniTrayIconManager.KeyRamUsage, OmniTrayIconManager.KeyCpuTemp, OmniTrayIconManager.KeyGpuTemp },
                manager.GetActiveSlotBindingsForTest().Select(b => b.BoundKey).ToArray());

            // GPU温度を非表示 (3 -> 2): 余剰となった左端スロット (4505, 4506) のみ削除し、残り2スロットへ再バインド
            shellCalls.Clear();
            settings.TrayShowGpuTemp = false;
            manager.ApplySettings();

            Assert.DoesNotContain(shellCalls, c => c.Msg == NIM_ADD);
            var deletedIds = shellCalls.Where(c => c.Msg == NIM_DELETE).Select(c => c.Id).OrderBy(id => id).ToArray();
            Assert.Equal(new uint[] { 4505, 4506 }, deletedIds);
            Assert.Equal(
                new[] { OmniTrayIconManager.KeyRamUsage, OmniTrayIconManager.KeyCpuTemp },
                manager.GetActiveSlotBindingsForTest().Select(b => b.BoundKey).ToArray());
            Assert.Null(manager.FindOrderKeyBySlotId(4505));
        });
    }

    [Fact]
    public void OmniTrayIconManager_ScrambledTaskbarRects_EnforcesIconThenValueOrder()
    {
        RunOnSta(() =>
        {
            var settings = new OmniGlanceSettings
            {
                IsEnabled = true,
                EnableTrayIcons = true,
                TrayShowCpuUsage = false,
                TrayShowCpuTemp = true,
                TrayShowGpuUsage = false,
                TrayShowGpuTemp = true,
                TrayShowRamUsage = false,
                TrayShowPowerUsage = false,
                TrayShowBattery = true,
                TrayItemOrder = new List<string>
                {
                    OmniTrayIconManager.KeyCpuTemp,
                    OmniTrayIconManager.KeyGpuTemp,
                    OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1"
                }
            };

            using var perf = new PerformanceMonitorService(() => settings);
            using var bat = new BatteryMonitorService(() => settings);
            bat.Devices.Add(new DeviceBatteryInfo
            {
                Id = "MOUSE_1",
                Name = "Gaming Mouse",
                Category = DeviceCategory.Mouse,
                BatteryLevel = 76,
                IsConnected = true
            });

            // 「アイコン数字 アイコン数字 数字アイコン」になるような反転配置 (4502 が 4501 の左にある) を模擬
            var rectMap = new Dictionary<uint, (int Left, int Top, int Right, int Bottom)>
            {
                [4505] = (1600, 1040, 1624, 1080),
                [4506] = (1624, 1040, 1648, 1080),
                [4503] = (1648, 1040, 1672, 1080),
                [4504] = (1672, 1040, 1696, 1080),
                [4502] = (1696, 1040, 1720, 1080),
                [4501] = (1720, 1040, 1744, 1080)
            };

            var shellCalls = new List<(uint Msg, uint Id)>();
            using var manager = new OmniTrayIconManager(
                () => settings,
                _ => { },
                perf,
                bat)
            {
                RunOnCurrentThreadForTest = true,
                ShellNotifyOverride = (msg, id) =>
                {
                    shellCalls.Add((msg, id));
                    return true;
                },
                ShellGetRectOverride = id => rectMap.TryGetValue(id, out var r) ? r : null
            };

            manager.Start();

            // 左から右へ必ず [Icon, Value, Icon, Value, Icon, Value] となること
            var roles = manager.GetActiveSlotRolesForTest();
            Assert.Equal(new[]
            {
                (4505u, OmniTrayIconManager.KeyCpuTemp, OmniTrayIconManager.TraySlotRole.Icon),
                (4506u, OmniTrayIconManager.KeyCpuTemp, OmniTrayIconManager.TraySlotRole.Value),
                (4503u, OmniTrayIconManager.KeyGpuTemp, OmniTrayIconManager.TraySlotRole.Icon),
                (4504u, OmniTrayIconManager.KeyGpuTemp, OmniTrayIconManager.TraySlotRole.Value),
                (4502u, OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", OmniTrayIconManager.TraySlotRole.Icon),
                (4501u, OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", OmniTrayIconManager.TraySlotRole.Value)
            }, roles);

            // さらにタスクバー上で直接ドラッグされて「数字アイコンアイコン数字」型にバラけても自動修復されること
            shellCalls.Clear();
            rectMap[4502] = (1580, 1040, 1604, 1080);
            rectMap[4505] = (1604, 1040, 1628, 1080);
            rectMap[4504] = (1628, 1040, 1652, 1080);
            rectMap[4501] = (1652, 1040, 1676, 1080);
            rectMap[4506] = (1676, 1040, 1700, 1080);
            rectMap[4503] = (1700, 1040, 1724, 1080);

            manager.UpdateAllIcons();

            Assert.DoesNotContain(shellCalls, c => c.Msg == NIM_DELETE);
            Assert.DoesNotContain(shellCalls, c => c.Msg == NIM_ADD);
            Assert.True(shellCalls.Count(c => c.Msg == NIM_MODIFY) >= 6);

            var healedRoles = manager.GetActiveSlotRolesForTest();
            Assert.Equal(new[]
            {
                (4502u, OmniTrayIconManager.KeyCpuTemp, OmniTrayIconManager.TraySlotRole.Icon),
                (4505u, OmniTrayIconManager.KeyCpuTemp, OmniTrayIconManager.TraySlotRole.Value),
                (4504u, OmniTrayIconManager.KeyGpuTemp, OmniTrayIconManager.TraySlotRole.Icon),
                (4501u, OmniTrayIconManager.KeyGpuTemp, OmniTrayIconManager.TraySlotRole.Value),
                (4506u, OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", OmniTrayIconManager.TraySlotRole.Icon),
                (4503u, OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", OmniTrayIconManager.TraySlotRole.Value)
            }, healedRoles);

            // クリック時のキー解決も物理再バインド後の役割に一致すること
            Assert.Equal(OmniTrayIconManager.KeyCpuTemp, manager.FindOrderKeyBySlotId(4502));
            Assert.Equal(OmniTrayIconManager.KeyCpuTemp, manager.FindOrderKeyBySlotId(4505));
            Assert.Equal(OmniTrayIconManager.KeyBatteryPrefix + "MOUSE_1", manager.FindOrderKeyBySlotId(4503));
        });
    }

    [Fact]
    public void ResolvePhysicalSlotOrder_SeparatesTaskbarSlotsFromOverflowChevronDuplicates()
    {
        var chevronRect = (1540, 1040, 1572, 1080);
        var input = new List<(uint SlotId, (int Left, int Top, int Right, int Bottom)? Rect)>
        {
            (4505, chevronRect),                 // オーバーフロー (重複矩形)
            (4506, chevronRect),                 // オーバーフロー (重複矩形)
            (4503, (1648, 1040, 1672, 1080)),    // タスクバー右寄り
            (4504, (1672, 1040, 1696, 1080)),    // タスクバー最右
            (4501, (1624, 1040, 1648, 1080)),    // タスクバー (4502 より右に配置)
            (4502, (1600, 1040, 1624, 1080))     // タスクバー最左
        };

        var ordered = OmniTrayIconManager.ResolvePhysicalSlotOrder(input);

        // タスクバー上の4スロットが物理的な左→右順、続けてオーバーフローの2スロットが既定順で並ぶこと
        Assert.Equal(new uint[] { 4502, 4501, 4503, 4504, 4505, 4506 }, ordered);
    }

    private static void RunOnSta(Action action)
    {
        Exception? threadEx = null;
        var t = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        Assert.Null(threadEx);
    }
}
