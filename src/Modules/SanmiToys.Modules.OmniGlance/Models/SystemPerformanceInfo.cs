using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SanmiToys.Modules.OmniGlance.Models;

/// <summary>
/// 温度センサーの取得元種別を表します。
/// </summary>
public enum TemperatureSensorSource
{
    Estimated,
    Acpi,
    Hardware
}

public class SystemPerformanceInfo : INotifyPropertyChanged
{
    private double _cpuUsage;
    private double _ramUsage;
    private double _usedMemoryGb;
    private double _totalMemoryGb;

    public double CpuUsage
    {
        get => _cpuUsage;
        set
        {
            if (Math.Abs(_cpuUsage - value) > 0.01)
            {
                _cpuUsage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CpuText));
            }
        }
    }

    public double RamUsage
    {
        get => _ramUsage;
        set
        {
            if (Math.Abs(_ramUsage - value) > 0.01)
            {
                _ramUsage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RamText));
                OnPropertyChanged(nameof(MemoryDetailText));
            }
        }
    }

    public double UsedMemoryGb
    {
        get => _usedMemoryGb;
        set
        {
            if (Math.Abs(_usedMemoryGb - value) > 0.01)
            {
                _usedMemoryGb = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MemoryDetailText));
            }
        }
    }

    public double TotalMemoryGb
    {
        get => _totalMemoryGb;
        set
        {
            if (Math.Abs(_totalMemoryGb - value) > 0.01)
            {
                _totalMemoryGb = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(MemoryDetailText));
            }
        }
    }

    private double _gpuUsage;
    private double _powerUsageWatts;
    private bool _isEstimatedPower = true;
    private string _powerSourceText = "AC";

    public double GpuUsage
    {
        get => _gpuUsage;
        set
        {
            if (Math.Abs(_gpuUsage - value) > 0.01)
            {
                _gpuUsage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GpuText));
            }
        }
    }

    public double PowerUsageWatts
    {
        get => _powerUsageWatts;
        set
        {
            if (Math.Abs(_powerUsageWatts - value) > 0.05)
            {
                _powerUsageWatts = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PowerText));
            }
        }
    }

    public bool IsEstimatedPower
    {
        get => _isEstimatedPower;
        set
        {
            if (_isEstimatedPower != value)
            {
                _isEstimatedPower = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PowerText));
            }
        }
    }

    public string PowerSourceText
    {
        get => _powerSourceText;
        set
        {
            if (_powerSourceText != value)
            {
                _powerSourceText = value;
                OnPropertyChanged();
            }
        }
    }

    private double _cpuTemperature = 40.0;
    private double _gpuTemperature = 40.0;
    private TemperatureSensorSource _cpuTempSource = TemperatureSensorSource.Estimated;
    private TemperatureSensorSource _gpuTempSource = TemperatureSensorSource.Estimated;

    public TemperatureSensorSource CpuTempSource
    {
        get => _cpuTempSource;
        set
        {
            if (_cpuTempSource != value)
            {
                _cpuTempSource = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCpuTempEstimated));
            }
        }
    }

    public TemperatureSensorSource GpuTempSource
    {
        get => _gpuTempSource;
        set
        {
            if (_gpuTempSource != value)
            {
                _gpuTempSource = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsGpuTempEstimated));
            }
        }
    }

    public bool IsCpuTempEstimated => _cpuTempSource == TemperatureSensorSource.Estimated;
    public bool IsGpuTempEstimated => _gpuTempSource == TemperatureSensorSource.Estimated;

    public double CpuTemperature
    {
        get => _cpuTemperature;
        set
        {
            if (Math.Abs(_cpuTemperature - value) > 0.4)
            {
                _cpuTemperature = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CpuTempText));
            }
        }
    }

    public double GpuTemperature
    {
        get => _gpuTemperature;
        set
        {
            if (Math.Abs(_gpuTemperature - value) > 0.4)
            {
                _gpuTemperature = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GpuTempText));
            }
        }
    }

    public string CpuText => $"{Math.Round(CpuUsage)}%";
    public string GpuText => $"{Math.Round(GpuUsage)}%";
    public string RamText => $"{Math.Round(RamUsage)}%";
    public string PowerText => $"{Math.Round(PowerUsageWatts)}W";
    public string CpuTempText => $"{Math.Round(CpuTemperature)}°C";
    public string GpuTempText => $"{Math.Round(GpuTemperature)}°C";
    public string MemoryDetailText => $"{UsedMemoryGb:F1} / {TotalMemoryGb:F1} GB";

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
