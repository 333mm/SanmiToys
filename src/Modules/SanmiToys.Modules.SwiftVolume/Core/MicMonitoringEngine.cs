using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SanmiToys.Core.Helpers;
using SanmiToys.Modules.SwiftVolume.Models;

namespace SanmiToys.Modules.SwiftVolume.Core;

/// <summary>
/// WASAPI Event-Driven 方式による超低遅延（約10〜15ms）マイクモニタリング（サイドトーン）エンジン
/// </summary>
public class MicMonitoringEngine : IDisposable
{
    private readonly Func<SwiftVolumeSettings> _settingsAccessor;
    private MMDevice? _inputDevice;
    private MMDevice? _outputDevice;
    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private LowLatencyMonitorWaveProvider? _waveProvider;
    private readonly object _stateLock = new();
    private bool _isStarting;
    private bool _isDisposed;
    private bool _captureThreadBoosted;
    private int _autoRecoveryScheduled;

    public bool IsRunning { get; private set; }

    /// <summary>
    /// モニタリング中のリアルタイム入力ピークレベル（0.0〜1.0）。
    /// ポーリングスレッドから COM アクセスなしで参照可能。
    /// </summary>
    public float CurrentPeakLevel => IsRunning ? (_waveProvider?.CurrentPeakLevel ?? 0f) : 0f;

    public event Action<bool>? StateChanged;

