using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using SanmiToys.Modules.OmniGlance.Models;
using SanmiToys.Modules.OmniGlance.Services.BatteryProviders;

namespace SanmiToys.Modules.OmniGlance.Services;

public class BatteryMonitorService : IDisposable
{
    private readonly Func<OmniGlanceSettings> _getSettings;
    private readonly List<IBatteryProvider> _providers = new();
    private readonly DemoBatteryProvider _demoProvider = new();
    private readonly Dictionary<string, bool> _lastKnownChargingStates = new(StringComparer.OrdinalIgnoreCase);
    private System.Threading.Timer? _scanTimer;
    private int _isScanning;
    private const int PROVIDER_SCAN_TIMEOUT_MS = 5000;

    public ObservableCollection<DeviceBatteryInfo> Devices { get; } = new();

    public event Action<DeviceBatteryInfo>? LowBatteryAlertTriggered;

    /// <summary>
    /// デバイスの充電状態が開始（true）または終了（false）へ切り替わったときに発火します。
    /// </summary>
    public event Action<DeviceBatteryInfo, bool>? ChargingStateChanged;

    /// <summary>
    /// バッテリーデバイス一覧のスキャン・更新完了時に発火します。
    /// </summary>
    public event Action<IReadOnlyList<DeviceBatteryInfo>>? DevicesUpdated;

    public void TriggerAlert(DeviceBatteryInfo device) => LowBatteryAlertTriggered?.Invoke(device);

    public BatteryMonitorService(Func<OmniGlanceSettings> getSettings)
    {
        _getSettings = getSettings;

        // 各種プロバイダーを登録
        _providers.Add(new SystemPowerBatteryProvider());
        _providers.Add(new BluetoothGattBatteryProvider());
        _providers.Add(new LogitechHidBatteryProvider());
        _providers.Add(new RazerHidBatteryProvider());
        _providers.Add(new WebHidGenericBatteryProvider());
        _providers.Add(new PhoneLinkBatteryProvider());

        foreach (var provider in _providers)
        {
            provider.DevicesChanged += OnProviderDevicesChanged;
        }
    }

    private void OnProviderDevicesChanged()
    {
        _ = ScanAsync();
    }

    public const int DefaultScanIntervalMs = 30000;

    public void Start(int intervalMs = DefaultScanIntervalMs)
    {
        Stop();
        foreach (var provider in _providers)
        {
            try { provider.StartWatching(); } catch { }
        }
        _scanTimer = new System.Threading.Timer(async _ => await ScanAsync(), null, 500, intervalMs);
    }

    public void Stop()
    {
        _scanTimer?.Dispose();
        _scanTimer = null;
        foreach (var provider in _providers)
        {
            try { provider.StopWatching(); } catch { }
        }
        SharedHidSnapshot.Clear();
    }

