using System;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SanmiToys.Core;
using SanmiToys.Core.Helpers;

namespace SanmiToys.Modules.OmniGlance.Services;

/// <summary>
/// Windows 標準の「アラーム＆クロック」アプリのアラームおよびタイマーの稼働状態を監視・検出するサービス。
/// </summary>
public class AlarmTimerService : IDisposable
{
    private static readonly Lazy<AlarmTimerService> _instance = new(() => new AlarmTimerService());
    public static AlarmTimerService Instance => _instance.Value;

    private readonly object _lock = new();
    private System.Threading.Timer? _pollTimer;
    private FileSystemWatcher? _watcher;
    private bool _isActive;
    private bool _isMonitoringEnabled = true;
    private DateTime _lastKnownWriteUtc = DateTime.MinValue;
    private bool _hasCheckedOnce;
    private bool _disposed;

    /// <summary>
    /// アラームまたはタイマーが現在設定・稼働中であるかどうか。
    /// </summary>
    public bool IsActive
    {
        get
        {
            lock (_lock) return _isActive;
        }
        private set
        {
            bool changed = false;
            lock (_lock)
            {
                if (_isActive != value)
                {
                    _isActive = value;
                    changed = true;
                }
            }
            if (changed)
            {
                ActiveStateChanged?.Invoke(value);
            }
        }
    }

    /// <summary>
    /// 稼働状態が変化した際に発火するイベント。
    /// </summary>
    public event Action<bool>? ActiveStateChanged;