    public MicMonitoringEngine(Func<SwiftVolumeSettings> settingsAccessor)
    {
        _settingsAccessor = settingsAccessor;
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (IsRunning || _isStarting || _isDisposed) return;
            _isStarting = true;
            MemoryTrimHelper.IsRealtimeAudioActive = true;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                try
                {
                    using var currentProc = Process.GetCurrentProcess();
                    if (currentProc.PriorityClass == ProcessPriorityClass.Normal)
                    {
                        currentProc.PriorityClass = ProcessPriorityClass.AboveNormal;
                    }
                }
                catch { }

                InitializeAudioPipeline();
                lock (_stateLock)
                {
                    IsRunning = true;
                    _isStarting = false;
                }
                StateChanged?.Invoke(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MicMonitoringEngine] Start failed: {ex}");
                StopInternal();
                lock (_stateLock)
                {
                    _isStarting = false;
                }
                StateChanged?.Invoke(false);
            }
        });
    }

    public void Stop()
    {
        StopInternal();
        StateChanged?.Invoke(false);
    }

    private void StopInternal()
    {
        lock (_stateLock)
        {
            IsRunning = false;
            MemoryTrimHelper.IsRealtimeAudioActive = false;
            _captureThreadBoosted = false;

            try
            {
                if (_capture != null)
                {
                    _capture.DataAvailable -= OnCaptureDataAvailable;
                    _capture.RecordingStopped -= OnCaptureRecordingStopped;
                    _capture.StopRecording();
                    _capture.Dispose();
                    _capture = null;
                }
            }
            catch { }

            try
            {
                if (_output != null)
                {
                    _output.PlaybackStopped -= OnOutputPlaybackStopped;
                    _output.Stop();
                    _output.Dispose();
                    _output = null;
                }
            }
            catch { }

            try
            {
                _inputDevice?.Dispose();
                _inputDevice = null;
            }
            catch { }

            try
            {
                _outputDevice?.Dispose();
                _outputDevice = null;
            }
            catch { }

            _waveProvider?.Reset();
            _waveProvider = null;
        }
    }

    public void Restart()
    {
        Stop();
        var settings = _settingsAccessor();
        if (settings.EnableMicMonitoring)
        {
            Start();
        }
    }

    public void UpdateVolume(float volumeScalar)
    {
        if (_waveProvider != null)
        {
            _waveProvider.Volume = Math.Clamp(volumeScalar, 0f, 1.0f);
        }
    }

    public void UpdateNoiseGate(bool enabled, int thresholdDb)
    {
        _waveProvider?.SetNoiseGate(enabled, thresholdDb);
    }

    private void InitializeAudioPipeline()
    {
        var settings = _settingsAccessor();
        using var enumerator = new MMDeviceEnumerator();

        // 1. 入力マイクデバイスの解決（GCによるCOMラッパー回収を防ぐためフィールドに保持）
        MMDevice? inputDevice = null;
        if (!string.IsNullOrEmpty(settings.MicMonitoringInputDeviceId))
        {
            try { inputDevice = enumerator.GetDevice(settings.MicMonitoringInputDeviceId); } catch { }
        }
        if (inputDevice == null)
        {
            try { inputDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); } catch { }
        }
        if (inputDevice == null)
        {
            try { inputDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia); } catch { }
        }
        if (inputDevice == null) throw new InvalidOperationException("No audio capture device found.");
        _inputDevice = inputDevice;

        // 2. 出力デバイスの解決（GCによるCOMラッパー回収を防ぐためフィールドに保持）
        MMDevice? outputDevice = null;
        if (!string.IsNullOrEmpty(settings.MicMonitoringOutputDeviceId))
        {
            try { outputDevice = enumerator.GetDevice(settings.MicMonitoringOutputDeviceId); } catch { }
        }
        if (outputDevice == null)
        {
            try { outputDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); } catch { }
        }
        if (outputDevice == null) throw new InvalidOperationException("No audio render device found.");
        _outputDevice = outputDevice;

        // 3. 超低遅延 WASAPI Event-Driven Capture & Out の構成
        // Event-Driven 共有モードの標準最小周期 10ms を優先し、ドライバ非対応時のみ段階的にフォールバック
        _captureThreadBoosted = false;

        int negotiatedLatencyMs = 10;
        (_capture, _output, negotiatedLatencyMs) = CreateLowLatencyWasapiPair(_inputDevice, _outputDevice);

        var inputFormat = _capture.WaveFormat;
        var outputMixFormat = _output.OutputWaveFormat;

        float initialVol = settings.MicMonitoringVolumePercent / 100f;
        _waveProvider = new LowLatencyMonitorWaveProvider(inputFormat, outputMixFormat)
        {
            Volume = Math.Clamp(initialVol, 0f, 1.0f),
            EnableRealtimeThreadBoost = true
        };
        _waveProvider.SetNoiseGate(settings.EnableMicNoiseGate, settings.MicNoiseGateThresholdDb);

        _output.Init(_waveProvider);

        _capture.DataAvailable += OnCaptureDataAvailable;
        _capture.RecordingStopped += OnCaptureRecordingStopped;
        _output.PlaybackStopped += OnOutputPlaybackStopped;

        Debug.WriteLine($"[MicMonitoringEngine] Started with WASAPI latency={negotiatedLatencyMs}ms, prebuffer={_waveProvider.PrebufferTargetFrames}f, maxCap={_waveProvider.MaxLatencyFrames}f");

        _capture.StartRecording();
        _output.Play();
    }

    private static (WasapiCapture Capture, WasapiOut Output, int LatencyMs) CreateLowLatencyWasapiPair(
        MMDevice inputDevice,
        MMDevice outputDevice)
    {
        int[] candidates = [10, 15, 20];
        Exception? lastEx = null;

        foreach (int latencyMs in candidates)
        {
            WasapiCapture? cap = null;
            WasapiOut? outDev = null;
            try
            {
                cap = new WasapiCapture(inputDevice, true, latencyMs);
                // 注意: outputDevice.AudioClient を直接参照すると COM ラッパーが二重生成されるため、
                // WasapiOut を生成してから OutputWaveFormat を参照する。
                outDev = new WasapiOut(outputDevice, AudioClientShareMode.Shared, true, latencyMs);
                return (cap, outDev, latencyMs);
            }
            catch (Exception ex)
            {
                lastEx = ex;
                try { cap?.Dispose(); } catch { }
                try { outDev?.Dispose(); } catch { }
            }
        }

        throw lastEx ?? new InvalidOperationException("Failed to initialize WASAPI capture/output.");
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_captureThreadBoosted)
        {
            _captureThreadBoosted = true;
            RealtimeAudioThreadHelper.BoostCurrentThread();
        }

        if (e.BytesRecorded <= 0 || _waveProvider == null || _capture == null) return;
        _waveProvider.AddRecordedBytes(e.Buffer, 0, e.BytesRecorded);
    }

    private void OnCaptureRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            Debug.WriteLine($"[MicMonitoringEngine] Capture stopped unexpectedly: {e.Exception.Message}");
            ScheduleAutoRecovery();
        }
    }

    private void OnOutputPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            Debug.WriteLine($"[MicMonitoringEngine] Output stopped unexpectedly: {e.Exception.Message}");
            ScheduleAutoRecovery();
        }
    }

    private void ScheduleAutoRecovery()
    {
        lock (_stateLock)
        {
            if (!IsRunning || _isDisposed) return;
        }

        if (Interlocked.CompareExchange(ref _autoRecoveryScheduled, 1, 0) != 0) return;

        ThreadPool.QueueUserWorkItem(async _ =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(500).ConfigureAwait(false);
                if (_isDisposed) return;
                var settings = _settingsAccessor();
                if (settings.EnableMicMonitoring)
                {
                    Restart();
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _autoRecoveryScheduled, 0);
            }
        });
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
        }
        StopInternal();
    }
}

