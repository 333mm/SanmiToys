using System;
using System.Collections.Generic;
using LibreHardwareMonitor.Hardware;
using SanmiToys.Core.Services;

namespace SanmiToys.Modules.OmniGlance.Services;

/// <summary>
/// LibreHardwareMonitorLib を用いて CPU / GPU / バッテリーのハードウェア実測センサー値（温度・使用率・消費電力）を取得するリーダー。
/// 起動負荷と常駐 CPU コストを抑えるため必要なハードウェア種別のみを選択更新し、例外時は安全にフォールバックします。
/// </summary>
internal sealed class HardwareSensorReader : IDisposable
{
    public readonly record struct HardwareSensorSnapshot(
        double? CpuTemperature,
        double? GpuTemperature,
        double? GpuUsage,
        double? PlatformPowerWatts,
        double? CpuPowerWatts,
        double? GpuPowerWatts,
        double? BatteryDischargeWatts);

    private sealed class SelectiveUpdateVisitor : IVisitor
    {
        public bool UpdateCpu { get; set; }
        public bool UpdateGpu { get; set; }
        public bool UpdateBattery { get; set; }

        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            bool shouldUpdate = hardware.HardwareType switch
            {
                HardwareType.Cpu => UpdateCpu,
                HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => UpdateGpu,
                HardwareType.Battery => UpdateBattery,
                _ => false
            };

            if (!shouldUpdate) return;

            try
            {
                hardware.Update();
                foreach (var sub in hardware.SubHardware)
                {
                    sub.Update();
                }
            }
            catch
            {
                // ドライバ競合・スリープ復帰直後などの一時エラーは無視
            }
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }

    private readonly object _lock = new();
    private readonly SelectiveUpdateVisitor _visitor = new();
    private readonly List<(string Name, float Value)> _cpuTempsBuf = new(32);
    private readonly List<(string Name, float Value)> _cpuPowersBuf = new(8);
    private readonly List<(string Name, float Value)> _gpuTempsBuf = new(8);
    private readonly List<(string Name, float Value)> _gpuPowersBuf = new(8);
    private Computer? _computer;
    private bool _initAttempted;
    private bool _disposed;
    private bool _hasSystemBattery;

    public bool IsInitialized
    {
        get
        {
            lock (_lock) return _computer != null;
        }
    }

    /// <summary>
    /// LibreHardwareMonitor が Intel/AMD CPU の MSR レジスタ（温度・電力）を読み取るために使用する
    /// 署名済みカーネルドライバ PawnIO がシステムにインストールされているかを返します。
    /// </summary>
    internal static bool IsPawnIoInstalled()
    {
        try
        {
            return LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled;
        }
        catch
        {
            return false;
        }
    }

