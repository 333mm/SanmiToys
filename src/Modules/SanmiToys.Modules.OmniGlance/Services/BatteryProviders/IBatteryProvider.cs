using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Services.BatteryProviders;

public interface IBatteryProvider
{
    string ProviderName { get; }
    Task<List<DeviceBatteryInfo>> GetDevicesAsync(OmniGlanceSettings settings);

    /// <summary>
    /// デバイス着脱のイベント監視を開始します（バッテリー監視サービス稼働中のみ有効化）。
    /// </summary>
    void StartWatching() { }

    /// <summary>
    /// デバイス着脱のイベント監視を停止します。
    /// </summary>
    void StopWatching() { }

    event Action? DevicesChanged
    {
        add { }
        remove { }
    }
}