/// <summary>
/// Windows MMCSS (Multimedia Class Scheduler Service) およびスレッド優先度をリアルタイム音声用に引き上げるヘルパー。
/// </summary>
internal static class RealtimeAudioThreadHelper
{
    private const int AVRT_PRIORITY_CRITICAL = 2;

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvSetMmThreadPriority(IntPtr avrtHandle, int priority);

    public static void BoostCurrentThread()
    {
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
        }
        catch { }

        try
        {
            uint taskIndex = 0;
            IntPtr handle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
            if (handle != IntPtr.Zero)
            {
                AvSetMmThreadPriority(handle, AVRT_PRIORITY_CRITICAL);
            }
        }
        catch { }
    }
}

/// <summary>
/// マイク入力を出力先（Sound BlasterX G5等のマルチチャンネルや96kHz/192kHzハイレゾ出力）へ
/// サンプルレート変換（Hermite 3次多項式補間）と遅延蓄積防止を行って出力する超低遅延 IWaveProvider
/// </summary>
public class LowLatencyMonitorWaveProvider : IWaveProvider
{
    private readonly WaveFormat _inputFormat;
    private readonly WaveFormat _outputFormat;
    private readonly int _inputChannels;
    private readonly int _outputChannels;
    private readonly int _inputSampleRate;
    private readonly int _outputSampleRate;
    private readonly int _outputBitsPerSample;
    private readonly bool _outputIsFloat;
    private readonly bool _needsResampling;
    private readonly double _resampleStep; // inputSampleRate / outputSampleRate

    // 入力デコード & リサンプラー用バッファ（マイクスレッド専用・ロック不要）
    private float[] _workBufferL = new float[2048];
    private float[] _workBufferR = new float[2048];
    private float[] _resampledOutL = new float[2048];
    private float[] _resampledOutR = new float[2048];
    private readonly float[] _historyL = new float[3];
    private readonly float[] _historyR = new float[3];
    private double _resampleT = 2.0;
    private bool _hasResampleHistory;

    // 最新のインターリーブされたステレオ float サンプルを蓄積するリングバッファ (80ms 分)
    private readonly float[] _ringBuffer;
    private readonly int _ringCapacity;
    private readonly int _prebufferTargetFrames;
    private readonly int _softTrimTriggerFrames;
    private readonly int _softTrimTargetFrames;
    private readonly int _maxLatencyFrames;
    private readonly int _hardTrimTargetFrames;
    private int _writePos;
    private int _readPos;
    private int _availableFrames; // ステレオフレーム単位 (L+R で 1フレーム)
    private bool _isPrebuffering = true;
    private readonly object _bufferLock = new();

    // アンダーラン時のクロスフェード用（再生スレッド専用）
    private float _lastOutL;
    private float _lastOutR;
    private bool _wasUnderflow;
    private bool _renderThreadBoosted;

    // リアルタイム入力ピークレベル（ポーリング時のCOMアクセス削減用）
    private float _currentPeakLevel;

    // ノイズゲートDSP制御
    private volatile bool _noiseGateEnabled;
    private float _gateOpenThreshold = 0.00562f; // -45dB
    private float _gateCloseThreshold = 0.00398f; // -48dB (-3dB hysteresis)
    private readonly float _attackStep;
    private readonly float _releaseStep;
    private readonly int _holdFrames;
    private float _gateCurrentGain = 1.0f;
    private int _gateHoldCounter;

    public float Volume { get; set; } = 1.0f;
    public bool EnableRealtimeThreadBoost { get; init; }
    public WaveFormat WaveFormat => _outputFormat;

    /// <summary>
    /// 直近のマイクレコーディングから算出されたピークレベル（0.0〜1.0）を取得します。
    /// </summary>
    public float CurrentPeakLevel => Volatile.Read(ref _currentPeakLevel);

    /// <summary>
    /// プリバッファリング目標フレーム数（約 6ms 分）を取得します。
    /// </summary>
    public int PrebufferTargetFrames => _prebufferTargetFrames;

    /// <summary>
    /// 遅延蓄積の強制スキップ上限フレーム数（約 24ms 分）を取得します。
    /// </summary>
    public int MaxLatencyFrames => _maxLatencyFrames;

