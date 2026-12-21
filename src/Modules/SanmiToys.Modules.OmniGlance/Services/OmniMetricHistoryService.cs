using System;
using System.Collections.Generic;
using System.Linq;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Services;

/// <summary>
/// メトリクスの1時点の計測サンプルを表します。
/// </summary>
public readonly record struct MetricSample(DateTime TimestampUtc, double Value, bool IsCharging = false);

/// <summary>
/// グラフ描画用の1バー（時間区間）あたりの集計結果を表します。
/// </summary>
public readonly record struct MetricBarBucket(
    DateTime StartUtc,
    DateTime EndUtc,
    double? Value,
    double? MinValue,
    double? MaxValue,
    bool IsCharging,
    bool HasData);

/// <summary>
/// 指定時間ウィンドウ内のメトリクス統計値を表します。
/// </summary>
public readonly record struct MetricHistoryStats(
    double? Min,
    double? Avg,
    double? Max,
    double? Current,
    int SampleCount,
    bool AnyCharging);

/// <summary>
/// タスクトレイグラフ表示のために、温度・使用率・電力・各バッテリー残量の時系列履歴を
/// 軽量リングバッファとして記録・集計するサービス。
/// </summary>
public sealed class OmniMetricHistoryService
{
    /// <summary>
    /// 満杯時の要素シフト（O(N)）をゼロにする O(1) 循環リングバッファ。
    /// </summary>
    private sealed class MetricRingBuffer
    {
        private readonly MetricSample[] _buffer;
        private int _head;
        private int _count;

        public MetricRingBuffer(int capacity)
        {
            _buffer = new MetricSample[capacity];
        }

        public int Count => _count;

        public MetricSample Last => _buffer[(_head + _count - 1) % _buffer.Length];

        public void ReplaceLast(MetricSample sample)
        {
            _buffer[(_head + _count - 1) % _buffer.Length] = sample;
        }

        public void Add(MetricSample sample)
        {
            if (_count < _buffer.Length)
            {
                _buffer[(_head + _count) % _buffer.Length] = sample;
                _count++;
            }
            else
            {
                _buffer[_head] = sample;
                _head = (_head + 1) % _buffer.Length;
            }
        }

        public MetricSample GetAt(int logicalIndex)
        {
            return _buffer[(_head + logicalIndex) % _buffer.Length];
        }

        public MetricSample[] ToSnapshotArray()
        {
            var result = new MetricSample[_count];
            if (_count == 0) return result;

            int firstLen = Math.Min(_count, _buffer.Length - _head);
            Array.Copy(_buffer, _head, result, 0, firstLen);
            int remaining = _count - firstLen;
            if (remaining > 0)
            {
                Array.Copy(_buffer, 0, result, firstLen, remaining);
            }
            return result;
        }
    }

    private const int DefaultPerfCapacity = 2400;     // 1.5秒間隔で約1時間分
    private const int DefaultBatteryCapacity = 1440;  // 変化時または約1分間隔で最大24時間分
    private static readonly TimeSpan BatteryMinSampleInterval = TimeSpan.FromSeconds(45);

    private readonly object _lock = new();
    private readonly Dictionary<string, MetricRingBuffer> _series = new(StringComparer.Ordinal);
    private readonly int _perfCapacity;
    private readonly int _batteryCapacity;

    /// <summary>
    /// <see cref="OmniMetricHistoryService"/> を初期化します。
    /// </summary>
    /// <param name="perfCapacity">パフォーマンス指標の最大保持サンプル数</param>
    /// <param name="batteryCapacity">バッテリー指標の最大保持サンプル数</param>
    public OmniMetricHistoryService(int perfCapacity = DefaultPerfCapacity, int batteryCapacity = DefaultBatteryCapacity)
    {
        _perfCapacity = Math.Max(24, perfCapacity);
        _batteryCapacity = Math.Max(24, batteryCapacity);
    }

