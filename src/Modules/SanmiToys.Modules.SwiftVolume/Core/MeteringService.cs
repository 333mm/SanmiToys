using System;
using System.Collections.Concurrent;
using NAudio.CoreAudioApi;

namespace SanmiToys.Modules.SwiftVolume.Core;

public class MeteringService : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly ConcurrentDictionary<string, MMDevice> _cachedDevices = new();
    private readonly object _defaultEndpointLock = new();
    private MMDevice? _cachedDefaultOutput;
    private MMDevice? _cachedDefaultInputMultimedia;
    private MMDevice? _cachedDefaultInputComm;

    private MMDevice? GetCachedDevice(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return null;
        if (_cachedDevices.TryGetValue(deviceId, out var dev) && dev != null)
        {
            return dev;
        }

        try
        {
            var newDev = _enumerator.GetDevice(deviceId);
            if (newDev != null)
            {
                _cachedDevices[deviceId] = newDev;
                return newDev;
            }
        }
        catch { }

        return null;
    }

    public float GetPeakLevel(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return 0f;
        try
        {
            var dev = GetCachedDevice(deviceId);
            if (dev?.AudioMeterInformation == null) return 0f;
            return dev.AudioMeterInformation.MasterPeakValue;
        }
        catch
        {
            // COM エラー（デバイス切り替え・無効化）時は古いキャッシュを破棄して次回再取得
            if (_cachedDevices.TryRemove(deviceId, out var stale) && stale != null)
            {
                try { stale.Dispose(); } catch { }
            }
            return 0f;
        }
    }

    private void InvalidateDefaultEndpointsCore()
    {
        try { _cachedDefaultOutput?.Dispose(); } catch { }
        try { _cachedDefaultInputMultimedia?.Dispose(); } catch { }
        try { _cachedDefaultInputComm?.Dispose(); } catch { }
        _cachedDefaultOutput = null;
        _cachedDefaultInputMultimedia = null;
        _cachedDefaultInputComm = null;
    }

    public float GetDefaultOutputPeakLevel()
    {
        lock (_defaultEndpointLock)
        {
            try
            {
                _cachedDefaultOutput ??= _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                return _cachedDefaultOutput?.AudioMeterInformation?.MasterPeakValue ?? 0f;
            }
            catch
            {
                try { _cachedDefaultOutput?.Dispose(); } catch { }
                _cachedDefaultOutput = null;
                return 0f;
            }
        }
    }

    public float GetDefaultInputPeakLevel()
    {
        lock (_defaultEndpointLock)
        {
            try
            {
                _cachedDefaultInputMultimedia ??= _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                float peak = _cachedDefaultInputMultimedia?.AudioMeterInformation?.MasterPeakValue ?? 0f;
                if (peak > 0.001f) return peak;
            }
            catch
            {
                try { _cachedDefaultInputMultimedia?.Dispose(); } catch { }
                _cachedDefaultInputMultimedia = null;
            }

            try
            {
                _cachedDefaultInputComm ??= _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                return _cachedDefaultInputComm?.AudioMeterInformation?.MasterPeakValue ?? 0f;
            }
            catch
            {
                try { _cachedDefaultInputComm?.Dispose(); } catch { }
                _cachedDefaultInputComm = null;
                return 0f;
            }
        }
    }

    public void InvalidateCache()
    {
        lock (_defaultEndpointLock)
        {
            InvalidateDefaultEndpointsCore();
        }

        foreach (var dev in _cachedDevices.Values)
        {
            try { dev?.Dispose(); } catch { }
        }
        _cachedDevices.Clear();
    }

    public void Dispose()
    {
        InvalidateCache();
        _enumerator.Dispose();
    }
}
