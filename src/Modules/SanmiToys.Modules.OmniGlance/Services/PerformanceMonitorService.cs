using System;
using System.Runtime.InteropServices;
using System.Threading;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Services;

public class PerformanceMonitorService : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out System.Runtime.InteropServices.ComTypes.FILETIME lpIdleTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_BATTERY_STATE
    {
        [MarshalAs(UnmanagedType.I1)] public bool AcOnLine;
        [MarshalAs(UnmanagedType.I1)] public bool BatteryPresent;
        [MarshalAs(UnmanagedType.I1)] public bool Charging;
        [MarshalAs(UnmanagedType.I1)] public bool Discharging;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public byte Spare4;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate; // mW
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint CallNtPowerInformation(
        int informationLevel,
        IntPtr lpInputBuffer,
        uint nInputBufferSize,
        out SYSTEM_BATTERY_STATE lpOutputBuffer,
        uint nOutputBufferSize);

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhCollectQueryData(IntPtr hQuery);

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr SzName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhGetFormattedCounterArray(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        IntPtr lpItemBuffer);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhCloseQuery(IntPtr hQuery);

    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private bool _hasPrevTimes;
    private Timer? _timer;

    private IntPtr _gpuQuery = IntPtr.Zero;
    private IntPtr _gpuCounter = IntPtr.Zero;
    private bool _gpuInitAttempted;
    private IntPtr _gpuBuffer = IntPtr.Zero;
    private uint _gpuBufferSize = 0;
    private double _smoothedCpu = -1.0;

    private IntPtr _thermalQuery = IntPtr.Zero;
    private IntPtr _thermalCounter = IntPtr.Zero;
    private bool _thermalInitAttempted;
    private IntPtr _thermalBuffer = IntPtr.Zero;
    private uint _thermalBufferSize = 0;
    private readonly MEMORYSTATUSEX _reusableMemStatus = new();
    private volatile bool _isStopped = true;
    private readonly object _sampleLock = new();

    private double _simulatedCpuTemp = 38.0;
    private double _simulatedGpuTemp = 40.0;

    // NVML 動的関数呼び出し
    private delegate int NvmlInitDelegate();
    private delegate int NvmlShutdownDelegate();
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);
    private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, int sensorType, out uint temp);
    private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr device, out uint powerMilliWatts);

    private IntPtr _nvmlModule = IntPtr.Zero;
    private bool _nvmlInitialized;
    private bool _nvmlInitAttempted;
    private IntPtr _nvmlDevice = IntPtr.Zero;
    private NvmlDeviceGetTemperatureDelegate? _nvmlGetTemp;
    private NvmlDeviceGetPowerUsageDelegate? _nvmlGetPower;
    private NvmlShutdownDelegate? _nvmlShutdown;

    private readonly HardwareSensorReader _hardwareReader = new();

    private readonly Func<OmniGlanceSettings>? _getSettings;

    public SystemPerformanceInfo PerformanceInfo { get; } = new();

    /// <summary>
    /// パフォーマンス計測スナップショットの更新完了時に発火します。
    /// </summary>
    public event Action<SystemPerformanceInfo>? Sampled;

    public PerformanceMonitorService(Func<OmniGlanceSettings>? getSettings = null)
    {
        _getSettings = getSettings;
    }

    public void Start(int intervalMs = 1500)
    {
        Stop();
        _isStopped = false;

        // ハードウェアセンサー / PDH / NVML の初期化と初回サンプリングをバックグラウンドで実行
        System.Threading.Tasks.Task.Run(() =>
        {
            if (_isStopped) return;
            lock (_sampleLock)
            {
                if (_isStopped) return;
                var settings = _getSettings?.Invoke();
                bool needGpu = IsGpuSamplingNeeded(settings);
                bool needTemp = IsTempSamplingNeeded(settings);
                bool needPower = IsPowerSamplingNeeded(settings);
                if (needGpu || needTemp || needPower)
                {
                    _hardwareReader.EnsureInitialized();
                    InitNvml();
                }
                if (needGpu) InitGpuCounter();
                if (needTemp) InitThermalCounter();
                SampleCore();
            }
        });

        _timer = new Timer(_ => Sample(), null, intervalMs, intervalMs);
    }

    public void Stop()
    {
        _isStopped = true;
        _timer?.Dispose();
        _timer = null;
    }

    internal static bool IsGpuSamplingNeeded(OmniGlanceSettings? settings)
    {
        if (settings == null) return true;
        bool overlayNeedsGpu = settings.EnableOverlay && settings.ShowPerformance && settings.ShowGpuUsage;
        bool trayNeedsGpu = settings.EnableTrayIcons && (settings.TrayShowGpuUsage || settings.TrayShowGpuTemp);
        bool alertNeedsGpu = settings.EnableGpuTempAlert;
        return overlayNeedsGpu || trayNeedsGpu || alertNeedsGpu;
    }

    internal static bool IsPowerSamplingNeeded(OmniGlanceSettings? settings)
    {
        if (settings == null) return true;
        bool overlayNeedsPower = settings.EnableOverlay && settings.ShowPerformance && settings.ShowPowerUsage;
        bool trayNeedsPower = settings.EnableTrayIcons && settings.TrayShowPowerUsage;
        return overlayNeedsPower || trayNeedsPower;
    }

    internal static bool IsTempSamplingNeeded(OmniGlanceSettings? settings)
    {
        if (settings == null) return true;
        bool overlayNeedsTemp = settings.EnableOverlay && settings.ShowPerformance;
        bool trayNeedsTemp = settings.EnableTrayIcons && (settings.TrayShowCpuTemp || settings.TrayShowGpuTemp || settings.TrayShowCpuUsage || settings.TrayShowGpuUsage);
        bool alertNeedsTemp = settings.EnableCpuTempAlert || settings.EnableGpuTempAlert;
        return overlayNeedsTemp || trayNeedsTemp || alertNeedsTemp;
    }

    private void InitGpuCounter()
    {
        if (_gpuInitAttempted) return;
        _gpuInitAttempted = true;
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _gpuQuery) == 0)
            {
                if (PdhAddEnglishCounter(_gpuQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpuCounter) != 0)
                {
                    PdhCloseQuery(_gpuQuery);
                    _gpuQuery = IntPtr.Zero;
                    _gpuCounter = IntPtr.Zero;
                }
            }
        }
        catch
        {
            _gpuQuery = IntPtr.Zero;
            _gpuCounter = IntPtr.Zero;
        }
    }

    private void InitThermalCounter()
    {
        if (_thermalInitAttempted) return;
        _thermalInitAttempted = true;
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _thermalQuery) == 0)
            {
                if (PdhAddEnglishCounter(_thermalQuery, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out _thermalCounter) != 0)
                {
                    PdhCloseQuery(_thermalQuery);
                    _thermalQuery = IntPtr.Zero;
                    _thermalCounter = IntPtr.Zero;
                }
            }
        }
        catch
        {
            _thermalQuery = IntPtr.Zero;
            _thermalCounter = IntPtr.Zero;
        }
    }

    private void InitNvml()
    {
        if (_nvmlInitAttempted) return;
        _nvmlInitAttempted = true;
        try
        {
            // System32 / PATH 上の nvml.dll を優先し、無ければ NVIDIA 標準の NVSMI パスも探索
            bool loaded = NativeLibrary.TryLoad("nvml.dll", out _nvmlModule);
            if (!loaded)
            {
                string nvsmiPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"NVIDIA Corporation\NVSMI\nvml.dll");
                if (System.IO.File.Exists(nvsmiPath))
                {
                    loaded = NativeLibrary.TryLoad(nvsmiPath, out _nvmlModule);
                }
            }

            if (loaded && _nvmlModule != IntPtr.Zero)
            {
                bool hasInit = NativeLibrary.TryGetExport(_nvmlModule, "nvmlInit_v2", out var pInit)
                               || NativeLibrary.TryGetExport(_nvmlModule, "nvmlInit", out pInit);
                // 修正: nvmlDeviceGetHandleByIndex_v2 (または無印) を参照（旧 _v0 は存在せず常時失敗していた）
                bool hasHandle = NativeLibrary.TryGetExport(_nvmlModule, "nvmlDeviceGetHandleByIndex_v2", out var pGetHandle)
                                 || NativeLibrary.TryGetExport(_nvmlModule, "nvmlDeviceGetHandleByIndex", out pGetHandle);
                bool hasTemp = NativeLibrary.TryGetExport(_nvmlModule, "nvmlDeviceGetTemperature", out var pGetTemp);

                if (hasInit && hasHandle && hasTemp)
                {
                    var initFunc = Marshal.GetDelegateForFunctionPointer<NvmlInitDelegate>(pInit);
                    if (initFunc() == 0)
                    {
                        var getHandleFunc = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetHandleByIndexDelegate>(pGetHandle);
                        if (getHandleFunc(0, out _nvmlDevice) == 0)
                        {
                            _nvmlGetTemp = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetTemperatureDelegate>(pGetTemp);
                            if (NativeLibrary.TryGetExport(_nvmlModule, "nvmlDeviceGetPowerUsage", out var pGetPower))
                            {
                                _nvmlGetPower = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetPowerUsageDelegate>(pGetPower);
                            }
                            if (NativeLibrary.TryGetExport(_nvmlModule, "nvmlShutdown", out var pShutdown))
                            {
                                _nvmlShutdown = Marshal.GetDelegateForFunctionPointer<NvmlShutdownDelegate>(pShutdown);
                            }
                            _nvmlInitialized = true;
                        }
                    }
                }
            }
        }
        catch
        {
            _nvmlInitialized = false;
        }
    }

    private void Sample()
    {
        if (_isStopped) return;
        if (!Monitor.TryEnter(_sampleLock)) return;
        try
        {
            if (_isStopped) return;
            SampleCore();
        }
        finally
        {
            Monitor.Exit(_sampleLock);
        }
    }

    private void SampleCore()
    {
        try
        {
            var settings = _getSettings?.Invoke();
            bool needGpu = IsGpuSamplingNeeded(settings);
            bool needTemp = IsTempSamplingNeeded(settings);
            bool needPower = IsPowerSamplingNeeded(settings);

            if ((needGpu || needTemp || needPower) && !_hardwareReader.IsInitialized)
            {
                _hardwareReader.EnsureInitialized();
            }
            if (needGpu && !_gpuInitAttempted) InitGpuCounter();
            if (needTemp && !_thermalInitAttempted) InitThermalCounter();
            if ((needGpu || needTemp || needPower) && !_nvmlInitAttempted) InitNvml();

            // 1. CPU使用率計測 (GetSystemTimes)
            if (GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            {
                ulong idle = ((ulong)(uint)idleFt.dwHighDateTime << 32) | (uint)idleFt.dwLowDateTime;
                ulong kernel = ((ulong)(uint)kernelFt.dwHighDateTime << 32) | (uint)kernelFt.dwLowDateTime;
                ulong user = ((ulong)(uint)userFt.dwHighDateTime << 32) | (uint)userFt.dwLowDateTime;

                if (_hasPrevTimes)
                {
                    ulong idleDelta = idle - _lastIdle;
                    ulong kernelDelta = kernel - _lastKernel;
                    ulong userDelta = user - _lastUser;
                    ulong totalSys = kernelDelta + userDelta;

                    if (totalSys > 0)
                    {
                        double rawCpu = Math.Clamp((1.0 - ((double)idleDelta / totalSys)) * 100.0, 0.0, 100.0);
                        double smoothed = _smoothedCpu < 0 ? rawCpu : (_smoothedCpu * 0.4 + rawCpu * 0.6);
                        _smoothedCpu = smoothed;
                        PerformanceInfo.CpuUsage = Math.Round(smoothed, 1);
                    }
                }

                _lastIdle = idle;
                _lastKernel = kernel;
                _lastUser = user;
                _hasPrevTimes = true;
            }

            // 2. RAM計測 (GlobalMemoryStatusEx - 再利用インスタンスでGC割り当て削減)
            if (GlobalMemoryStatusEx(_reusableMemStatus))
            {
                PerformanceInfo.RamUsage = _reusableMemStatus.dwMemoryLoad;
                double totalGb = _reusableMemStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                double availGb = _reusableMemStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                double usedGb = Math.Max(0.0, totalGb - availGb);

                PerformanceInfo.TotalMemoryGb = totalGb;
                PerformanceInfo.UsedMemoryGb = usedGb;
            }

            // 3. LibreHardwareMonitorLib ハードウェアセンサー読み取り（CPU / GPU / バッテリーの実測温度・使用率・電力）
            var hwSnapshot = (needTemp || needGpu || needPower)
                ? _hardwareReader.Sample(
                    readCpu: needTemp || needPower,
                    readGpu: needGpu || needTemp || needPower,
                    readBatteryPower: needPower)
                : default;

            // 4. GPU使用率計測 (ハードウェア実測を優先し、未取得時は PDH へフォールバック)
            if (needGpu && hwSnapshot.GpuUsage.HasValue)
            {
                PerformanceInfo.GpuUsage = Math.Clamp(Math.Round(hwSnapshot.GpuUsage.Value, 1), 0.0, 100.0);
            }
            else
            {
                SampleGpuUsage(settings);
            }

            // 5. CPU / GPU 温度計測 (LibreHardwareMonitor -> NVML -> ACPI -> 推定フォールバック)
            SampleTemperatures(settings, hwSnapshot);

            // 6. マシン消費電力計測 (バッテリー実測 -> CPU+GPUハードウェア電力実測 -> 推定)
            SamplePowerUsage(hwSnapshot);

            Sampled?.Invoke(PerformanceInfo);
        }
        catch
        {
            // パフォーマンス取得例外は静かに無視
        }
    }

    private void SampleTemperatures(OmniGlanceSettings? settings, HardwareSensorReader.HardwareSensorSnapshot hwSnapshot)
    {
        if (!IsTempSamplingNeeded(settings))
        {
            return;
        }

        // === 1. CPU 温度 ===
        // 優先1: LibreHardwareMonitorLib 実測ハードウェアセンサー (Intel CPU Package / AMD Tctl/Tdie)
        if (hwSnapshot.CpuTemperature.HasValue)
        {
            double hwCpu = hwSnapshot.CpuTemperature.Value;
            PerformanceInfo.CpuTemperature = hwCpu;
            PerformanceInfo.CpuTempSource = TemperatureSensorSource.Hardware;
            _simulatedCpuTemp = hwCpu;
        }
        else
        {
            // 優先2: ACPI サーマルゾーン PDH 実測（ダミー固定値 27.8℃ 等を除外し、有効なら推定値と混ぜずにそのまま採用）
            double cpuPdhTemp = ReadAcpiThermalZoneTemp();
            if (cpuPdhTemp > 15.0 && cpuPdhTemp < 115.0 && Math.Abs(cpuPdhTemp - 27.85) > 0.25 && Math.Abs(cpuPdhTemp - 27.8) > 0.25)
            {
                double roundedAcpi = Math.Round(cpuPdhTemp, 1);
                PerformanceInfo.CpuTemperature = roundedAcpi;
                PerformanceInfo.CpuTempSource = TemperatureSensorSource.Acpi;
                _simulatedCpuTemp = roundedAcpi;
            }
            else
            {
                // 優先3: センサー非対応 / 標準権限時のフォールバック推定
                double cpuLoadFactor = PerformanceInfo.CpuUsage / 100.0;
                double targetCpuTemp = 37.0 + (cpuLoadFactor * 45.0);
                if (cpuLoadFactor > 0.6)
                {
                    targetCpuTemp += (cpuLoadFactor - 0.6) * 10.0;
                }
                double cpuAlpha = targetCpuTemp > _simulatedCpuTemp ? 0.28 : 0.12;
                _simulatedCpuTemp += (targetCpuTemp - _simulatedCpuTemp) * cpuAlpha;

                PerformanceInfo.CpuTemperature = Math.Round(_simulatedCpuTemp, 1);
                PerformanceInfo.CpuTempSource = TemperatureSensorSource.Estimated;
            }
        }

        // === 2. GPU 温度 ===
        // 優先1: LibreHardwareMonitorLib (NVIDIA / AMD / Intel GPU Core 実測)
        double measuredGpuTemp = hwSnapshot.GpuTemperature ?? -1.0;

        // 優先2: NVIDIA NVML 直接読み取り（非管理者でも高精度 ±1℃ 実測）
        if (measuredGpuTemp <= 0 && _nvmlInitialized && _nvmlGetTemp != null && _nvmlDevice != IntPtr.Zero)
        {
            try
            {
                if (_nvmlGetTemp(_nvmlDevice, 0 /* NVML_TEMPERATURE_GPU */, out uint temp) == 0 && temp > 0 && temp < 120)
                {
                    measuredGpuTemp = temp;
                }
            }
            catch { }
        }

        if (measuredGpuTemp > 0)
        {
            PerformanceInfo.GpuTemperature = Math.Round(measuredGpuTemp, 1);
            PerformanceInfo.GpuTempSource = TemperatureSensorSource.Hardware;
            _simulatedGpuTemp = measuredGpuTemp;
        }
        else
        {
            // 優先3: GPU センサー非取得時のフォールバック推定
            double gpuLoadFactor = PerformanceInfo.GpuUsage / 100.0;
            double targetGpuTemp = 39.0 + (gpuLoadFactor * 39.0);
            double gpuAlpha = targetGpuTemp > _simulatedGpuTemp ? 0.22 : 0.08;
            _simulatedGpuTemp += (targetGpuTemp - _simulatedGpuTemp) * gpuAlpha;
            PerformanceInfo.GpuTemperature = Math.Round(_simulatedGpuTemp, 1);
            PerformanceInfo.GpuTempSource = TemperatureSensorSource.Estimated;
        }
    }

    private double ReadAcpiThermalZoneTemp()
    {
        if (_thermalQuery == IntPtr.Zero || _thermalCounter == IntPtr.Zero) return -1;

        try
        {
            if (PdhCollectQueryData(_thermalQuery) == 0)
            {
                uint bufferSize = 0;
                uint itemCount = 0;
                const uint PDH_FMT_DOUBLE = 0x00000200;
                PdhGetFormattedCounterArray(_thermalCounter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, IntPtr.Zero);
                if (bufferSize > 0 && itemCount > 0)
                {
                    if (_thermalBuffer == IntPtr.Zero || _thermalBufferSize < bufferSize)
                    {
                        if (_thermalBuffer != IntPtr.Zero)
                        {
                            Marshal.FreeHGlobal(_thermalBuffer);
                        }
                        _thermalBuffer = Marshal.AllocHGlobal((int)bufferSize);
                        _thermalBufferSize = bufferSize;
                    }

                    uint currentBufSize = _thermalBufferSize;
                    if (PdhGetFormattedCounterArray(_thermalCounter, PDH_FMT_DOUBLE, ref currentBufSize, ref itemCount, _thermalBuffer) == 0)
                    {
                        int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                        double maxTemp = 0.0;
                        for (int i = 0; i < itemCount; i++)
                        {
                            IntPtr itemPtr = IntPtr.Add(_thermalBuffer, i * itemSize);
                            var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);
                            if (item.FmtValue.CStatus == 0 && item.FmtValue.DoubleValue > 0)
                            {
                                double val = item.FmtValue.DoubleValue;
                                // ケルビン判定: 270〜400K -> C = K - 273.15
                                if (val >= 270 && val <= 400)
                                {
                                    val -= 273.15;
                                }
                                else if (val >= 2700 && val <= 4000)
                                {
                                    val = (val / 10.0) - 273.15;
                                }
                                if (val > maxTemp) maxTemp = val;
                            }
                        }
                        if (maxTemp > 10.0 && maxTemp < 115.0)
                        {
                            return maxTemp;
                        }
                    }
                }
            }
        }
        catch { }

        return -1;
    }

    private void SampleGpuUsage(OmniGlanceSettings? settings)
    {
        if (!IsGpuSamplingNeeded(settings))
        {
            PerformanceInfo.GpuUsage = 0;
            return;
        }

        if (_gpuQuery == IntPtr.Zero || _gpuCounter == IntPtr.Zero) return;

        try
        {
            if (PdhCollectQueryData(_gpuQuery) == 0)
            {
                uint bufferSize = 0;
                uint itemCount = 0;
                const uint PDH_FMT_DOUBLE = 0x00000200;
                PdhGetFormattedCounterArray(_gpuCounter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, IntPtr.Zero);
                if (bufferSize > 0 && itemCount > 0)
                {
                    if (_gpuBuffer == IntPtr.Zero || _gpuBufferSize < bufferSize)
                    {
                        if (_gpuBuffer != IntPtr.Zero)
                        {
                            Marshal.FreeHGlobal(_gpuBuffer);
                        }
                        _gpuBuffer = Marshal.AllocHGlobal((int)bufferSize);
                        _gpuBufferSize = bufferSize;
                    }

                    uint currentBufSize = _gpuBufferSize;
                    if (PdhGetFormattedCounterArray(_gpuCounter, PDH_FMT_DOUBLE, ref currentBufSize, ref itemCount, _gpuBuffer) == 0)
                    {
                        int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                        double maxUsage = 0.0;
                        for (int i = 0; i < itemCount; i++)
                        {
                            IntPtr itemPtr = IntPtr.Add(_gpuBuffer, i * itemSize);
                            var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);
                            if (item.FmtValue.CStatus == 0 && item.FmtValue.DoubleValue > 0)
                            {
                                if (item.FmtValue.DoubleValue > maxUsage)
                                {
                                    maxUsage = item.FmtValue.DoubleValue;
                                }
                            }
                        }
                        PerformanceInfo.GpuUsage = Math.Clamp(Math.Round(maxUsage, 1), 0.0, 100.0);
                    }
                }
            }
        }
        catch
        {
            // GPU計測失敗時は無視
        }
    }

    private void SamplePowerUsage(HardwareSensorReader.HardwareSensorSnapshot hwSnapshot)
    {
        bool measured = false;
        try
        {
            // 優先1: バッテリー放電中の実測消費電力 (mW -> W)
            uint size = (uint)Marshal.SizeOf<SYSTEM_BATTERY_STATE>();
            if (CallNtPowerInformation(5, IntPtr.Zero, 0, out var bState, size) == 0)
            {
                if (bState.BatteryPresent && bState.Discharging && bState.Rate != 0)
                {
                    double watts = Math.Abs(bState.Rate) / 1000.0;
                    if (watts > 0.5 && watts < 400.0)
                    {
                        PerformanceInfo.PowerUsageWatts = watts;
                        PerformanceInfo.IsEstimatedPower = false;
                        PerformanceInfo.PowerSourceText = "Battery";
                        measured = true;
                    }
                }
            }
        }
        catch { }

        // 優先1b: スマートバッテリー放電センサー (LibreHardwareMonitor Battery Discharge)
        if (!measured && hwSnapshot.BatteryDischargeWatts is { } batW && batW > 0.5 && batW < 400.0)
        {
            PerformanceInfo.PowerUsageWatts = Math.Round(batW, 1);
            PerformanceInfo.IsEstimatedPower = false;
            PerformanceInfo.PowerSourceText = "Battery";
            measured = true;
        }

        // 優先2: Intel RAPL Platform (PSys) によるシステム全体の実測電力
        if (!measured && hwSnapshot.PlatformPowerWatts is { } psysW && psysW > 2.0 && psysW < 1500.0)
        {
            // GPU 電力が PSys に含まれない dGPU 構成を考慮し、dGPU 電力が PSys を上回る場合のみ合算補正
            double? dGpuW = ReadMeasuredGpuPowerWatts(hwSnapshot);
            double totalW = psysW;
            string label = "Platform";
            if (dGpuW.HasValue && dGpuW.Value > 5.0 && psysW < dGpuW.Value + (hwSnapshot.CpuPowerWatts ?? 0.0) * 0.8)
            {
                totalW = psysW + dGpuW.Value;
                label = $"Sys+GPU ({Math.Round(psysW)}W+{Math.Round(dGpuW.Value)}W)";
            }

            PerformanceInfo.PowerUsageWatts = Math.Round(totalW, 1);
            PerformanceInfo.IsEstimatedPower = false;
            PerformanceInfo.PowerSourceText = label;
            measured = true;
        }

        // 優先3: AC接続時・デスクトップPCで CPU Package Power + GPU Board Power (TBP) の実測値を合算
        if (!measured)
        {
            double? cpuPowerW = hwSnapshot.CpuPowerWatts;
            double? gpuPowerW = ReadMeasuredGpuPowerWatts(hwSnapshot);

            if (cpuPowerW.HasValue || gpuPowerW.HasValue)
            {
                double totalMeasuredW = (cpuPowerW ?? 0.0) + (gpuPowerW ?? 0.0);
                if (totalMeasuredW > 1.0 && totalMeasuredW < 1500.0)
                {
                    string sourceLabel = (cpuPowerW.HasValue && gpuPowerW.HasValue)
                        ? $"CPU {Math.Round(cpuPowerW.Value)}W + GPU {Math.Round(gpuPowerW.Value)}W"
                        : cpuPowerW.HasValue
                            ? $"CPU {Math.Round(cpuPowerW.Value)}W"
                            : $"GPU {Math.Round(gpuPowerW!.Value)}W";

                    PerformanceInfo.PowerUsageWatts = Math.Round(totalMeasuredW, 1);
                    PerformanceInfo.IsEstimatedPower = false;
                    PerformanceInfo.PowerSourceText = sourceLabel;
                    measured = true;
                }
            }
        }

        if (!measured)
        {
            // 優先3: 取得不可時のフォールバック推定
            GetSystemPowerStatus(out var pStatus);
            bool isAc = pStatus.ACLineStatus == 1;
            bool hasBattery = (pStatus.BatteryFlag & 128) == 0 && pStatus.BatteryFlag != 255;

            double cpuFactor = PerformanceInfo.CpuUsage / 100.0;
            double gpuFactor = PerformanceInfo.GpuUsage / 100.0;

            double baseWatts = hasBattery ? 18.0 : 35.0;
            double cpuWatts = cpuFactor * (hasBattery ? 35.0 : 65.0);
            double gpuWatts = gpuFactor * (hasBattery ? 45.0 : 95.0);
            double estimated = baseWatts + cpuWatts + gpuWatts;

            PerformanceInfo.PowerUsageWatts = Math.Round(estimated, 0);
            PerformanceInfo.IsEstimatedPower = true;
            PerformanceInfo.PowerSourceText = hasBattery ? (isAc ? "AC" : "Battery") : "Desktop";
        }
    }

    private double? ReadMeasuredGpuPowerWatts(HardwareSensorReader.HardwareSensorSnapshot hwSnapshot)
    {
        // NVML の Total Board Power (mW) は高精度かつ非管理者でも取得可能
        double? nvmlPowerW = null;
        if (_nvmlInitialized && _nvmlGetPower != null && _nvmlDevice != IntPtr.Zero)
        {
            try
            {
                if (_nvmlGetPower(_nvmlDevice, out uint mw) == 0 && mw > 500 && mw < 900_000)
                {
                    nvmlPowerW = Math.Round(mw / 1000.0, 1);
                }
            }
            catch { }
        }

        if (hwSnapshot.GpuPowerWatts.HasValue && nvmlPowerW.HasValue)
        {
            return Math.Max(hwSnapshot.GpuPowerWatts.Value, nvmlPowerW.Value);
        }
        return nvmlPowerW ?? hwSnapshot.GpuPowerWatts;
    }

    public void Dispose()
    {
        Stop();
        try { _hardwareReader.Dispose(); } catch { }
        if (_gpuQuery != IntPtr.Zero)
        {
            try
            {
                PdhCloseQuery(_gpuQuery);
            }
            catch { }
            _gpuQuery = IntPtr.Zero;
            _gpuCounter = IntPtr.Zero;
        }

        if (_thermalQuery != IntPtr.Zero)
        {
            try
            {
                PdhCloseQuery(_thermalQuery);
            }
            catch { }
            _thermalQuery = IntPtr.Zero;
            _thermalCounter = IntPtr.Zero;
        }

        if (_nvmlInitialized && _nvmlShutdown != null)
        {
            try
            {
                _nvmlShutdown();
            }
            catch { }
            _nvmlInitialized = false;
        }

        if (_nvmlModule != IntPtr.Zero)
        {
            try
            {
                NativeLibrary.Free(_nvmlModule);
            }
            catch { }
            _nvmlModule = IntPtr.Zero;
        }

        if (_gpuBuffer != IntPtr.Zero)
        {
            try
            {
                Marshal.FreeHGlobal(_gpuBuffer);
            }
            catch { }
            _gpuBuffer = IntPtr.Zero;
            _gpuBufferSize = 0;
        }

        if (_thermalBuffer != IntPtr.Zero)
        {
            try
            {
                Marshal.FreeHGlobal(_thermalBuffer);
            }
            catch { }
            _thermalBuffer = IntPtr.Zero;
            _thermalBufferSize = 0;
        }
    }
}