    /// <summary>
    /// 無音区間での穏やかな遅延収束を発動する閾値フレーム数（約 14ms 分）を取得します。
    /// </summary>
    public int SoftTrimTriggerFrames => _softTrimTriggerFrames;

    /// <summary>
    /// 現在プリバッファ蓄積待機中かどうかを取得します。
    /// </summary>
    public bool IsPrebuffering
    {
        get
        {
            lock (_bufferLock)
            {
                return _isPrebuffering;
            }
        }
    }

    /// <summary>
    /// 現在リングバッファ内に蓄積されている読み出し可能フレーム数を取得します。
    /// </summary>
    public int AvailableFrames
    {
        get
        {
            lock (_bufferLock)
            {
                return _availableFrames;
            }
        }
    }

    public LowLatencyMonitorWaveProvider(WaveFormat inputFormat, WaveFormat outputFormat)
    {
        _inputFormat = inputFormat;
        _outputFormat = outputFormat;
        _inputChannels = Math.Max(1, inputFormat.Channels);
        _outputChannels = Math.Max(1, outputFormat.Channels);
        _inputSampleRate = Math.Max(8000, inputFormat.SampleRate);
        _outputSampleRate = Math.Max(8000, outputFormat.SampleRate);
        _outputBitsPerSample = outputFormat.BitsPerSample;

        _needsResampling = (_inputSampleRate != _outputSampleRate);
        _resampleStep = (double)_inputSampleRate / _outputSampleRate;

        _outputIsFloat = outputFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                         (outputFormat.Encoding == WaveFormatEncoding.Extensible && outputFormat.BitsPerSample == 32);

        // バッファ容量: 80ms 分のステレオフレームを確保（遅延蓄積を防ぎつつジッター吸収）
        int ringFrames = Math.Max(1024, (int)(_outputSampleRate * 0.080));
        _ringCapacity = ringFrames * 2; // ステレオ (L, R)
        _ringBuffer = new float[_ringCapacity];

        // プリバッファ目標値: 約 6ms 分の最小安全クッション（飢餓ループを防ぎつつ超低遅延を維持）
        _prebufferTargetFrames = Math.Max(64, _outputSampleRate * 6 / 1000);

        // 遅延収束パラメータ:
        // - 無音/小音量区間でのソフト収束: 14ms 超で 8ms へ静かに戻し、クロックドリフト蓄積を無音のうちに解消
        // - ハードキャップ: 24ms 超で 10ms へクロスフェード付きスキップし、常に超低遅延を保証
        _softTrimTriggerFrames = Math.Max(_prebufferTargetFrames + 64, _outputSampleRate * 14 / 1000);
        _softTrimTargetFrames = Math.Max(_prebufferTargetFrames, _outputSampleRate * 8 / 1000);
        _maxLatencyFrames = Math.Max(_softTrimTriggerFrames + 64, _outputSampleRate * 24 / 1000);
        _hardTrimTargetFrames = Math.Max(_prebufferTargetFrames, _outputSampleRate * 10 / 1000);

        // ノイズゲートパラメータの事前計算 (Attack 2ms, Release 50ms, Hold 150ms)
        _attackStep = 1.0f / Math.Max(1, (int)(0.002f * _outputSampleRate));
        _releaseStep = 1.0f / Math.Max(1, (int)(0.050f * _outputSampleRate));
        _holdFrames = (int)(0.150f * _outputSampleRate);
    }

    public void SetNoiseGate(bool enabled, int thresholdDb)
    {
        lock (_bufferLock)
        {
            _noiseGateEnabled = enabled;
            int clampedDb = Math.Clamp(thresholdDb, -80, 0);
            _gateOpenThreshold = MathF.Pow(10f, clampedDb / 20f);
            _gateCloseThreshold = _gateOpenThreshold * 0.7079f; // -3dB hysteresis
            if (!enabled)
            {
                _gateCurrentGain = 1.0f;
                _gateHoldCounter = 0;
            }
        }
    }

    public void Reset()
    {
        lock (_bufferLock)
        {
            _writePos = 0;
            _readPos = 0;
            _availableFrames = 0;
            _isPrebuffering = true;
            _gateCurrentGain = _noiseGateEnabled ? 0.0f : 1.0f;
            _gateHoldCounter = 0;
            _hasResampleHistory = false;
            _resampleT = 2.0;
            _lastOutL = 0f;
            _lastOutR = 0f;
            _wasUnderflow = false;
            Volatile.Write(ref _currentPeakLevel, 0f);
            Array.Clear(_ringBuffer, 0, _ringBuffer.Length);
            Array.Clear(_historyL, 0, _historyL.Length);
            Array.Clear(_historyR, 0, _historyR.Length);
        }
    }