    public AlarmTimerService()
    {
        // 初回チェック（非同期でUIスレッドをブロックしない）
        System.Threading.Tasks.Task.Run(UpdateState);

        // FileSystemWatcher による変更検知
        SetupWatcher();

        // 30秒ごとのフォールバックポーリング（FileSystemWatcher漏れ対策・更新時刻変化時のみハイブ読込）
        _pollTimer = new System.Threading.Timer(_ => UpdateState(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// アラーム・タイマー監視の有効/無効を切り替えます（OmniGlance非アクティブ時のアイドルI/Oを完全停止）。
    /// </summary>
    public void SetMonitoringEnabled(bool enabled)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (_isMonitoringEnabled == enabled) return;
            _isMonitoringEnabled = enabled;
            if (_watcher != null)
            {
                try { _watcher.EnableRaisingEvents = enabled; } catch { }
            }
            _pollTimer?.Change(
                enabled ? TimeSpan.FromSeconds(30) : System.Threading.Timeout.InfiniteTimeSpan,
                enabled ? TimeSpan.FromSeconds(30) : System.Threading.Timeout.InfiniteTimeSpan);
        }

        if (enabled)
        {
            System.Threading.Tasks.Task.Run(() => UpdateState(force: true));
        }
    }

    private void SetupWatcher()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string settingsDir = Path.Combine(appData, @"Packages\Microsoft.WindowsAlarms_8wekyb3d8bbwe\Settings");
            if (Directory.Exists(settingsDir))
            {
                _watcher = new FileSystemWatcher(settingsDir)
                {
                    Filter = "settings.dat*",
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };

                _watcher.Changed += OnSettingsFileChanged;
                _watcher.Created += OnSettingsFileChanged;
                _watcher.Renamed += (s, e) => UpdateState();
            }
        }
        catch
        {
            // Watcher設定に失敗してもタイマーポーリングでカバー
        }
    }

    private void OnSettingsFileChanged(object sender, FileSystemEventArgs e)
    {
        // 書き込み完了を少し待ってから判定
        System.Threading.Tasks.Task.Delay(300).ContinueWith(_ => UpdateState(force: true));
    }

    /// <summary>
    /// 現在のアラームおよびタイマーの状態を再確認して更新します。
    /// </summary>
    public void UpdateState() => UpdateState(force: false);

    private void UpdateState(bool force)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (!_isMonitoringEnabled) return;
        }

        try
        {
            string settingsPath = GetAlarmSettingsPath();
            if (!File.Exists(settingsPath))
            {
                _hasCheckedOnce = true;
                _lastKnownWriteUtc = DateTime.MinValue;
                IsActive = false;
                return;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(settingsPath);
            if (!force && _hasCheckedOnce && writeUtc == _lastKnownWriteUtc)
            {
                // ファイルに変化がなければ重い RegLoadAppKey (ハイブマウント) をスキップ
                return;
            }

            _lastKnownWriteUtc = writeUtc;
            _hasCheckedOnce = true;
            bool active = CheckActiveAlarmsOrTimers();
            IsActive = active;
        }
        catch
        {
            // 競合等が発生した場合は無視
        }
    }

    private static string GetAlarmSettingsPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, @"Packages\Microsoft.WindowsAlarms_8wekyb3d8bbwe\Settings\settings.dat");
    }

    /// <summary>
    /// Windows クロックアプリの settings.dat からアクティブなアラームまたはタイマーが存在するかを判定します。
    /// </summary>
    public static bool CheckActiveAlarmsOrTimers()
    {
        try
        {
            string settingsPath = GetAlarmSettingsPath();
            if (!File.Exists(settingsPath)) return false;

            if (NativeMethods.RegLoadAppKey(settingsPath, out var root, NativeMethods.KEY_READ, 0, 0) != 0)
                return false;

            using (root)
            {
                if (HasActiveAlarm(root)) return true;
                if (HasActiveTimer(root)) return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    private static bool HasActiveAlarm(SafeRegistryHandle root)
    {
        if (NativeMethods.RegOpenKeyEx(root, @"LocalState\Alarms", 0, NativeMethods.KEY_READ, out var alarmsKey) != 0)
            return false;

        using (alarmsKey)
        {
            int index = 0;
            byte[] isEnabledPattern = Encoding.Unicode.GetBytes("IsEnabled\0");

            while (true)
            {
                var nameBuf = new StringBuilder(256);
                int nameLen = nameBuf.Capacity;
                int type, size = 0;
                if (NativeMethods.RegEnumValue(alarmsKey, index, nameBuf, ref nameLen, IntPtr.Zero, out type, null, ref size) != 0)
                    break;

                if (size > 0)
                {
                    byte[] data = new byte[size];
                    if (NativeMethods.RegEnumValue(alarmsKey, index, nameBuf, ref nameLen, IntPtr.Zero, out type, data, ref size) == 0)
                    {
                        int pIdx = IndexOfSequence(data, isEnabledPattern);
                        if (pIdx >= 0)
                        {
                            int valIdx = pIdx + isEnabledPattern.Length;
                            if (valIdx + 4 <= data.Length)
                            {
                                int val = BitConverter.ToInt32(data, valIdx);
                                if (val != 0) return true;
                            }
                        }
                    }
                }
                index++;
            }
        }
        return false;
    }

    private static bool HasActiveTimer(SafeRegistryHandle root)
    {
        if (NativeMethods.RegOpenKeyEx(root, @"LocalState\Timers", 0, NativeMethods.KEY_READ, out var timersKey) != 0)
            return false;

        using (timersKey)
        {
            int index = 0;
            while (true)
            {
                var nameBuf = new StringBuilder(256);
                int nameLen = nameBuf.Capacity;
                int type, size = 0;
                if (NativeMethods.RegEnumValue(timersKey, index, nameBuf, ref nameLen, IntPtr.Zero, out type, null, ref size) != 0)
                    break;

                if (size > 0)
                {
                    byte[] data = new byte[size];
                    if (NativeMethods.RegEnumValue(timersKey, index, nameBuf, ref nameLen, IntPtr.Zero, out type, data, ref size) == 0)
                    {
                        for (int i = 0; i < data.Length; i++)
                        {
                            if (data[i] != 0) return true;
                        }
                    }
                }
                index++;
            }
        }
        return false;
    }

    private static int IndexOfSequence(byte[] buffer, byte[] pattern)
    {
        for (int i = 0; i <= buffer.Length - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (buffer[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _pollTimer?.Dispose();
        _pollTimer = null;

        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