    public void EnsureInitialized()
    {
        lock (_lock)
        {
            if (_disposed || _initAttempted) return;
            _initAttempted = true;

            try
            {
                bool isAdmin = SanmiToys.Core.Helpers.ElevationHelper.IsRunningAsAdministrator;
                bool pawnIoInstalled = IsPawnIoInstalled();
                string pawnIoVer = string.Empty;
                try
                {
                    pawnIoVer = LibreHardwareMonitor.PawnIo.PawnIo.Version?.ToString() ?? "n/a";
                }
                catch { }

                // バッテリー非搭載デスクトップ PC では ACPI バッテリー監視を無効化し不要なポーリングを削減
                bool hasBattery = true;
                try
                {
                    var status = System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus;
                    hasBattery = !status.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery);
                }
                catch { }
                _hasSystemBattery = hasBattery;

                var computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsBatteryEnabled = hasBattery,
                    IsMotherboardEnabled = false,
                    IsMemoryEnabled = false,
                    IsStorageEnabled = false,
                    IsNetworkEnabled = false,
                    IsControllerEnabled = false,
                    IsPsuEnabled = false
                };
                computer.Open();
                _computer = computer;

                var hwList = new List<string>();
                foreach (var hw in computer.Hardware)
                {
                    hwList.Add($"{hw.HardwareType}:{hw.Name}");
                }

                AppLogger.Info(
                    "OmniGlance",
                    $"HardwareSensorReader initialized. IsAdmin={isAdmin}, PawnIO={pawnIoInstalled} (v{pawnIoVer}), Hardware=[{string.Join(", ", hwList)}]");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("OmniGlance", $"HardwareSensorReader init failed (falling back): {ex.Message}");
                _computer = null;
            }
        }
    }

    public HardwareSensorSnapshot Sample(bool readCpu, bool readGpu, bool readBatteryPower = false)
    {
        if (!readCpu && !readGpu && !readBatteryPower)
        {
            return default;
        }

        lock (_lock)
        {
            if (_disposed || _computer == null) return default;

            try
            {
                bool sampleBattery = readBatteryPower && _hasSystemBattery;
                _visitor.UpdateCpu = readCpu;
                _visitor.UpdateGpu = readGpu;
                _visitor.UpdateBattery = sampleBattery;
                _computer.Accept(_visitor);

                _cpuTempsBuf.Clear();
                _cpuPowersBuf.Clear();
                _gpuTempsBuf.Clear();
                _gpuPowersBuf.Clear();
                double? bestGpuLoad = null;
                double? batteryDischargeW = null;

                foreach (var hw in _computer.Hardware)
                {
                    if (hw.HardwareType == HardwareType.Cpu && readCpu)
                    {
                        CollectCpuSensors(hw, _cpuTempsBuf, _cpuPowersBuf);
                        foreach (var sub in hw.SubHardware)
                        {
                            CollectCpuSensors(sub, _cpuTempsBuf, _cpuPowersBuf);
                        }
                    }
                    else if ((hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel) && readGpu)
                    {
                        CollectGpuSensors(hw, _gpuTempsBuf, _gpuPowersBuf, ref bestGpuLoad);
                        foreach (var sub in hw.SubHardware)
                        {
                            CollectGpuSensors(sub, _gpuTempsBuf, _gpuPowersBuf, ref bestGpuLoad);
                        }
                    }
                    else if (hw.HardwareType == HardwareType.Battery && sampleBattery)
                    {
                        CollectBatteryPower(hw, ref batteryDischargeW);
                    }
                }

                double? cpuTemp = readCpu ? SelectBestCpuTemperature(_cpuTempsBuf) : null;
                double? gpuTemp = readGpu ? SelectBestGpuTemperature(_gpuTempsBuf) : null;
                var (platformPower, cpuPower) = readCpu
                    ? SelectBestCpuPowerWatts(_cpuPowersBuf)
                    : (null, null);
                double? gpuPower = readGpu ? SelectBestGpuPowerWatts(_gpuPowersBuf) : null;

                return new HardwareSensorSnapshot(
                    cpuTemp,
                    gpuTemp,
                    bestGpuLoad,
                    platformPower,
                    cpuPower,
                    gpuPower,
                    batteryDischargeW);
            }
            catch
            {
                return default;
            }
        }
    }

    private static void CollectCpuSensors(IHardware hw, List<(string Name, float Value)> temps, List<(string Name, float Value)> powers)
    {
        foreach (var sensor in hw.Sensors)
        {
            if (!sensor.Value.HasValue) continue;
            float val = sensor.Value.Value;
            if (float.IsNaN(val) || float.IsInfinity(val)) continue;

            string name = sensor.Name ?? string.Empty;
            if (sensor.SensorType == SensorType.Temperature && val >= 10f && val <= 125f)
            {
                temps.Add((name, val));
            }
            else if (sensor.SensorType == SensorType.Power && val > 0.2f && val < 900f)
            {
                powers.Add((name, val));
            }
        }
    }

    private static void CollectGpuSensors(IHardware hw, List<(string Name, float Value)> temps, List<(string Name, float Value)> powers, ref double? bestGpuLoad)
    {
        foreach (var sensor in hw.Sensors)
        {
            if (!sensor.Value.HasValue) continue;
            float val = sensor.Value.Value;
            if (float.IsNaN(val) || float.IsInfinity(val)) continue;

            string name = sensor.Name ?? string.Empty;
            if (sensor.SensorType == SensorType.Temperature && val >= 10f && val <= 125f)
            {
                temps.Add((name, val));
            }
            else if (sensor.SensorType == SensorType.Load && name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase))
            {
                double clamped = Math.Clamp(val, 0.0, 100.0);
                if (!bestGpuLoad.HasValue || clamped > bestGpuLoad.Value)
                {
                    bestGpuLoad = clamped;
                }
            }
            else if (sensor.SensorType == SensorType.Power && val > 0.2f && val < 1000f)
            {
                powers.Add((name, val));
            }
        }
    }

    private static void CollectBatteryPower(IHardware hw, ref double? batteryDischargeW)
    {
        foreach (var sensor in hw.Sensors)
        {
            if (sensor.SensorType != SensorType.Power || !sensor.Value.HasValue) continue;
            float val = sensor.Value.Value;
            if (float.IsNaN(val) || float.IsInfinity(val) || val <= 0.5f || val >= 400f) continue;

            string name = sensor.Name ?? string.Empty;
            if (name.Contains("Discharge", StringComparison.OrdinalIgnoreCase))
            {
                batteryDischargeW = Math.Round(val, 1);
            }
        }
    }

    /// <summary>
    /// 複数ある CPU 温度センサーから最も代表的な実測温度（Intel: CPU Package / AMD: Tctl/Tdie 等）を優先順位付きで選択します。
    /// </summary>
    internal static double? SelectBestCpuTemperature(IEnumerable<(string Name, float Value)> sensors)
    {
        double? packageTemp = null;
        double? tctlTdieTemp = null;
        double? coreAvgTemp = null;
        double? ccdTemp = null;
        double? coreMaxTemp = null;
        double? fallbackTemp = null;

        foreach (var (rawName, val) in sensors)
        {
            if (float.IsNaN(val) || float.IsInfinity(val) || val < 10f || val > 125f) continue;
            string name = rawName ?? string.Empty;

            if (name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase))
            {
                packageTemp = val;
            }
            else if (name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("Tdie", StringComparison.OrdinalIgnoreCase))
            {
                tctlTdieTemp = val;
            }
            else if (name.Contains("Core Average", StringComparison.OrdinalIgnoreCase))
            {
                coreAvgTemp = val;
            }
            else if (name.Contains("CCD1", StringComparison.OrdinalIgnoreCase) && name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
            {
                ccdTemp = val;
            }
            else if (name.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
            {
                coreMaxTemp = val;
            }
            else if (!name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase))
            {
                if (!fallbackTemp.HasValue || val > fallbackTemp.Value)
                {
                    fallbackTemp = val;
                }
            }
        }

        double? chosen = packageTemp ?? tctlTdieTemp ?? coreAvgTemp ?? ccdTemp ?? coreMaxTemp ?? fallbackTemp;
        return chosen.HasValue ? Math.Round(chosen.Value, 1) : null;
    }

    /// <summary>
    /// 複数ある GPU 温度センサーから GPU Core を最優先に選択します（dGPU 優先、Hot Spot は補助）。
    /// </summary>
    internal static double? SelectBestGpuTemperature(IEnumerable<(string Name, float Value)> sensors)
    {
        double? gpuCore = null;
        double? gpuPackage = null;
        double? gpuHotSpot = null;
        double? fallback = null;

        foreach (var (rawName, val) in sensors)
        {
            if (float.IsNaN(val) || float.IsInfinity(val) || val < 10f || val > 125f) continue;
            string name = rawName ?? string.Empty;

            if (name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
            {
                if (!gpuCore.HasValue || val > gpuCore.Value) gpuCore = val;
            }
            else if (name.Contains("GPU Package", StringComparison.OrdinalIgnoreCase)
                     || name.Contains("GPU VR", StringComparison.OrdinalIgnoreCase))
            {
                if (!gpuPackage.HasValue || val > gpuPackage.Value) gpuPackage = val;
            }
            else if (name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase))
            {
                if (!gpuHotSpot.HasValue || val > gpuHotSpot.Value) gpuHotSpot = val;
            }
            else if (!fallback.HasValue || val > fallback.Value)
            {
                fallback = val;
            }
        }

        double? chosen = gpuCore ?? gpuPackage ?? fallback ?? gpuHotSpot;
        return chosen.HasValue ? Math.Round(chosen.Value, 1) : null;
    }

    /// <summary>
    /// CPU 電力センサー群から二重計上を避けつつ最も正確な電力値を抽出します。
    /// Intel RAPL の Platform (PSys) が存在する場合はシステム全体電力として返し、
    /// CPU 単体は Package (+ Memory/DRAM) を優先採用します。
    /// </summary>
    internal static (double? PlatformWatts, double? CpuPackageWatts) SelectBestCpuPowerWatts(IEnumerable<(string Name, float Value)> sensors)
    {
        double? platformPower = null;
        double? packagePower = null;
        double? dramPower = null;
        double? coresPower = null;
        double? socPower = null;
        double? fallbackPower = null;

        foreach (var (rawName, val) in sensors)
        {
            if (float.IsNaN(val) || float.IsInfinity(val) || val <= 0.2f || val >= 900f) continue;
            string name = rawName ?? string.Empty;

            if (name.Contains("Platform", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PSys", StringComparison.OrdinalIgnoreCase))
            {
                if (val > 2.0f && (!platformPower.HasValue || val > platformPower.Value))
                {
                    platformPower = val;
                }
            }
            else if (name.Contains("Package", StringComparison.OrdinalIgnoreCase))
            {
                if (!packagePower.HasValue || val > packagePower.Value)
                {
                    packagePower = val;
                }
            }
            else if (name.Contains("Memory", StringComparison.OrdinalIgnoreCase)
                     || name.Contains("DRAM", StringComparison.OrdinalIgnoreCase))
            {
                if (!dramPower.HasValue || val > dramPower.Value)
                {
                    dramPower = val;
                }
            }
            else if (name.Equals("CPU Cores", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("Cores", StringComparison.OrdinalIgnoreCase))
            {
                coresPower = val;
            }
            else if (name.Contains("SoC", StringComparison.OrdinalIgnoreCase))
            {
                socPower = val;
            }
            else if (!name.StartsWith("Core #", StringComparison.OrdinalIgnoreCase))
            {
                if (!fallbackPower.HasValue || val > fallbackPower.Value)
                {
                    fallbackPower = val;
                }
            }
        }

        double? cpuTotal = null;
        if (packagePower.HasValue)
        {
            cpuTotal = packagePower.Value + (dramPower ?? 0.0);
        }
        else if (coresPower.HasValue || socPower.HasValue)
        {
            cpuTotal = (coresPower ?? 0.0) + (socPower ?? 0.0) + (dramPower ?? 0.0);
        }
        else if (fallbackPower.HasValue)
        {
            cpuTotal = fallbackPower.Value;
        }

        return (
            platformPower.HasValue ? Math.Round(platformPower.Value, 1) : null,
            cpuTotal.HasValue ? Math.Round(cpuTotal.Value, 1) : null);
    }

    /// <summary>
    /// GPU 電力センサー群からボード総消費電力 (GPU Package / GPU Total / GPU PPT / GPU Power) を優先して選択します。
    /// </summary>
    internal static double? SelectBestGpuPowerWatts(IEnumerable<(string Name, float Value)> sensors)
    {
        double? boardTotal = null;
        double? corePower = null;
        double? fallback = null;

        foreach (var (rawName, val) in sensors)
        {
            if (float.IsNaN(val) || float.IsInfinity(val) || val <= 0.2f || val >= 1000f) continue;
            string name = rawName ?? string.Empty;

            if (name.Contains("Package", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Total", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PPT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("GPU Power", StringComparison.OrdinalIgnoreCase))
            {
                if (!boardTotal.HasValue || val > boardTotal.Value) boardTotal = val;
            }
            else if (name.Contains("Core", StringComparison.OrdinalIgnoreCase)
                     || name.Contains("ASIC", StringComparison.OrdinalIgnoreCase))
            {
                if (!corePower.HasValue || val > corePower.Value) corePower = val;
            }
            else if (!fallback.HasValue || val > fallback.Value)
            {
                fallback = val;
            }
        }

        double? chosen = boardTotal ?? corePower ?? fallback;
        return chosen.HasValue ? Math.Round(chosen.Value, 1) : null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _computer?.Close();
            }
            catch { }
            _computer = null;
        }
    }
}