    public void AddRecordedBytes(byte[] rawBuffer, int offset, int count)
    {
        if (count <= 0) return;

        int bytesPerSample = _inputFormat.BitsPerSample / 8;
        if (bytesPerSample <= 0) bytesPerSample = 2;
        int frameSize = bytesPerSample * _inputChannels;
        int inputFrames = count / frameSize;
        if (inputFrames <= 0) return;

        bool isFloat = _inputFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (_inputFormat.Encoding == WaveFormatEncoding.Extensible && _inputFormat.BitsPerSample == 32);

        int generatedFrames = 0;
        float batchPeak = 0f;

        // --- デコードおよびリサンプリング処理（再生スレッドのブロッキングを防ぐため lock の外で実行） ---
        if (!_needsResampling)
        {
            if (_resampledOutL.Length < inputFrames)
            {
                int newCap = Math.Max(inputFrames * 2, 2048);
                _resampledOutL = new float[newCap];
                _resampledOutR = new float[newCap];
            }

            int ptr = offset;
            for (int i = 0; i < inputFrames; i++)
            {
                float left = 0f;
                float right = 0f;

                if (isFloat && bytesPerSample == 4)
                {
                    left = BinaryPrimitives.ReadSingleLittleEndian(rawBuffer.AsSpan(ptr));
                    right = _inputChannels > 1 ? BinaryPrimitives.ReadSingleLittleEndian(rawBuffer.AsSpan(ptr + 4)) : left;
                }
                else if (bytesPerSample == 2)
                {
                    short sLeft = BinaryPrimitives.ReadInt16LittleEndian(rawBuffer.AsSpan(ptr));
                    left = sLeft / 32768.0f;
                    if (_inputChannels > 1)
                    {
                        short sRight = BinaryPrimitives.ReadInt16LittleEndian(rawBuffer.AsSpan(ptr + 2));
                        right = sRight / 32768.0f;
                    }
                    else
                    {
                        right = left;
                    }
                }
                else if (bytesPerSample == 3)
                {
                    int valLeft = (rawBuffer[ptr] << 8) | (rawBuffer[ptr + 1] << 16) | (rawBuffer[ptr + 2] << 24);
                    left = valLeft / 2147483648.0f;
                    if (_inputChannels > 1)
                    {
                        int valRight = (rawBuffer[ptr + 3] << 8) | (rawBuffer[ptr + 4] << 16) | (rawBuffer[ptr + 5] << 24);
                        right = valRight / 2147483648.0f;
                    }
                    else
                    {
                        right = left;
                    }
                }
                ptr += frameSize;

                float absL = Math.Abs(left);
                float absR = Math.Abs(right);
                if (absL > batchPeak) batchPeak = absL;
                if (absR > batchPeak) batchPeak = absR;

                _resampledOutL[i] = left;
                _resampledOutR[i] = right;
            }
            generatedFrames = inputFrames;
        }
        else
        {
            int totalWorkFrames = 3 + inputFrames;
            if (_workBufferL.Length < totalWorkFrames)
            {
                int newCap = Math.Max(totalWorkFrames * 2, 2048);
                _workBufferL = new float[newCap];
                _workBufferR = new float[newCap];
            }

            if (_hasResampleHistory)
            {
                _workBufferL[0] = _historyL[0];
                _workBufferL[1] = _historyL[1];
                _workBufferL[2] = _historyL[2];
                _workBufferR[0] = _historyR[0];
                _workBufferR[1] = _historyR[1];
                _workBufferR[2] = _historyR[2];
            }

            int ptr = offset;
            for (int i = 0; i < inputFrames; i++)
            {
                float left = 0f;
                float right = 0f;

                if (isFloat && bytesPerSample == 4)
                {
                    left = BinaryPrimitives.ReadSingleLittleEndian(rawBuffer.AsSpan(ptr));
                    right = _inputChannels > 1 ? BinaryPrimitives.ReadSingleLittleEndian(rawBuffer.AsSpan(ptr + 4)) : left;
                }
                else if (bytesPerSample == 2)
                {
                    short sLeft = BinaryPrimitives.ReadInt16LittleEndian(rawBuffer.AsSpan(ptr));
                    left = sLeft / 32768.0f;
                    if (_inputChannels > 1)
                    {
                        short sRight = BinaryPrimitives.ReadInt16LittleEndian(rawBuffer.AsSpan(ptr + 2));
                        right = sRight / 32768.0f;
                    }
                    else
                    {
                        right = left;
                    }
                }
                else if (bytesPerSample == 3)
                {
                    int valLeft = (rawBuffer[ptr] << 8) | (rawBuffer[ptr + 1] << 16) | (rawBuffer[ptr + 2] << 24);
                    left = valLeft / 2147483648.0f;
                    if (_inputChannels > 1)
                    {
                        int valRight = (rawBuffer[ptr + 3] << 8) | (rawBuffer[ptr + 4] << 16) | (rawBuffer[ptr + 5] << 24);
                        right = valRight / 2147483648.0f;
                    }
                    else
                    {
                        right = left;
                    }
                }
                ptr += frameSize;

                float absL = Math.Abs(left);
                float absR = Math.Abs(right);
                if (absL > batchPeak) batchPeak = absL;
                if (absR > batchPeak) batchPeak = absR;

                _workBufferL[3 + i] = left;
                _workBufferR[3 + i] = right;
            }

            if (!_hasResampleHistory)
            {
                float initialL = _workBufferL[3];
                float initialR = _workBufferR[3];
                _workBufferL[0] = initialL;
                _workBufferL[1] = initialL;
                _workBufferL[2] = initialL;
                _workBufferR[0] = initialR;
                _workBufferR[1] = initialR;
                _workBufferR[2] = initialR;
                _hasResampleHistory = true;
                _resampleT = 2.0;
            }

            double t = _resampleT;
            double step = _resampleStep;
            int limitIdx = inputFrames;

            int estOutputFrames = (int)Math.Ceiling((limitIdx - t + 1) / step) + 8;
            if (_resampledOutL.Length < estOutputFrames)
            {
                int newCap = Math.Max(estOutputFrames * 2, 2048);
                _resampledOutL = new float[newCap];
                _resampledOutR = new float[newCap];
            }

            int outIdx = 0;
            while (true)
            {
                int idx = (int)t;
                if (idx > limitIdx) break;

                float frac = (float)(t - idx);
                float outL = InterpolateHermite(_workBufferL[idx - 1], _workBufferL[idx], _workBufferL[idx + 1], _workBufferL[idx + 2], frac);
                float outR = InterpolateHermite(_workBufferR[idx - 1], _workBufferR[idx], _workBufferR[idx + 1], _workBufferR[idx + 2], frac);

                _resampledOutL[outIdx] = Math.Clamp(outL, -1.0f, 1.0f);
                _resampledOutR[outIdx] = Math.Clamp(outR, -1.0f, 1.0f);
                outIdx++;

                t += step;
            }
            generatedFrames = outIdx;

            _resampleT = t - inputFrames;
            int lastIdx = 2 + inputFrames;
            _historyL[0] = _workBufferL[lastIdx - 2];
            _historyL[1] = _workBufferL[lastIdx - 1];
            _historyL[2] = _workBufferL[lastIdx];
            _historyR[0] = _workBufferR[lastIdx - 2];
            _historyR[1] = _workBufferR[lastIdx - 1];
            _historyR[2] = _workBufferR[lastIdx];
        }

        float prevPeak = Volatile.Read(ref _currentPeakLevel);
        float updatedPeak = Math.Clamp(Math.Max(batchPeak, prevPeak * 0.80f), 0f, 1f);
        Volatile.Write(ref _currentPeakLevel, updatedPeak);

        if (generatedFrames <= 0) return;

        // --- 極小時間のロック: 生成されたサンプルをリングバッファへコピー ---
        lock (_bufferLock)
        {
            for (int i = 0; i < generatedFrames; i++)
            {
                _ringBuffer[_writePos] = _resampledOutL[i];
                _ringBuffer[_writePos + 1] = _resampledOutR[i];
                _writePos = (_writePos + 2) % _ringCapacity;

                if (_availableFrames * 2 < _ringCapacity)
                {
                    _availableFrames++;
                }
                else
                {
                    _readPos = (_readPos + 2) % _ringCapacity;
                }
            }

            if (_isPrebuffering && _availableFrames >= _prebufferTargetFrames)
            {
                _isPrebuffering = false;
            }

            // 1. 無音または極小音量区間（batchPeak < 0.004）でのソフト収束:
            //    クロックドリフトや一時的な負荷で 14ms 超まで溜まった余剰遅延を、息継ぎの間に無ノイズで 8ms へ収束させる
            if (!_isPrebuffering && _availableFrames > _softTrimTriggerFrames && batchPeak < 0.004f)
            {
                TrimExcessFramesLocked(_softTrimTargetFrames);
            }

            // 2. ハードキャップ: 24ms を超える滞留は即座に 10ms へスキップ（先頭16サンプルをクロスフェードして段差除去）
            if (_availableFrames > _maxLatencyFrames)
            {
                TrimExcessFramesLocked(_hardTrimTargetFrames);
            }
        }
    }

