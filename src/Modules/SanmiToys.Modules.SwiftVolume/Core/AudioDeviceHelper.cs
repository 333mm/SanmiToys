using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SanmiToys.Modules.SwiftVolume.Core;

public class AudioDeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public float Volume { get; set; }
    public bool IsMuted { get; set; }
    public bool IsDefault { get; set; }
}

public static class AudioDeviceHelper
{
    private static MMDeviceEnumerator? _notificationEnumerator;
    private static MMDevice? _currentDefaultDevice;
    private static AudioEndpointVolumeNotificationDelegate? _volumeNotificationHandler;
    private static MMDevice? _currentDefaultInputDevice;
    private static AudioEndpointVolumeNotificationDelegate? _inputVolumeNotificationHandler;
    private static string _lastDefaultInputDeviceId = "";
    private static readonly AudioNotificationClient _notificationClient = new();
    private static readonly object _deviceLock = new();
    private static int _syncRequestId = 0;
    private static string _lastDefaultDeviceId = "";
    private static volatile string _cachedDefaultDeviceName = "";
    private static float _lastSyncedVolume = -1f;
    private static bool _lastSyncedMuted = false;
    private static long _lastEndpointVerifyTicks = 0;
    private const long ENDPOINT_VERIFY_INTERVAL_MS = 15000;

    public static event Action<float, bool>? MasterVolumeChanged;
    public static event Action? DefaultDeviceChanged;
    /// <summary>
    /// 既定入力（マイク）デバイスのミュート状態が変更されたときに発火します（完全イベント駆動）。
    /// </summary>
    public static event Action<bool>? InputMuteChanged;

    static AudioDeviceHelper()
    {
        try
        {
            _notificationEnumerator = new MMDeviceEnumerator();
            _notificationEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Error("SwiftVolume", "Failed to register endpoint notification callback", ex);
        }

        try
        {
            AttachToDefaultDevice();
            AttachToDefaultInputDevice();
        }
        catch { }
    }