    /// <summary>
    /// 指定キーのメトリクスサンプルを記録します。
    /// </summary>
    /// <param name="metricKey">メトリクスキー（例: CpuTemp, Battery:&lt;id&gt;）</param>
    /// <param name="value">計測値</param>
    /// <param name="isCharging">充電中かどうか（バッテリー指標向け）</param>
    /// <param name="timestampUtc">計測時刻（UTC。省略時は現在時刻）</param>
    public void RecordSample(string metricKey, double value, bool isCharging = false, DateTime? timestampUtc = null)
    {
        if (string.IsNullOrWhiteSpace(metricKey) || double.IsNaN(value) || double.IsInfinity(value))
        {
            return;
        }

        DateTime ts = timestampUtc ?? DateTime.UtcNow;
        bool isBattery = metricKey.StartsWith(OmniTrayIconManager.KeyBatteryPrefix, StringComparison.Ordinal);
        int capacity = isBattery ? _batteryCapacity : _perfCapacity;

        lock (_lock)
        {
            if (!_series.TryGetValue(metricKey, out var ring))
            {
                ring = new MetricRingBuffer(capacity);
                _series[metricKey] = ring;
            }

            if (isBattery && ring.Count > 0)
            {
                var last = ring.Last;
                bool unchanged = Math.Abs(last.Value - value) < 0.01 && last.IsCharging == isCharging;
                if (unchanged && (ts - last.TimestampUtc) < BatteryMinSampleInterval && ring.Count >= 2)
                {
                    // 変化がない短間隔スキャンは最新タイムスタンプの更新のみ行い24時間履歴を長持ちさせる
                    ring.ReplaceLast(new MetricSample(ts, value, isCharging));
                    return;
                }
            }

            ring.Add(new MetricSample(ts, value, isCharging));
        }
    }

    /// <summary>
    /// パフォーマンス情報のスナップショットを全固定メトリクスとして一括記録します。
    /// </summary>
    public void RecordPerformanceSnapshot(SystemPerformanceInfo perf, DateTime? timestampUtc = null)
    {
        if (perf == null) return;
        DateTime ts = timestampUtc ?? DateTime.UtcNow;

        RecordSample(OmniTrayIconManager.KeyCpuUsage, perf.CpuUsage, false, ts);
        RecordSample(OmniTrayIconManager.KeyCpuTemp, perf.CpuTemperature, false, ts);
        RecordSample(OmniTrayIconManager.KeyGpuUsage, perf.GpuUsage, false, ts);
        RecordSample(OmniTrayIconManager.KeyGpuTemp, perf.GpuTemperature, false, ts);
        RecordSample(OmniTrayIconManager.KeyRamUsage, perf.RamUsage, false, ts);
        RecordSample(OmniTrayIconManager.KeyPowerUsage, perf.PowerUsageWatts, false, ts);
    }

    /// <summary>
    /// 接続中のバッテリーデバイス一覧のスナップショットを一括記録します。
    /// </summary>
    public void RecordBatterySnapshot(IEnumerable<DeviceBatteryInfo> devices, DateTime? timestampUtc = null)
    {
        if (devices == null) return;
        DateTime ts = timestampUtc ?? DateTime.UtcNow;

        foreach (var dev in devices)
        {
            if (dev == null || !dev.IsConnected || string.IsNullOrWhiteSpace(dev.Id)) continue;
            RecordSample(OmniTrayIconManager.KeyBatteryPrefix + dev.Id, dev.BatteryLevel, dev.IsCharging, ts);
        }
    }

    /// <summary>
    /// 指定キーの最新サンプルを取得します。
    /// </summary>
    public MetricSample? GetLatestSample(string metricKey)
    {
        if (string.IsNullOrWhiteSpace(metricKey)) return null;

        lock (_lock)
        {
            if (_series.TryGetValue(metricKey, out var ring) && ring.Count > 0)
            {
                return ring.Last;
            }
            return null;
        }
    }