    private void TrimExcessFramesLocked(int targetFrames)
    {
        if (_availableFrames <= targetFrames) return;

        int skip = _availableFrames - targetFrames;
        int prevPos = (_readPos - 2 + _ringCapacity) % _ringCapacity;
        float prevL = _ringBuffer[prevPos];
        float prevR = _ringBuffer[prevPos + 1];

        _readPos = (_readPos + skip * 2) % _ringCapacity;
        _availableFrames = targetFrames;

        int blendFrames = Math.Min(16, _availableFrames);
        int blendPos = _readPos;
        for (int b = 0; b < blendFrames; b++)
        {
            float ramp = (b + 1) / (float)blendFrames;
            _ringBuffer[blendPos] = prevL * (1f - ramp) + _ringBuffer[blendPos] * ramp;
            _ringBuffer[blendPos + 1] = prevR * (1f - ramp) + _ringBuffer[blendPos + 1] * ramp;
            blendPos = (blendPos + 2) % _ringCapacity;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static float InterpolateHermite(float y_prev, float y0, float y1, float y2, float t)
    {
        float c0 = y0;
        float c1 = 0.5f * (y1 - y_prev);
        float c2 = y_prev - 2.5f * y0 + 2.0f * y1 - 0.5f * y2;
        float c3 = 0.5f * (y2 - y_prev) + 1.5f * (y0 - y1);
        return ((c3 * t + c2) * t + c1) * t + c0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void WriteSampleToBuffer(byte[] buffer, int outByteIdx, float left, float right, int bytesPerSample)
    {
        if (_outputIsFloat && bytesPerSample == 4)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(outByteIdx), left);
            if (_outputChannels > 1)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(outByteIdx + 4), right);
            }
            for (int c = 2; c < _outputChannels; c++)
            {
                Array.Clear(buffer, outByteIdx + c * 4, 4);
            }
        }
        else if (bytesPerSample == 2)
        {
            short sLeft = (short)Math.Clamp((int)(left * 32767f), -32768, 32767);
            short sRight = (short)Math.Clamp((int)(right * 32767f), -32768, 32767);

            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(outByteIdx), sLeft);
            if (_outputChannels > 1)
            {
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(outByteIdx + 2), sRight);
            }
            for (int c = 2; c < _outputChannels; c++)
            {
                Array.Clear(buffer, outByteIdx + c * 2, 2);
            }
        }
        else if (bytesPerSample == 3)
        {
            int iLeft = Math.Clamp((int)(left * 8388607f), -8388608, 8388607);
            int iRight = Math.Clamp((int)(right * 8388607f), -8388608, 8388607);

            buffer[outByteIdx] = (byte)(iLeft & 0xFF);
            buffer[outByteIdx + 1] = (byte)((iLeft >> 8) & 0xFF);
            buffer[outByteIdx + 2] = (byte)((iLeft >> 16) & 0xFF);

            if (_outputChannels > 1)
            {
                buffer[outByteIdx + 3] = (byte)(iRight & 0xFF);
                buffer[outByteIdx + 4] = (byte)((iRight >> 8) & 0xFF);
                buffer[outByteIdx + 5] = (byte)((iRight >> 16) & 0xFF);
            }
            for (int c = 2; c < _outputChannels; c++)
            {
                Array.Clear(buffer, outByteIdx + c * 3, 3);
            }
        }
        else
        {
            int frameSize = bytesPerSample * _outputChannels;
            Array.Clear(buffer, outByteIdx, frameSize);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (EnableRealtimeThreadBoost && !_renderThreadBoosted)
        {
            _renderThreadBoosted = true;
            RealtimeAudioThreadHelper.BoostCurrentThread();
        }

        int bytesPerSample = _outputBitsPerSample / 8;
        if (bytesPerSample <= 0) bytesPerSample = 4;
        int frameSize = bytesPerSample * _outputChannels;
        int totalFramesRequested = count / frameSize;
        if (totalFramesRequested <= 0) return 0;

        float vol = Volume;

        lock (_bufferLock)
        {
            if (_isPrebuffering)
            {
                if (_availableFrames >= _prebufferTargetFrames)
                {
                    _isPrebuffering = false;
                }
                else
                {
                    // クッション蓄積待機中: 端数フレームを吸い出さずに無音（またはフェードアウト）を出力して安全マージンを確保
                    int outIdx = offset;
                    if (_lastOutL != 0f || _lastOutR != 0f)
                    {
                        int fadeFrames = Math.Min(16, totalFramesRequested);
                        for (int f = 0; f < fadeFrames; f++)
                        {
                            float ramp = (fadeFrames - 1 - f) / (float)fadeFrames;
                            WriteSampleToBuffer(buffer, outIdx, _lastOutL * ramp, _lastOutR * ramp, bytesPerSample);
                            outIdx += frameSize;
                        }
                        int remClear = totalFramesRequested - fadeFrames;
                        if (remClear > 0)
                        {
                            Array.Clear(buffer, outIdx, remClear * frameSize);
                        }
                        _lastOutL = 0f;
                        _lastOutR = 0f;
                    }
                    else
                    {
                        Array.Clear(buffer, offset, totalFramesRequested * frameSize);
                    }
                    _wasUnderflow = true;
                    return count;
                }
            }

            int framesToRead = Math.Min(totalFramesRequested, _availableFrames);
            int outByteIdx = offset;

            // アンダーラン直後からの復帰時は 16 サンプルでフェードインしてクリック音を防止
            bool needFadeIn = _wasUnderflow && framesToRead > 0;
            int fadeInFrames = Math.Min(16, framesToRead);

            for (int f = 0; f < framesToRead; f++)
            {
                float left = _ringBuffer[_readPos] * vol;
                float right = _ringBuffer[_readPos + 1] * vol;
                _readPos = (_readPos + 2) % _ringCapacity;

                if (_noiseGateEnabled)
                {
                    float maxAmp = Math.Max(Math.Abs(left), Math.Abs(right));
                    bool isOpen = _gateCurrentGain > 0.0001f || _gateHoldCounter > 0;
                    float activeThreshold = isOpen ? _gateCloseThreshold : _gateOpenThreshold;

                    if (maxAmp >= activeThreshold)
                    {
                        _gateHoldCounter = _holdFrames;
                        _gateCurrentGain = Math.Min(1.0f, _gateCurrentGain + _attackStep);
                    }
                    else if (_gateHoldCounter > 0)
                    {
                        _gateHoldCounter--;
                        if (_gateCurrentGain < 1.0f)
                        {
                            _gateCurrentGain = Math.Min(1.0f, _gateCurrentGain + _attackStep);
                        }
                    }
                    else
                    {
                        _gateCurrentGain = Math.Max(0.0f, _gateCurrentGain - _releaseStep);
                    }

                    left *= _gateCurrentGain;
                    right *= _gateCurrentGain;
                }

                if (needFadeIn && f < fadeInFrames)
                {
                    float ramp = (f + 1) / (float)fadeInFrames;
                    left *= ramp;
                    right *= ramp;
                }

                WriteSampleToBuffer(buffer, outByteIdx, left, right, bytesPerSample);
                outByteIdx += frameSize;

                _lastOutL = left;
                _lastOutR = right;
            }
            _availableFrames -= framesToRead;

            // マイクデータ不足（アンダーラン）時:
            // 突然の 0 切断を避け、直前のサンプルから 0 へ 16 サンプルでスムーズにフェードアウトし、
            // 次回周期での連続アンダーラン（0msマージン飢餓ループ）を防ぐためプリバッファ待機へ移行
            int remainingFrames = totalFramesRequested - framesToRead;
            if (remainingFrames > 0)
            {
                _wasUnderflow = true;
                _isPrebuffering = true;
                int fadeOutFrames = Math.Min(16, remainingFrames);
                for (int f = 0; f < fadeOutFrames; f++)
                {
                    float ramp = (fadeOutFrames - 1 - f) / (float)fadeOutFrames;
                    float fadeL = _lastOutL * ramp;
                    float fadeR = _lastOutR * ramp;
                    WriteSampleToBuffer(buffer, outByteIdx, fadeL, fadeR, bytesPerSample);
                    outByteIdx += frameSize;
                }

                int clearFrames = remainingFrames - fadeOutFrames;
                if (clearFrames > 0)
                {
                    Array.Clear(buffer, outByteIdx, clearFrames * frameSize);
                }
                _lastOutL = 0f;
                _lastOutR = 0f;
            }
            else
            {
                _wasUnderflow = false;
            }
        }

        return count;
    }
}
