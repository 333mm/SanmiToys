using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;

namespace SanmiToys.Modules.OmniGlance.Services.BatteryProviders;

/// <summary>
/// 1回のバッテリー監視スキャン内で複数の HID プロバイダー（Logitech / Razer / WebHID）が
/// 同じ WinRT <see cref="DeviceInformation.FindAllAsync"/> クエリを重複発行するのを防ぐための共有スナップショットキャッシュ。
/// </summary>
internal static class SharedHidSnapshot
{
    public const string PropBatteryPercentage = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const string HidAqsFilter = "System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\"";

    private static readonly string[] RequestedProperties =
    {
        PropBatteryPercentage,
        "System.ItemNameDisplay",
        "System.Devices.Aep.IsConnected",
        "System.Devices.DeviceManufacturer"
    };

    private static readonly object _lock = new();
    private static Task<IReadOnlyList<DeviceInformation>>? _inflightTask;
    private static IReadOnlyList<DeviceInformation>? _cachedDevices;
    private static long _cachedAtTicks;
    private const long SnapshotTtlMs = 2500;

    /// <summary>
    /// 現在のスキャン周期内で共有される HID デバイス一覧を取得します。
    /// 同時呼び出しは 1 回の WinRT クエリに合流され、TTL 内はキャッシュを再利用します。
    /// </summary>
    public static Task<IReadOnlyList<DeviceInformation>> GetHidDevicesAsync()
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_cachedDevices != null && (now - _cachedAtTicks) < SnapshotTtlMs)
            {
                return Task.FromResult(_cachedDevices);
            }

            if (_inflightTask != null)
            {
                return _inflightTask;
            }

            _inflightTask = FetchCoreAsync();
            return _inflightTask;
        }
    }

    /// <summary>
    /// スキャン完了後にスナップショット参照を解放し、WinRT DeviceInformation オブジェクトの長期保持を防ぎます。
    /// </summary>
    public static void Clear()
    {
        lock (_lock)
        {
            _cachedDevices = null;
            _cachedAtTicks = 0;
        }
    }

    private static async Task<IReadOnlyList<DeviceInformation>> FetchCoreAsync()
    {
        try
        {
            var col = await DeviceInformation.FindAllAsync(HidAqsFilter, RequestedProperties).AsTask().ConfigureAwait(false);
            IReadOnlyList<DeviceInformation> list = col != null
                ? new List<DeviceInformation>(col)
                : Array.Empty<DeviceInformation>();

            lock (_lock)
            {
                _cachedDevices = list;
                _cachedAtTicks = Environment.TickCount64;
                _inflightTask = null;
            }
            return list;
        }
        catch
        {
            lock (_lock)
            {
                _inflightTask = null;
            }
            return Array.Empty<DeviceInformation>();
        }
    }
}