    /// <summary>
    /// 指定ウィンドウを均等なバケット数に分割し、バーグラフ描画用の集計リストを返します。
    /// </summary>
    /// <param name="metricKey">メトリクスキー</param>
    /// <param name="window">表示する時間幅</param>
    /// <param name="bucketCount">バーの本数（デフォルト: 24）</param>
    /// <param name="carryForwardLastKnown">空きバケットで直前既知値を引き継ぐかどうか（バッテリー向け）</param>
    /// <param name="nowUtc">基準時刻（UTC。省略時は現在時刻）</param>
    /// <returns>時系列昇順のバケット配列</returns>
    public IReadOnlyList<MetricBarBucket> GetBuckets(
        string metricKey,
        TimeSpan window,
        int bucketCount = 24,
        bool carryForwardLastKnown = false,
        DateTime? nowUtc = null)
    {
        bucketCount = Math.Clamp(bucketCount, 4, 60);
        if (window <= TimeSpan.Zero) window = TimeSpan.FromMinutes(1);

        DateTime end = nowUtc ?? DateTime.UtcNow;
        DateTime start = end - window;
        double bucketTicks = window.Ticks / (double)bucketCount;

        MetricSample[]? snapshot;
        lock (_lock)
        {
            if (!_series.TryGetValue(metricKey, out var ring) || ring.Count == 0)
            {
                snapshot = null;
            }
            else
            {
                snapshot = ring.ToSnapshotArray();
            }
        }

        var result = new MetricBarBucket[bucketCount];
        if (snapshot == null || snapshot.Length == 0)
        {
            for (int i = 0; i < bucketCount; i++)
            {
                var bStart = new DateTime(start.Ticks + (long)(i * bucketTicks), DateTimeKind.Utc);
                var bEnd = new DateTime(start.Ticks + (long)((i + 1) * bucketTicks), DateTimeKind.Utc);
                result[i] = new MetricBarBucket(bStart, bEnd, null, null, null, false, false);
            }
            return result;
        }

        // 各バケットにサンプルを集約
        var sums = new double[bucketCount];
        var mins = new double[bucketCount];
        var maxs = new double[bucketCount];
        var counts = new int[bucketCount];
        var charging = new bool[bucketCount];
        var lastValInBucket = new double[bucketCount];

        MetricSample? lastBeforeWindow = null;

        foreach (var s in snapshot)
        {
            if (s.TimestampUtc < start)
            {
                lastBeforeWindow = s;
                continue;
            }
            if (s.TimestampUtc > end)
            {
                continue;
            }

            int idx = (int)((s.TimestampUtc.Ticks - start.Ticks) / bucketTicks);
            if (idx >= bucketCount) idx = bucketCount - 1;
            if (idx < 0) idx = 0;

            if (counts[idx] == 0)
            {
                mins[idx] = s.Value;
                maxs[idx] = s.Value;
            }
            else
            {
                if (s.Value < mins[idx]) mins[idx] = s.Value;
                if (s.Value > maxs[idx]) maxs[idx] = s.Value;
            }

            sums[idx] += s.Value;
            counts[idx]++;
            lastValInBucket[idx] = s.Value;
            if (s.IsCharging) charging[idx] = true;
        }

        MetricSample? carrySample = lastBeforeWindow;
        bool isBattery = metricKey.StartsWith(OmniTrayIconManager.KeyBatteryPrefix, StringComparison.Ordinal);

        for (int i = 0; i < bucketCount; i++)
        {
            var bStart = new DateTime(start.Ticks + (long)(i * bucketTicks), DateTimeKind.Utc);
            var bEnd = new DateTime(start.Ticks + (long)((i + 1) * bucketTicks), DateTimeKind.Utc);

            if (counts[i] > 0)
            {
                double val = isBattery ? lastValInBucket[i] : sums[i] / counts[i];
                result[i] = new MetricBarBucket(bStart, bEnd, val, mins[i], maxs[i], charging[i], true);
                carrySample = new MetricSample(bEnd, val, charging[i]);
            }
            else if (carryForwardLastKnown && carrySample.HasValue)
            {
                var c = carrySample.Value;
                result[i] = new MetricBarBucket(bStart, bEnd, c.Value, c.Value, c.Value, c.IsCharging, true);
            }
            else
            {
                result[i] = new MetricBarBucket(bStart, bEnd, null, null, null, false, false);
            }
        }

        return result;
    }

    /// <summary>
    /// 指定ウィンドウ内の統計情報（最小・平均・最大・最新値）を算出します。
    /// </summary>
    public MetricHistoryStats GetStats(string metricKey, TimeSpan window, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(metricKey))
        {
            return new MetricHistoryStats(null, null, null, null, 0, false);
        }

        DateTime end = nowUtc ?? DateTime.UtcNow;
        DateTime start = end - (window > TimeSpan.Zero ? window : TimeSpan.FromMinutes(1));

        lock (_lock)
        {
            if (!_series.TryGetValue(metricKey, out var ring) || ring.Count == 0)
            {
                return new MetricHistoryStats(null, null, null, null, 0, false);
            }

            double min = double.MaxValue;
            double max = double.MinValue;
            double sum = 0;
            int count = 0;
            bool anyCharging = false;
            double? current = null;

            int ringCount = ring.Count;
            for (int i = 0; i < ringCount; i++)
            {
                var s = ring.GetAt(i);
                if (s.TimestampUtc < start || s.TimestampUtc > end) continue;
                if (s.Value < min) min = s.Value;
                if (s.Value > max) max = s.Value;
                sum += s.Value;
                count++;
                current = s.Value;
                if (s.IsCharging) anyCharging = true;
            }

            if (count == 0)
            {
                var last = ring.Last;
                return new MetricHistoryStats(last.Value, last.Value, last.Value, last.Value, 1, last.IsCharging);
            }

            return new MetricHistoryStats(min, sum / count, max, current, count, anyCharging);
        }
    }
}