    public async Task ScanAsync()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0) return;

        try
        {
            var settings = _getSettings();
            var detectedMap = new Dictionary<string, DeviceBatteryInfo>();

            // 各プロバイダーを並列・タイムアウト付きでスキャン（切断直後のHID/BLEハングによる全体停止を防止）
            var providerTasks = _providers.Select(provider => ScanProviderWithTimeoutAsync(provider, settings)).ToArray();
            var providerResults = await Task.WhenAll(providerTasks).ConfigureAwait(false);

            foreach (var devList in providerResults)
            {
                foreach (var d in devList)
                {
                    // カテゴリ・ID・名前による重複除外
                    string key = $"{d.Category}_{d.Id}_{d.Name}".ToLowerInvariant();
                    if (!detectedMap.ContainsKey(key))
                    {
                        detectedMap[key] = d;
                    }
                }
            }

            // デモ表示が有効な場合
            if (settings.EnableDemoDevices)
            {
                var demos = await _demoProvider.GetDevicesAsync(settings).ConfigureAwait(false);
                foreach (var d in demos)
                {
                    string key = $"{d.Category}_{d.Id}_{d.Name}".ToLowerInvariant();
                    if (!detectedMap.ContainsKey(key))
                    {
                        detectedMap[key] = d;
                    }
                }
            }

            // 同一名デバイスが複数存在する場合、充電中（IsCharging == true）または有効残量のものを優先して統合
            var consolidatedDetected = new List<DeviceBatteryInfo>();
            foreach (var group in detectedMap.Values.GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                var items = group.ToList();
                if (items.Count == 1)
                {
                    consolidatedDetected.Add(items[0]);
                }
                else
                {
                    var best = items.FirstOrDefault(d => d.IsCharging)
                               ?? items.FirstOrDefault(d => d.BatteryLevel > 0)
                               ?? items[0];
                    consolidatedDetected.Add(best);
                }
            }

            var detected = consolidatedDetected;

            Action applyAction = () =>
            {
                var toRemove = Devices.Where(d => detected.All(x => x.Id != d.Id && x.Name != d.Name)).ToList();
                foreach (var rem in toRemove) Devices.Remove(rem);

                foreach (var det in detected)
                {
                    var existing = Devices.FirstOrDefault(d => d.Id == det.Id || d.Name == det.Name);
                    if (existing != null)
                    {
                        existing.Name = det.Name;
                        existing.Category = det.Category;
                        existing.BatteryLevel = det.BatteryLevel;
                        existing.IsCharging = det.IsCharging;
                        existing.IsConnected = det.IsConnected;
                        existing.IsLowBattery = det.IsLowBattery;
                        existing.IsCriticalBattery = det.IsCriticalBattery;
                        existing.IsOptionEnabled = !settings.DisabledDeviceIds.Contains(existing.Id) && !settings.DisabledDeviceIds.Contains(existing.Name);

                        CheckAndTriggerAlert(existing, settings, LowBatteryAlertTriggered);
                        CheckAndTriggerChargingAlert(existing, settings);
                    }
                    else
                    {
                        det.IsOptionEnabled = !settings.DisabledDeviceIds.Contains(det.Id) && !settings.DisabledDeviceIds.Contains(det.Name);
                        Devices.Add(det);
                        CheckAndTriggerAlert(det, settings, LowBatteryAlertTriggered);
                        CheckAndTriggerChargingAlert(det, settings);
                    }
                }

                DevicesUpdated?.Invoke(Devices.ToList());
            };

            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                await app.Dispatcher.InvokeAsync(applyAction);
            }
            else
            {
                applyAction();
            }
        }
        catch { }
        finally
        {
            SharedHidSnapshot.Clear();
            System.Threading.Interlocked.Exchange(ref _isScanning, 0);
        }
    }

    internal static async Task<List<DeviceBatteryInfo>> ScanProviderWithTimeoutAsync(IBatteryProvider provider, OmniGlanceSettings settings, int timeoutMs = PROVIDER_SCAN_TIMEOUT_MS)
    {
        try
        {
            var scanTask = provider.GetDevicesAsync(settings);
            var completed = await Task.WhenAny(scanTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (completed == scanTask)
            {
                return await scanTask.ConfigureAwait(false);
            }
        }
        catch { }

        return new List<DeviceBatteryInfo>();
    }

    private static bool CheckAndTriggerAlert(DeviceBatteryInfo device, OmniGlanceSettings settings, Action<DeviceBatteryInfo>? alertCallback)
    {
        if (!settings.IsLowBatteryAlertEnabled || !device.IsOptionEnabled)
        {
            device.LastAlertedLevel = -1;
            return false;
        }

        if (device.IsCharging)
        {
            // 充電中で残量がしきい値を超えて回復した場合はアラート履歴をリセット
            if (device.BatteryLevel > settings.LowBatteryThreshold)
            {
                device.LastAlertedLevel = -1;
            }
            return false;
        }

        int level = device.BatteryLevel;
        if (level > settings.LowBatteryThreshold)
        {
            device.LastAlertedLevel = -1;
            return false;
        }

        int last = device.LastAlertedLevel;
        bool shouldTrigger = false;

        if (last < 0)
        {
            // 初回（警告しきい値以下に突入時）
            shouldTrigger = true;
        }
        else if (level <= 10 && last > 10)
        {
            // 10% マイルストーン
            shouldTrigger = true;
        }
        else if (level <= 5 && last > 5)
        {
            // 5% マイルストーン
            shouldTrigger = true;
        }
        else if (level < 5 && level < last)
        {
            // 5% 以下は 1% 低下するごとに再表示 (4%, 3%, 2%, 1%, 0%)
            shouldTrigger = true;
        }
        else if (level > last)
        {
            // 残量が増加（一時的復帰や充電等）した場合は履歴を更新
            device.LastAlertedLevel = level;
        }

        if (shouldTrigger)
        {
            device.LastAlertedLevel = level;
            alertCallback?.Invoke(device);
            return true;
        }

        return false;
    }

    private void CheckAndTriggerChargingAlert(DeviceBatteryInfo device, OmniGlanceSettings settings)
    {
        bool? transition = EvaluateChargingTransition(_lastKnownChargingStates, device, settings);
        if (transition.HasValue)
        {
            ChargingStateChanged?.Invoke(device, transition.Value);
        }
    }

    /// <summary>
    /// デバイスの前回充電状態と比較し、初回検出時は基準記録のみ行い、
    /// 充電開始（false→true）または充電終了（true→false）へ遷移した場合のみ新しい状態を返します。
    /// </summary>
    internal static bool? EvaluateChargingTransition(
        IDictionary<string, bool> stateCache,
        DeviceBatteryInfo device,
        OmniGlanceSettings settings)
    {
        if (device == null) return null;

        // 同一デバイスの有線/無線 PID 切替をまたいで遷移を追跡できるよう、名前を優先キーにする
        string key = !string.IsNullOrWhiteSpace(device.Name) ? device.Name.Trim() : device.Id;
        if (string.IsNullOrWhiteSpace(key)) return null;

        bool current = device.IsCharging;
        if (!stateCache.TryGetValue(key, out bool previous))
        {
            // 初回検出時は現在状態をベースライン記録するのみ（起動直後の誤通知を防止）
            stateCache[key] = current;
            return null;
        }

        if (previous == current)
        {
            return null;
        }

        stateCache[key] = current;

        if (!settings.EnableChargingStateAlert || !device.IsOptionEnabled)
        {
            return null;
        }

        return current;
    }

    public void Dispose()
    {
        Stop();
        foreach (var provider in _providers)
        {
            provider.DevicesChanged -= OnProviderDevicesChanged;
            if (provider is IDisposable disp)
            {
                disp.Dispose();
            }
        }
    }
}