    private class AudioNotificationClient : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow dataFlow, Role role, string defaultDeviceId)
        {
            if (dataFlow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
            {
                ScheduleDeviceChange();
            }
            else if (dataFlow == DataFlow.Capture && (role == Role.Communications || role == Role.Multimedia))
            {
                ScheduleDeviceChange();
            }
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            ScheduleDeviceChange();
        }

        public void OnDeviceAdded(string pwstrDeviceId)
        {
            ScheduleDeviceChange();
        }

        public void OnDeviceRemoved(string deviceId)
        {
            ScheduleDeviceChange();
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        private static void ScheduleDeviceChange()
        {
            int currentId = Interlocked.Increment(ref _syncRequestId);

            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    // 連続変更のバウンスを吸収 (120ms) し、同一IDの再接続でもCOMプロキシを強制再アタッチ
                    await System.Threading.Tasks.Task.Delay(120).ConfigureAwait(false);
                    if (Interlocked.CompareExchange(ref _syncRequestId, 0, 0) != currentId)
                    {
                        return;
                    }

                    PerformDeviceSync(forceReattach: true);

                    // USB/Bluetooth等のドライバ初期化遅延をカバーするため、安定後に再検証
                    await System.Threading.Tasks.Task.Delay(750).ConfigureAwait(false);
                    if (Interlocked.CompareExchange(ref _syncRequestId, 0, 0) != currentId)
                    {
                        return;
                    }

                    PerformDeviceSync(forceReattach: false);
                }
                catch (Exception ex)
                {
                    SanmiToys.Core.Services.AppLogger.Error("SwiftVolume", "Error in ScheduleDeviceChange", ex);
                }
            });
        }

        private static void PerformDeviceSync(bool forceReattach)
        {
            try
            {
                bool deviceChanged = AttachToDefaultDevice(forceReattach);
                bool inputChanged = AttachToDefaultInputDevice(forceReattach);
                if (deviceChanged || inputChanged)
                {
                    try { DefaultDeviceChanged?.Invoke(); } catch { }
                }
                if (inputChanged)
                {
                    try { InputMuteChanged?.Invoke(GetIsInputMuted()); } catch { }
                }

                float vol = GetMasterVolume();
                bool muted = GetIsMuted();

                bool volumeChanged = Math.Abs(_lastSyncedVolume - vol) > 0.5f || _lastSyncedMuted != muted;
                if (deviceChanged || volumeChanged || forceReattach)
                {
                    _lastSyncedVolume = vol;
                    _lastSyncedMuted = muted;
                    try { MasterVolumeChanged?.Invoke(vol, muted); } catch { }
                    SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"Default audio device synced: {GetDefaultDeviceName()} (Vol: {vol:F0}%, Muted: {muted})");
                }
            }
            catch (Exception ex)
            {
                SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"Error during audio device sync: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 現在の既定出力デバイスへ再アタッチします。
    /// forceReattach が true の場合、同一デバイスIDであっても古いCOMプロキシを破棄して再接続します。
    /// </summary>
    private static bool AttachToDefaultDevice(bool forceReattach = false)
    {
        // 1. 重い COM 操作（エンドポイント取得・プロパティ読み取り）を lock の外で先行実行し、他スレッドの巻き込みフリーズを根絶
        MMDevice? newDevice = null;
        string newId = "";
        string newName = "";
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            newDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            newId = newDevice?.ID ?? "";
            newName = newDevice?.FriendlyName ?? "";
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"GetDefaultAudioEndpoint failed: {ex.Message}");
            newDevice = null;
        }

        Interlocked.Exchange(ref _lastEndpointVerifyTicks, Environment.TickCount64);

        MMDevice? oldDeviceToDispose = null;
        AudioEndpointVolumeNotificationDelegate? oldHandler = null;
        bool deviceChanged = false;
        bool attachedNew = false;

        // 2. 短時間の参照差し替えのみを lock 内で実行（重いI/OやDisposeはロック外へ逃がす）
        lock (_deviceLock)
        {
            try
            {
                // 強制再アタッチでない場合のみ、既存デバイスの再利用を許可
                if (!forceReattach && _currentDefaultDevice != null && !string.IsNullOrEmpty(newId) && _currentDefaultDevice.ID == newId)
                {
                    try
                    {
                        _ = _currentDefaultDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                        oldDeviceToDispose = newDevice;
                        if (!string.IsNullOrEmpty(newName)) _cachedDefaultDeviceName = newName;
                        return false;
                    }
                    catch
                    {
                        // 既存COMオブジェクトが無効化されていた場合は再アタッチへ
                    }
                }

                oldDeviceToDispose = _currentDefaultDevice;
                oldHandler = _volumeNotificationHandler;
                _currentDefaultDevice = null;
                _volumeNotificationHandler = null;

                deviceChanged = !string.Equals(_lastDefaultDeviceId, newId, StringComparison.OrdinalIgnoreCase);
                _lastDefaultDeviceId = newId;
                _currentDefaultDevice = newDevice;
                _cachedDefaultDeviceName = newName;

                if (_currentDefaultDevice != null)
                {
                    var handler = new AudioEndpointVolumeNotificationDelegate((data) =>
                    {
                        try { MasterVolumeChanged?.Invoke(data.MasterVolume * 100f, data.Muted); } catch { }
                    });
                    _volumeNotificationHandler = handler;
                    _currentDefaultDevice.AudioEndpointVolume.OnVolumeNotification += handler;
                    attachedNew = true;
                }
            }
            catch (Exception ex)
            {
                _currentDefaultDevice = null;
                _volumeNotificationHandler = null;
                _lastDefaultDeviceId = "";
                _cachedDefaultDeviceName = "";
                SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"AttachToDefaultDevice warning: {ex.Message}");
                deviceChanged = false;
            }
        }

        // 3. 古いCOMオブジェクトの解除・破棄はロック外で安全に実行
        if (oldDeviceToDispose != null)
        {
            if (oldHandler != null)
            {
                try { oldDeviceToDispose.AudioEndpointVolume.OnVolumeNotification -= oldHandler; } catch { }
            }
            try { oldDeviceToDispose.Dispose(); } catch { }
        }

        // 4. デバイス切り替え時の保存音量適用もロック外で実行（ファイルI/Oや別MMDevice列挙でロックを塞がない）
        if (attachedNew && deviceChanged && !string.IsNullOrEmpty(newName))
        {
            try
            {
                var svSettings = SanmiToys.Core.Services.SettingsService.Instance.GetModuleSettings<SanmiToys.Modules.SwiftVolume.Models.SwiftVolumeSettings>("SwiftVolume");
                if (svSettings != null)
                {
                    string effKey = GetEffectiveDeviceVolumeKey(newName);
                    float? targetScalar = null;
                    if (svSettings.DeviceMasterVolumes.TryGetValue(effKey, out float savedVol) ||
                        (svSettings.DeviceMasterVolumes.TryGetValue(newName, out savedVol) && savedVol < 0.99f))
                    {
                        targetScalar = Math.Clamp(savedVol, 0f, 1f);
                    }
                    else if (newName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
                    {
                        var (fxId, fxName) = GetFxSoundOutputDevice();
                        var fxVol = GetDeviceVolumeDirect(fxId, fxName);
                        if (fxVol.HasValue && fxVol.Value >= 0f)
                        {
                            targetScalar = Math.Clamp(fxVol.Value / 100f, 0f, 1f);
                        }
                    }

                    if (targetScalar.HasValue)
                    {
                        var currentDev = GetCurrentDeviceSnapshot();
                        if (currentDev != null && string.Equals(currentDev.ID, newId, StringComparison.OrdinalIgnoreCase))
                        {
                            currentDev.AudioEndpointVolume.MasterVolumeLevelScalar = targetScalar.Value;
                        }
                    }
                }
            }
            catch { }
        }

        return deviceChanged;
    }

    private static bool AttachToDefaultInputDevice(bool forceReattach = false)
    {
        MMDevice? newInput = null;
        string newInputId = "";
        try
        {
            newInput = GetDefaultInputDeviceInternal();
            newInputId = newInput?.ID ?? "";
        }
        catch
        {
            newInput = null;
        }

        MMDevice? oldInputToDispose = null;
        AudioEndpointVolumeNotificationDelegate? oldInputHandler = null;
        bool changed = false;

        lock (_deviceLock)
        {
            try
            {
                if (!forceReattach && _currentDefaultInputDevice != null && !string.IsNullOrEmpty(newInputId) && _currentDefaultInputDevice.ID == newInputId)
                {
                    try
                    {
                        _ = _currentDefaultInputDevice.AudioEndpointVolume.Mute;
                        oldInputToDispose = newInput;
                        return false;
                    }
                    catch { }
                }

                oldInputToDispose = _currentDefaultInputDevice;
                oldInputHandler = _inputVolumeNotificationHandler;
                _currentDefaultInputDevice = null;
                _inputVolumeNotificationHandler = null;

                changed = !string.Equals(_lastDefaultInputDeviceId, newInputId, StringComparison.OrdinalIgnoreCase);
                _lastDefaultInputDeviceId = newInputId;
                _currentDefaultInputDevice = newInput;

                if (_currentDefaultInputDevice != null)
                {
                    var handler = new AudioEndpointVolumeNotificationDelegate(data =>
                    {
                        try { InputMuteChanged?.Invoke(data.Muted); } catch { }
                    });
                    _inputVolumeNotificationHandler = handler;
                    _currentDefaultInputDevice.AudioEndpointVolume.OnVolumeNotification += handler;
                }
            }
            catch
            {
                _currentDefaultInputDevice = null;
                _inputVolumeNotificationHandler = null;
                _lastDefaultInputDeviceId = "";
                changed = false;
            }
        }

        if (oldInputToDispose != null)
        {
            if (oldInputHandler != null)
            {
                try { oldInputToDispose.AudioEndpointVolume.OnVolumeNotification -= oldInputHandler; } catch { }
            }
            try { oldInputToDispose.Dispose(); } catch { }
        }

        return changed;
    }

    private static MMDevice? GetCurrentInputDeviceSnapshot()
    {
        lock (_deviceLock)
        {
            return _currentDefaultInputDevice;
        }
    }

    private static MMDevice? GetCurrentDeviceSnapshot()
    {
        lock (_deviceLock)
        {
            return _currentDefaultDevice;
        }
    }

    /// <summary>
    /// 一定間隔以上検証されていない場合、現在のOS既定出力デバイスIDと一致しているか確認し、
    /// ズレていれば自動的に再アタッチします（COM通知取りこぼし時の自己修復）。
    /// </summary>
    private static void EnsureDefaultDeviceFreshIfStale()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastEndpointVerifyTicks);
        if (now - last < ENDPOINT_VERIFY_INTERVAL_MS && GetCurrentDeviceSnapshot() != null)
        {
            return;
        }

        Interlocked.Exchange(ref _lastEndpointVerifyTicks, now);

        string liveId = GetDefaultOutputDeviceId();
        string cachedId;
        bool hasDevice;
        lock (_deviceLock)
        {
            cachedId = _lastDefaultDeviceId;
            hasDevice = _currentDefaultDevice != null;
        }

        if (!hasDevice || (!string.IsNullOrEmpty(liveId) && !string.Equals(liveId, cachedId, StringComparison.OrdinalIgnoreCase)))
        {
            AttachToDefaultDevice(forceReattach: true);
        }
    }

    public static void Reinitialize()
    {
        MMDevice? oldDevice = null;
        AudioEndpointVolumeNotificationDelegate? oldHandler = null;
        MMDevice? oldInputDevice = null;
        AudioEndpointVolumeNotificationDelegate? oldInputHandler = null;
        MMDeviceEnumerator? oldEnumerator = null;

        lock (_deviceLock)
        {
            oldDevice = _currentDefaultDevice;
            oldHandler = _volumeNotificationHandler;
            _currentDefaultDevice = null;
            _volumeNotificationHandler = null;
            _lastDefaultDeviceId = "";
            _cachedDefaultDeviceName = "";

            oldInputDevice = _currentDefaultInputDevice;
            oldInputHandler = _inputVolumeNotificationHandler;
            _currentDefaultInputDevice = null;
            _inputVolumeNotificationHandler = null;
            _lastDefaultInputDeviceId = "";

            oldEnumerator = _notificationEnumerator;
            _notificationEnumerator = null;
        }

        if (oldDevice != null)
        {
            if (oldHandler != null)
            {
                try { oldDevice.AudioEndpointVolume.OnVolumeNotification -= oldHandler; } catch { }
            }
            try { oldDevice.Dispose(); } catch { }
        }

        if (oldInputDevice != null)
        {
            if (oldInputHandler != null)
            {
                try { oldInputDevice.AudioEndpointVolume.OnVolumeNotification -= oldInputHandler; } catch { }
            }
            try { oldInputDevice.Dispose(); } catch { }
        }

        if (oldEnumerator != null)
        {
            try { oldEnumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
            try { oldEnumerator.Dispose(); } catch { }
        }

        MMDeviceEnumerator? newEnumerator = null;
        try
        {
            newEnumerator = new MMDeviceEnumerator();
            newEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"Reinitialize enumerator failed: {ex.Message}");
            try { newEnumerator?.Dispose(); } catch { }
            newEnumerator = null;
        }

        lock (_deviceLock)
        {
            _notificationEnumerator = newEnumerator;
        }

        AttachToDefaultDevice(forceReattach: true);
        AttachToDefaultInputDevice(forceReattach: true);
        try { DefaultDeviceChanged?.Invoke(); } catch { }
    }

    public static void RefreshNotificationBinding()
    {
        Reinitialize();
    }

    public static string GetDefaultDeviceName()
    {
        string cached = _cachedDefaultDeviceName;
        if (!string.IsNullOrEmpty(cached)) return cached;

        lock (_deviceLock)
        {
            try
            {
                string name = _currentDefaultDevice?.FriendlyName ?? "";
                if (!string.IsNullOrEmpty(name)) _cachedDefaultDeviceName = name;
                return name;
            }
            catch
            {
                return "";
            }
        }
    }

    public static MMDevice? GetDefaultOutputDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }

    public static string GetDefaultOutputDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return dev?.ID ?? "";
        }
        catch
        {
            return "";
        }
    }

    public static string GetDefaultInputDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            return dev?.ID ?? "";
        }
        catch
        {
            return "";
        }
    }

    internal static bool IsVolumeApplied(float actualScalar, float expectedScalar, float tolerance = 0.025f)
    {
        return Math.Abs(actualScalar - expectedScalar) <= tolerance;
    }

    public static float GetMasterVolume()
    {
        EnsureDefaultDeviceFreshIfStale();

        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                var dev = GetCurrentDeviceSnapshot();
                if (dev == null)
                {
                    AttachToDefaultDevice(forceReattach: retry > 0);
                    dev = GetCurrentDeviceSnapshot();
                }
                if (dev != null)
                {
                    return dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                }
            }
            catch
            {
                AttachToDefaultDevice(forceReattach: true);
            }
        }

        // 最終フォールバック: フレッシュな既定デバイスから直接取得
        try
        {
            using var fresh = GetDefaultOutputDevice();
            if (fresh != null)
            {
                return fresh.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
            }
        }
        catch { }

        return 0f;
    }

    public static bool GetIsMuted()
    {
        EnsureDefaultDeviceFreshIfStale();

        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                var dev = GetCurrentDeviceSnapshot();
                if (dev == null)
                {
                    AttachToDefaultDevice(forceReattach: retry > 0);
                    dev = GetCurrentDeviceSnapshot();
                }
                if (dev != null)
                {
                    return dev.AudioEndpointVolume.Mute;
                }
            }
            catch
            {
                AttachToDefaultDevice(forceReattach: true);
            }
        }

        try
        {
            using var fresh = GetDefaultOutputDevice();
            if (fresh != null)
            {
                return fresh.AudioEndpointVolume.Mute;
            }
        }
        catch { }

        return false;
    }

    public static float StepVolume(float deltaPercent)
    {
        EnsureDefaultDeviceFreshIfStale();

        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                var dev = GetCurrentDeviceSnapshot();
                if (dev == null)
                {
                    AttachToDefaultDevice(forceReattach: true);
                    dev = GetCurrentDeviceSnapshot();
                }

                if (dev != null)
                {
                    float current = dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                    float next = Math.Clamp(current + deltaPercent, 0f, 100f);
                    float nextScalar = next / 100f;
                    dev.AudioEndpointVolume.MasterVolumeLevelScalar = nextScalar;

                    if (next > 0 && dev.AudioEndpointVolume.Mute)
                    {
                        dev.AudioEndpointVolume.Mute = false;
                    }

                    // 古い/無効なCOMプロキシへのサイレント書き込み失敗を検知し、必要なら強制再アタッチしてリトライ
                    float verified = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
                    if (!IsVolumeApplied(verified, nextScalar) && retry == 0)
                    {
                        AttachToDefaultDevice(forceReattach: true);
                        continue;
                    }

                    return verified * 100f;
                }
            }
            catch
            {
                AttachToDefaultDevice(forceReattach: true);
            }
        }

        // 最終フォールバック: フレッシュな既定デバイスへ直接適用
        try
        {
            using var fresh = GetDefaultOutputDevice();
            if (fresh != null)
            {
                float current = fresh.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                float next = Math.Clamp(current + deltaPercent, 0f, 100f);
                fresh.AudioEndpointVolume.MasterVolumeLevelScalar = next / 100f;
                if (next > 0 && fresh.AudioEndpointVolume.Mute)
                {
                    fresh.AudioEndpointVolume.Mute = false;
                }
                return next;
            }
        }
        catch { }

        return 0f;
    }

    public static void SetMasterVolume(float volumePercent)
    {
        EnsureDefaultDeviceFreshIfStale();
        float next = Math.Clamp(volumePercent, 0f, 100f);
        float nextScalar = next / 100f;

        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                var dev = GetCurrentDeviceSnapshot();
                if (dev == null)
                {
                    AttachToDefaultDevice(forceReattach: true);
                    dev = GetCurrentDeviceSnapshot();
                }

                if (dev != null)
                {
                    float current = dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                    if (Math.Abs(current - next) > 0.1f)
                    {
                        dev.AudioEndpointVolume.MasterVolumeLevelScalar = nextScalar;
                    }
                    if (next > 0 && dev.AudioEndpointVolume.Mute)
                    {
                        dev.AudioEndpointVolume.Mute = false;
                    }

                    // 反映確認（古いCOMプロキシに書いてしまった場合は強制再アタッチしてリトライ）
                    float verified = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
                    if (!IsVolumeApplied(verified, nextScalar) && retry == 0)
                    {
                        AttachToDefaultDevice(forceReattach: true);
                        continue;
                    }
                    return;
                }
            }
            catch
            {
                AttachToDefaultDevice(forceReattach: true);
            }
        }

        // 最終フォールバック: フレッシュな既定デバイスへ直接適用
        try
        {
            using var fresh = GetDefaultOutputDevice();
            if (fresh != null)
            {
                fresh.AudioEndpointVolume.MasterVolumeLevelScalar = nextScalar;
                if (next > 0 && fresh.AudioEndpointVolume.Mute)
                {
                    fresh.AudioEndpointVolume.Mute = false;
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// 現在のマスター音量を指定ミリ秒かけてスムーズにフェードアウト（0%へ減衰）します。
    /// </summary>
    public static async Task FadeOutMasterVolumeAsync(int durationMs = 80, CancellationToken ct = default)
    {
        try
        {
            float startVol = GetMasterVolume();
            if (startVol <= 0.5f)
            {
                SetMasterVolume(0f);
                return;
            }

            int steps = Math.Max(4, durationMs / 10);
            int stepDelay = durationMs / steps;
            for (int i = 1; i <= steps; i++)
            {
                if (ct.IsCancellationRequested) break;
                float t = (float)i / steps;
                float currentVol = startVol * (1f - t * t);
                SetMasterVolume(Math.Max(0f, currentVol));
                await Task.Delay(stepDelay, ct).ConfigureAwait(false);
            }
            SetMasterVolume(0f);
        }
        catch { }
    }

    /// <summary>
    /// マスター音量を目標値へ指定ミリ秒かけてスムーズにフェードイン（復元）します。
    /// </summary>
    public static async Task FadeInMasterVolumeAsync(float targetVolume, int durationMs = 120, Action<float>? onStep = null, CancellationToken ct = default)
    {
        try
        {
            if (targetVolume <= 0.5f)
            {
                SetMasterVolume(0f);
                onStep?.Invoke(0f);
                return;
            }

            float startVol = GetMasterVolume();
            int steps = Math.Max(6, durationMs / 10);
            int stepDelay = durationMs / steps;
            for (int i = 1; i <= steps; i++)
            {
                if (ct.IsCancellationRequested) break;
                float t = (float)i / steps;
                float easeOut = 1f - (1f - t) * (1f - t);
                float currentVol = startVol + (targetVolume - startVol) * easeOut;
                SetMasterVolume(Math.Clamp(currentVol, 0f, 100f));
                onStep?.Invoke(currentVol);
                await Task.Delay(stepDelay, ct).ConfigureAwait(false);
            }
            SetMasterVolume(targetVolume);
            onStep?.Invoke(targetVolume);
        }
        catch { }
    }

    public static (float Volume, bool IsMuted) ToggleMute()
    {
        EnsureDefaultDeviceFreshIfStale();

        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                var dev = GetCurrentDeviceSnapshot();
                if (dev == null)
                {
                    AttachToDefaultDevice(forceReattach: true);
                    dev = GetCurrentDeviceSnapshot();
                }

                if (dev != null)
                {
                    bool oldMuted = dev.AudioEndpointVolume.Mute;
                    bool newMuted = !oldMuted;
                    dev.AudioEndpointVolume.Mute = newMuted;
                    bool verifyMuted = dev.AudioEndpointVolume.Mute;
                    if (verifyMuted != newMuted && retry == 0)
                    {
                        AttachToDefaultDevice(forceReattach: true);
                        continue;
                    }
                    float vol = dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                    return (vol, verifyMuted);
                }
            }
            catch
            {
                AttachToDefaultDevice(forceReattach: true);
            }
        }

        try
        {
            using var fresh = GetDefaultOutputDevice();
            if (fresh != null)
            {
                bool newMuted = !fresh.AudioEndpointVolume.Mute;
                fresh.AudioEndpointVolume.Mute = newMuted;
                return (fresh.AudioEndpointVolume.MasterVolumeLevelScalar * 100f, fresh.AudioEndpointVolume.Mute);
            }
        }
        catch { }

        return (GetMasterVolume(), GetIsMuted());
    }

    public static bool ToggleInputMute()
    {
        try
        {
            using var dev = GetDefaultInputDeviceInternal();
            if (dev != null)
            {
                bool newMuted = !dev.AudioEndpointVolume.Mute;
                dev.AudioEndpointVolume.Mute = newMuted;
                return newMuted;
            }
        }
        catch { }
        return false;
    }

    public static bool ToggleAllInputMute()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            var devList = new List<MMDevice>();
            foreach (var d in devices)
            {
                devList.Add(d);
            }

            try
            {
                bool anyMuted = false;
                foreach (var d in devList)
                {
                    try
                    {
                        if (d.AudioEndpointVolume.Mute)
                        {
                            anyMuted = true;
                            break;
                        }
                    }
                    catch { }
                }

                bool newMuteState = !anyMuted;
                foreach (var d in devList)
                {
                    try
                    {
                        d.AudioEndpointVolume.Mute = newMuteState;
                    }
                    catch { }
                }
                return newMuteState;
            }
            finally
            {
                foreach (var d in devList)
                {
                    try { d.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"ToggleAllInputMute error: {ex.Message}");
            return ToggleInputMute();
        }
    }

    public static float GetInputVolume()
    {
        try
        {
            using var dev = GetDefaultInputDeviceInternal();
            if (dev != null)
            {
                return dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
            }
        }
        catch { }
        return 50f;
    }

    public static bool GetIsInputMuted()
    {
        // キャッシュ済み入力エンドポイントから直接参照し、毎秒の MMDeviceEnumerator COM 生成・破棄を排除
        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                var dev = GetCurrentInputDeviceSnapshot();
                if (dev == null)
                {
                    AttachToDefaultInputDevice(forceReattach: retry > 0);
                    dev = GetCurrentInputDeviceSnapshot();
                }
                if (dev != null)
                {
                    return dev.AudioEndpointVolume.Mute;
                }
            }
            catch
            {
                AttachToDefaultInputDevice(forceReattach: true);
            }
        }

        try
        {
            using var dev = GetDefaultInputDeviceInternal();
            if (dev != null)
            {
                return dev.AudioEndpointVolume.Mute;
            }
        }
        catch { }
        return false;
    }

    public static void SetInputVolume(float volumePercent, string? deviceId = null)
    {
        try
        {
            float next = Math.Clamp(volumePercent, 0f, 100f);
            MMDevice? dev = null;
            if (!string.IsNullOrEmpty(deviceId))
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    dev = enumerator.GetDevice(deviceId);
                }
                catch { }
            }
            dev ??= GetDefaultInputDeviceInternal();

            if (dev != null)
            {
                using (dev)
                {
                    float cur = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
                    if (Math.Abs(cur - (next / 100f)) > 0.005f)
                    {
                        dev.AudioEndpointVolume.MasterVolumeLevelScalar = next / 100f;
                    }
                    if (next > 0 && dev.AudioEndpointVolume.Mute)
                    {
                        dev.AudioEndpointVolume.Mute = false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"SetInputVolume error: {ex.Message}");
        }
    }

    private static MMDevice? GetDefaultInputDeviceInternal()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            }
            catch
            {
                return null;
            }
        }
    }

    public static List<AudioDeviceInfo> GetOutputDevices()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            string defaultId = _currentDefaultDevice?.ID ?? "";
            if (string.IsNullOrEmpty(defaultId))
            {
                using var def = GetDefaultOutputDevice();
                defaultId = def?.ID ?? "";
            }

            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in devices)
            {
                try
                {
                    list.Add(new AudioDeviceInfo
                    {
                        Id = dev.ID,
                        Name = dev.FriendlyName,
                        Volume = dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f,
                        IsMuted = dev.AudioEndpointVolume.Mute,
                        IsDefault = dev.ID == defaultId
                    });
                }
                finally
                {
                    dev.Dispose();
                }
            }
        }
        catch { }
        return list;
    }

    public static string GetEffectiveDeviceVolumeKey(string devName)
    {
        if (string.IsNullOrEmpty(devName)) return devName;

        if (devName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
        {
            var (_, fxName) = GetFxSoundOutputDevice();
            if (!string.IsNullOrEmpty(fxName))
            {
                return $"{devName} [{fxName}]";
            }
        }
        return devName;
    }

    public static (string? id, string? name) GetFxSoundOutputDevice()
    {
        try
        {
            string settingsPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FxSound", "FxSound.settings");
            if (System.IO.File.Exists(settingsPath))
            {
                using var fs = new System.IO.FileStream(settingsPath, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
                using var reader = new System.IO.StreamReader(fs);
                string xml = reader.ReadToEnd();

                string? devId = null;
                string? devName = null;

                var idMatch = System.Text.RegularExpressions.Regex.Match(xml, @"<VALUE\s+name=""output_device_id""\s+val=""([^""]+)""");
                if (idMatch.Success && !string.IsNullOrWhiteSpace(idMatch.Groups[1].Value))
                {
                    devId = idMatch.Groups[1].Value.Trim();
                }

                var nameMatch = System.Text.RegularExpressions.Regex.Match(xml, @"<VALUE\s+name=""output_device_name""\s+val=""([^""]+)""");
                if (nameMatch.Success && !string.IsNullOrWhiteSpace(nameMatch.Groups[1].Value))
                {
                    devName = System.Net.WebUtility.HtmlDecode(nameMatch.Groups[1].Value.Trim());
                }

                return (devId, devName);
            }
        }
        catch { }
        return (null, null);
    }

    public static void PreApplyDeviceVolume(string deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            if (dev != null)
            {
                var svSettings = SanmiToys.Core.Services.SettingsService.Instance.GetModuleSettings<SanmiToys.Modules.SwiftVolume.Models.SwiftVolumeSettings>("SwiftVolume");
                if (svSettings != null)
                {
                    string devName = dev.FriendlyName;
                    string effKey = GetEffectiveDeviceVolumeKey(devName);
                    if (svSettings.DeviceMasterVolumes.TryGetValue(effKey, out float savedVol) ||
                        (svSettings.DeviceMasterVolumes.TryGetValue(devName, out savedVol) && savedVol < 0.99f))
                    {
                        dev.AudioEndpointVolume.MasterVolumeLevelScalar = savedVol;
                    }
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// 指定したデバイス（IDまたは名前）の現在のハードウェア実音量（0〜100%）を直接・高速・安全に取得する。
    /// 取得できない場合は null を返す。
    /// </summary>
    public static float? GetDeviceVolumeDirect(string? deviceId, string? deviceName = null)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            // 1. ID指定による直接取得（最も高速・確実）
            if (!string.IsNullOrEmpty(deviceId))
            {
                try
                {
                    using var dev = enumerator.GetDevice(deviceId);
                    if (dev != null)
                    {
                        return dev.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                    }
                }
                catch { }
            }

            // 2. 名前照合による検索取得
            if (!string.IsNullOrEmpty(deviceName))
            {
                try
                {
                    var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                    foreach (var d in devices)
                    {
                        try
                        {
                            string fn = d.FriendlyName;
                            if (fn.Equals(deviceName, StringComparison.OrdinalIgnoreCase) ||
                                fn.Contains(deviceName, StringComparison.OrdinalIgnoreCase) ||
                                deviceName.Contains(fn, StringComparison.OrdinalIgnoreCase))
                            {
                                return d.AudioEndpointVolume.MasterVolumeLevelScalar * 100f;
                            }
                        }
                        catch { }
                        finally
                        {
                            try { d.Dispose(); } catch { }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return null;
    }
}
