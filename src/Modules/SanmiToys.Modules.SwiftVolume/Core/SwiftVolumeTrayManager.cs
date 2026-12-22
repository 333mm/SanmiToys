using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using H.NotifyIcon;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SwiftVolume.Core;
using SanmiToys.Modules.SwiftVolume.Helpers;
using SanmiToys.Modules.SwiftVolume.Models;
using SanmiToys.Modules.SwiftVolume.Views;
using Application = System.Windows.Application;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Separator = System.Windows.Controls.Separator;

namespace SanmiToys.Modules.SwiftVolume.Core;

public class SwiftVolumeTrayManager : IDisposable
{
    private readonly Func<SwiftVolumeSettings> _settingsAccessor;
    private readonly Action _openSettingsAction;
    private readonly Action<float, bool>? _onVolumeChanged;

    private readonly Action<string, bool>? _onDeviceSwitched;
    private readonly Action<string, bool>? _onDeviceSwitching;
    private readonly Action<bool>? _onMicMuteChanged;
    private readonly DeviceEnumerationService _deviceService = new();
    private TaskbarIcon? _speakerIcon;
    private TaskbarIcon? _micIcon;
    private ContextMenu? _openTrayMenu;
    private readonly Func<MixerWindow>? _mixerWindowAccessor;
    private MixerWindow? _mixerWindow;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _micPollTimer;
    private int _isPolling = 0;
    private int _appVolumeScanInProgress;
    private int _isMicPolling = 0;
    private readonly MeteringService _meteringService = new();

    private float _lastSpeakerVol = -1f;
    private bool _lastSpeakerMuted = false;
    private string _currentMicIconKey = "";
    private bool _lastMicMuted = false;
    private bool _lastMicActive = false;
    private bool _hasInitializedMicState = false;
    private long _lastMicActiveTicks = 0;
    private long _lastExplicitUpdateTicks = 0;
    private long _lastExplicitMicMuteTicks = 0;
    private long _explicitMicMuteGeneration = 0;
    private const long MIC_MUTE_POLL_GRACE_MS = 1500;
    private const long NOTIFICATION_DEBOUNCE_TICKS = TimeSpan.TicksPerMillisecond * 400; // 400ms
    private bool _powerEventsSubscribed;
    private volatile bool _isStarted = false;
    private volatile bool _isSuspended = false;
    private long _restoringUntilTicks = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(5).Ticks;
    private List<SafeDeviceInfo> _cachedInputDevices = new();
    private List<SafeDeviceInfo> _cachedOutputDevices = new();
    private volatile string _cachedActiveOutputId = "";
    private volatile string _cachedActiveInputId = "";
    private volatile string _cachedDefaultDeviceName = "";
    private volatile string? _cachedFxActiveId;
    private volatile string? _cachedFxActiveName;
    private System.Drawing.Icon? _currentSpeakerDrawingIcon;
    private System.Drawing.Icon? _currentMicDrawingIcon;
    private System.IO.FileSystemWatcher? _fxSoundWatcher;
    private string? _lastFxSoundOutputId;
    private string? _lastFxSoundOutputName;
    private int _isApplyingFxSoundChange = 0;

    public static readonly Guid SpeakerTrayIconGuid = new("8A426B9C-7F12-4DF6-9B37-123456789ABC");
    public static readonly Guid MicTrayIconGuid = new("C5B8B77E-9721-4E11-9CF4-21950F8559D2");

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect([In] ref NOTIFYICONIDENTIFIER identifier, [Out] out RECT iconLocation);

    private long _lastSpeakerMouseMoveTick = 0;
    private int _lastSpeakerMouseX = 0;
    private int _lastSpeakerMouseY = 0;
    private readonly Action<float, bool> _masterVolumeChangedHandler;
    private readonly Action _defaultDeviceChangedHandler;
    private readonly Action<bool> _inputMuteChangedHandler;

    public SwiftVolumeTrayManager(Func<SwiftVolumeSettings> settingsAccessor, Action openSettingsAction, Action<float, bool>? onVolumeChanged = null, Action<string, bool>? onDeviceSwitched = null, Action<bool>? onMicMuteChanged = null, Action<string, bool>? onDeviceSwitching = null, Func<MixerWindow>? mixerWindowAccessor = null)
    {
        _settingsAccessor = settingsAccessor;
        _openSettingsAction = openSettingsAction;
        _onVolumeChanged = onVolumeChanged;
        _onDeviceSwitched = onDeviceSwitched;
        _onMicMuteChanged = onMicMuteChanged;
        _onDeviceSwitching = onDeviceSwitching;
        _mixerWindowAccessor = mixerWindowAccessor;

        _masterVolumeChangedHandler = (vol, muted) =>
        {
            // 明示的更新後の一定時間内は、通知コールバックによる更新を抑制
            // (ToggleMute直後の古い通知による上書きを防止)
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastExplicitUpdateTicks) < NOTIFICATION_DEBOUNCE_TICKS)
                return;
            Application.Current?.Dispatcher.InvokeAsync(() => UpdateIcons(vol, muted, true));

            // 音量復元ガード期間外であれば、ユーザーによる音量変更を保存
            if (DateTime.UtcNow.Ticks >= Interlocked.Read(ref _restoringUntilTicks))
            {
                SaveCurrentDeviceVolumeDebounced(vol);
            }
        };
        AudioDeviceHelper.MasterVolumeChanged += _masterVolumeChangedHandler;

        _defaultDeviceChangedHandler = () =>
        {
            try
            {
                _meteringService.InvalidateCache();
            }
            catch { }

            try
            {
                string devName = AudioDeviceHelper.GetDefaultDeviceName();
                if (!string.IsNullOrEmpty(devName))
                {
                    string key = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(devName);
                    var settings = _settingsAccessor();
                    if (settings.DeviceMasterVolumes.TryGetValue(key, out float savedVol) ||
                        (settings.DeviceMasterVolumes.TryGetValue(devName, out savedVol) && savedVol < 0.99f))
                    {
                        // 復元ガードを設定し、フェードインで滑らかに音量復元
                        _ = Task.Run(async () =>
                        {
                            Interlocked.Exchange(ref _restoringUntilTicks, DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(1500).Ticks);
                            await AudioDeviceHelper.FadeInMasterVolumeAsync(savedVol * 100f, durationMs: 120, onStep: vol =>
                            {
                                UpdateIcons(vol, false, true);
                                _onVolumeChanged?.Invoke(vol, false);
                            });
                            SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"Restored volume for '{key}': {savedVol * 100f:F0}%");
                        });
                    }
                    else
                    {
                        settings.DeviceMasterVolumes[key] = AudioDeviceHelper.GetMasterVolume() / 100f;
                        SwiftVolumeSettingsHelper.SaveSettingsDebounced(settings);
                    }
                }
            }
            catch (Exception ex)
            {
                SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"Error in DefaultDeviceChanged volume restore: {ex.Message}");
            }

            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                _lastSpeakerVol = -1f;
                _currentIconKey = "";
                _currentMicIconKey = "";
                UpdateIcons(force: true);
                UpdateMicIcon(force: true);
            });
            _ = RefreshCachedDevicesAsync();
            ApplyAllAppVolumesAsync();
        };
        AudioDeviceHelper.DefaultDeviceChanged += _defaultDeviceChangedHandler;

        _inputMuteChangedHandler = isMuted =>
        {
            if (_isSuspended) return;
            if ((Environment.TickCount64 - Interlocked.Read(ref _lastExplicitMicMuteTicks)) < MIC_MUTE_POLL_GRACE_MS)
            {
                return;
            }
            Application.Current?.Dispatcher.InvokeAsync(() => UpdateMicIcon(isMuted, false, false));
        };
        AudioDeviceHelper.InputMuteChanged += _inputMuteChangedHandler;

        // フェイルセーフ用ポーリング
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pollTimer.Tick += (s, e) => PollAudioStateAsync();

        // マイク発光検知用ポーリング（EnableMicGlow 有効かつ非ミュート時のみ稼働）
        _micPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _micPollTimer.Tick += (s, e) => PollMicAudioStateAsync();

        StartFxSoundWatcher();
    }

    private void StartFxSoundWatcher()
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FxSound");
            if (System.IO.Directory.Exists(dir))
            {
                _fxSoundWatcher = new System.IO.FileSystemWatcher(dir, "FxSound.settings")
                {
                    NotifyFilter = System.IO.NotifyFilters.LastWrite | System.IO.NotifyFilters.FileName | System.IO.NotifyFilters.Size,
                    EnableRaisingEvents = true
                };

                void OnWatcherTriggered(object s, FileSystemEventArgs e)
                {
                    _ = ApplyFxSoundDeviceChangeAsync();
                }

                _fxSoundWatcher.Changed += OnWatcherTriggered;
                _fxSoundWatcher.Created += OnWatcherTriggered;
                _fxSoundWatcher.Renamed += (s, e) => OnWatcherTriggered(s, e);
            }
        }
        catch { }
    }

    private void SaveCurrentDeviceVolumeDebounced(float volPercent)
    {
        try
        {
            string defName = AudioDeviceHelper.GetDefaultDeviceName();
            if (string.IsNullOrEmpty(defName)) return;

            var settings = _settingsAccessor();
            float volRatio = Math.Clamp(volPercent / 100f, 0f, 1f);

            // 1. 実効キー (例: "FxSound [Speakers (Realtek)]" または "Speakers (Realtek)")
            string effKey = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(defName);
            settings.DeviceMasterVolumes[effKey] = volRatio;

            // 2. FxSound の場合、裏デバイス名単体キーにも保存
            if (defName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
            {
                var (_, fxDevName) = AudioDeviceHelper.GetFxSoundOutputDevice();
                if (!string.IsNullOrEmpty(fxDevName))
                {
                    settings.DeviceMasterVolumes[fxDevName] = volRatio;
                }
            }
            else
            {
                settings.DeviceMasterVolumes[defName] = volRatio;
            }

            SwiftVolumeSettingsHelper.SaveSettingsDebounced(settings);
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"SaveCurrentDeviceVolumeDebounced error: {ex.Message}");
        }
    }

    private async Task ApplyFxSoundDeviceChangeAsync(bool force = false)
    {
        if (Interlocked.CompareExchange(ref _isApplyingFxSoundChange, 1, 0) != 0) return;
        try
        {
            // FxSound の設定変更を最小限のリトライで最速読み取り（待機時間ゼロ）
            string? newFxId = null;
            string? newFxName = null;
            for (int i = 0; i < 3; i++)
            {
                var (id, name) = AudioDeviceHelper.GetFxSoundOutputDevice();
                if (!string.IsNullOrEmpty(id) || !string.IsNullOrEmpty(name))
                {
                    newFxId = id;
                    newFxName = name;
                    break;
                }
                await Task.Delay(10);
            }

            if (string.IsNullOrEmpty(newFxId) && string.IsNullOrEmpty(newFxName))
            {
                return;
            }

            string defName = AudioDeviceHelper.GetDefaultDeviceName();
            if (!defName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // デバイスに変更があったか確認（force でなければ同デバイスへの重複処理をスキップ）
            if (!force &&
                string.Equals(_lastFxSoundOutputId, newFxId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_lastFxSoundOutputName, newFxName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _lastFxSoundOutputId = newFxId;
            _lastFxSoundOutputName = newFxName;

            // 1. デバイス変更を検知したら直ちに「切り替え中HUD表示」＆「音量フェードアウト」
            _onDeviceSwitching?.Invoke(newFxName ?? "Speaker", false);

            // 復元ガードを設定（フェードアウト〜フェードイン中の誤上書きを完全防止）
            Interlocked.Exchange(ref _restoringUntilTicks, DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(3000).Ticks);

            // 音量を素早くフェードアウト（約70ms）
            await AudioDeviceHelper.FadeOutMasterVolumeAsync(durationMs: 70);

            // 2. 完了を待つ（裏デバイスの確定、移行先音量の特定、裏デバイスへの適用）
            var settings = _settingsAccessor();
            float targetVol = -1f;

            // 最速照合: 保存音量をチェック
            string effKey = !string.IsNullOrEmpty(newFxName) ? $"{defName} [{newFxName}]" : AudioDeviceHelper.GetEffectiveDeviceVolumeKey(defName);
            if (settings.DeviceMasterVolumes.TryGetValue(effKey, out float savedEffVol))
            {
                targetVol = savedEffVol * 100f;
            }
            else if (!string.IsNullOrEmpty(newFxName) && settings.DeviceMasterVolumes.TryGetValue(newFxName, out float savedDevVol))
            {
                targetVol = savedDevVol * 100f;
            }

            // 保存音量がない場合は実音量をチェック（FxSoundが切り替え完了するまで最大3回リトライ）
            if (targetVol < 0)
            {
                for (int r = 0; r < 3; r++)
                {
                    var directVol = AudioDeviceHelper.GetDeviceVolumeDirect(newFxId, newFxName);
                    if (directVol.HasValue && directVol.Value >= 0)
                    {
                        targetVol = directVol.Value;
                        break;
                    }
                    await Task.Delay(30);
                }
            }

            if (targetVol < 0)
            {
                var outs = _deviceService.GetSafeOutputDevices();
                var matched = outs.FirstOrDefault(d =>
                    (!string.IsNullOrEmpty(newFxId) && d.Id.Equals(newFxId, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(newFxName) && d.Name.Contains(newFxName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(newFxName) && newFxName.Contains(d.Name, StringComparison.OrdinalIgnoreCase)));
                if (matched != null)
                {
                    targetVol = matched.Volume * 100f;
                }
            }

            // 万一音量が特定できない場合は安全な 50%
            if (targetVol < 0)
            {
                targetVol = 50f;
            }

            // 新裏デバイス自体に音量を適用
            if (!string.IsNullOrEmpty(newFxId))
            {
                _deviceService.SetDeviceVolumeDirect(newFxId, targetVol);
            }
            else
            {
                var outs = _deviceService.GetSafeOutputDevices();
                var targetDevice = outs.FirstOrDefault(d =>
                    (!string.IsNullOrEmpty(newFxName) && d.Name.Contains(newFxName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(newFxName) && newFxName.Contains(d.Name, StringComparison.OrdinalIgnoreCase)));
                if (targetDevice != null)
                {
                    _deviceService.SetDeviceVolumeDirect(targetDevice.Id, targetVol);
                }
            }

            // 設定へ同期保存
            settings.DeviceMasterVolumes[effKey] = targetVol / 100f;
            if (!string.IsNullOrEmpty(newFxName))
            {
                settings.DeviceMasterVolumes[newFxName] = targetVol / 100f;
            }
            SwiftVolumeSettingsHelper.SaveSettingsDebounced(settings);

            // 3. 切り替え先の音量へスムーズにフェードイン適用（HUD表示も同時に更新）
            await AudioDeviceHelper.FadeInMasterVolumeAsync(targetVol, durationMs: 120, onStep: vol =>
            {
                UpdateIcons(vol, false, true);
                _onVolumeChanged?.Invoke(vol, false);
            });

            // 4. MixerWindow が開いていれば UI も再描画・同期
            if (_mixerWindow != null)
            {
                _ = _mixerWindow.Dispatcher.InvokeAsync(() =>
                {
                    if (_mixerWindow.IsVisible)
                    {
                        _mixerWindow.RefreshDataAsync();
                    }
                });
            }

            ApplyAllAppVolumesAsync();
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"ApplyFxSoundDeviceChange error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isApplyingFxSoundChange, 0);
        }
    }

    private void SubscribePowerEvents()
    {
        if (_powerEventsSubscribed) return;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _powerEventsSubscribed = true;
    }

    private void UnsubscribePowerEvents()
    {
        if (!_powerEventsSubscribed) return;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _powerEventsSubscribed = false;
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            _isSuspended = true;
            _pollTimer.Stop();
            _micPollTimer.Stop();
            SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", "System suspending: paused audio polling and COM access");
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", "System resuming: scheduling safe COM reinitialization");
            // スリープ復帰後: Windows Audio サービスとドライバが安定するまで待機してから安全に再初期化
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000); // デバイスとAudioSrvが安定するまで十分に待機
                _isSuspended = false;

                try
                {
                    AudioDeviceHelper.Reinitialize();
                }
                catch (Exception ex)
                {
                    SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"Reinitialize error on resume: {ex.Message}");
                }

                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    _lastSpeakerVol = -1f;
                    _currentIconKey = "";
                    _currentMicIconKey = "";
                    UpdateIcons(force: true);
                    UpdateMicIcon(force: true);
                    _pollTimer.Start();
                    SyncMicPollTimerState();
                });

                RestoreAllDeviceVolumesAsync();
                ApplyAllAppVolumesAsync();
            });
        }
    }

    private void PollAudioStateAsync()
    {
        if (_isSuspended) return;

        // 先行するポーリングが実行中の場合は多重実行せずスキップ（スレッドプール滞留・フリーズを防止）
        if (Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            if (_isSuspended)
            {
                Interlocked.Exchange(ref _isPolling, 0);
                return;
            }

            try
            {
                float vol = AudioDeviceHelper.GetMasterVolume();
                bool muted = AudioDeviceHelper.GetIsMuted();
                Application.Current?.Dispatcher.InvokeAsync(() => UpdateIcons(vol, muted, false));

                // マイクミュート状態の低頻度フェイルセーフ同期（キャッシュ済みエンドポイント参照のため COM 生成ゼロ）
                var settings = _settingsAccessor();
                if (settings.ShowMicTrayIcon
                    && (Environment.TickCount64 - Interlocked.Read(ref _lastExplicitMicMuteTicks)) >= MIC_MUTE_POLL_GRACE_MS)
                {
                    bool micMuted = AudioDeviceHelper.GetIsInputMuted();
                    if (!_hasInitializedMicState || micMuted != _lastMicMuted)
                    {
                        Application.Current?.Dispatcher.InvokeAsync(() => UpdateMicIcon(micMuted, false, false));
                    }
                }

                // FxSound を既定で使用中の場合、出力先裏デバイスの変化を常時二重検知
                string defName = AudioDeviceHelper.GetDefaultDeviceName();
                if (defName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
                {
                    var (currFxId, currFxName) = AudioDeviceHelper.GetFxSoundOutputDevice();
                    if (!string.IsNullOrEmpty(currFxId) &&
                        (!string.Equals(_lastFxSoundOutputId, currFxId, StringComparison.OrdinalIgnoreCase) ||
                         !string.Equals(_lastFxSoundOutputName, currFxName, StringComparison.OrdinalIgnoreCase)))
                    {
                        _ = ApplyFxSoundDeviceChangeAsync();
                    }
                }

                ScanAppVolumes(resetExcluded: false);
            }
            catch (Exception ex)
            {
                SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"PollAudioState error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _isPolling, 0);
            }
        });
    }

    /// <summary>
    /// マイク発光検知用 250ms タイマーを稼働させるべきかどうかを判定します。
    /// 発光機能 OFF またはマイクミュート中は完全停止し、不要なバックグラウンド起床をゼロにします。
    /// </summary>
    internal static bool ShouldRunMicGlowPollTimer(bool isStarted, bool isSuspended, bool showMicTrayIcon, bool enableMicGlow, bool isMicMuted)
    {
        return isStarted && !isSuspended && showMicTrayIcon && enableMicGlow && !isMicMuted;
    }

    private void SyncMicPollTimerState()
    {
        var settings = _settingsAccessor();
        bool shouldRun = ShouldRunMicGlowPollTimer(_isStarted, _isSuspended, settings.ShowMicTrayIcon, settings.EnableMicGlow, _lastMicMuted);
        if (shouldRun)
        {
            if (!_micPollTimer.IsEnabled) _micPollTimer.Start();
        }
        else
        {
            if (_micPollTimer.IsEnabled) _micPollTimer.Stop();
        }
    }

    private void PollMicAudioStateAsync()
    {
        if (_isSuspended) return;
        var settings = _settingsAccessor();
        if (!ShouldRunMicGlowPollTimer(_isStarted, _isSuspended, settings.ShowMicTrayIcon, settings.EnableMicGlow, _lastMicMuted))
        {
            _micPollTimer.Stop();
            return;
        }

        if (Interlocked.CompareExchange(ref _isMicPolling, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            if (_isSuspended)
            {
                Interlocked.Exchange(ref _isMicPolling, 0);
                return;
            }

            try
            {
                long genBeforePoll = Interlocked.Read(ref _explicitMicMuteGeneration);
                bool isMuted = _lastMicMuted;

                float peak = 0f;
                if (settings.EnableMicGlow && !isMuted)
                {
                    var monitorEngine = SwiftVolumeModule.Instance?.MonitorEngine;
                    if (monitorEngine is { IsRunning: true })
                    {
                        // マイクモニタリング稼働中はインメモリのピーク値を直接参照（COMアクセス0回）
                        peak = monitorEngine.CurrentPeakLevel;
                    }
                    else
                    {
                        peak = _meteringService.GetDefaultInputPeakLevel();
                    }
                }

                long now = Environment.TickCount64;
                if (peak > 0.05f)
                {
                    Interlocked.Exchange(ref _lastMicActiveTicks, now);
                }

                // 発光ホールド: 検知後約300msはactiveを維持（点滅防止）
                bool isActive = (now - Interlocked.Read(ref _lastMicActiveTicks)) < 300;

                if (isActive == _lastMicActive && _hasInitializedMicState)
                {
                    return;
                }

                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    // ポーリング中に明示的なマイクミュート操作が割り込んでいた場合は古い結果を破棄
                    if (Interlocked.Read(ref _explicitMicMuteGeneration) != genBeforePoll)
                    {
                        return;
                    }
                    UpdateMicIcon(isMuted, isActive, false);
                });
            }
            catch (Exception ex)
            {
                SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"PollMicAudioState error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _isMicPolling, 0);
            }
        });
    }

    public void Start()
    {
        SubscribePowerEvents();
        var app = Application.Current;
        if (app != null)
        {
            if (app.Dispatcher.CheckAccess())
            {
                StartInternal();
            }
            else
            {
                app.Dispatcher.InvokeAsync(StartInternal);
            }
        }
    }

    private MixerWindow GetOrCreateMixerWindow()
    {
        if (_mixerWindowAccessor != null)
        {
            _mixerWindow = _mixerWindowAccessor();
            return _mixerWindow;
        }

        if (_mixerWindow == null)
        {
            _mixerWindow = new MixerWindow(_settingsAccessor);
        }
        return _mixerWindow;
    }

    private void StartInternal()
    {
        InitSpeakerIcon();
        SafeSetIconVisibility(_speakerIcon, Visibility.Visible);

        InitMicIcon();

        _isStarted = true;
        _lastSpeakerVol = -1f; // 状態キャッシュをリセット
        _currentMicIconKey = "";
        _pollTimer.Start();
        SyncMicPollTimerState();
        UpdateIcons(force: true);
        UpdateMicIcon(force: true);

        // 過去の二重管理音量情報（AppVolumes, DeviceMasterVolumes）をクリーンリセット
        var curSettings = _settingsAccessor();
        SwiftVolumeSettingsHelper.ResetAllVolumeData(curSettings);
        ApplyAllAppVolumesAsync();

        // 起動時の音量復元・Watchdog 開始
        RestoreAllDeviceVolumesAsync();
        StartFxSoundStartupWatchdog();

        // コンテキストメニュー用デバイス情報を事前キャッシュ
        _ = RefreshCachedDevicesAsync();
    }

    private void RestoreAllDeviceVolumesAsync()
    {
        Task.Run(async () =>
        {
            // 起動直後の Windows / ドライバ初期化通知による設定上書きを確実に防ぐため復元ガードを設定
            Interlocked.Exchange(ref _restoringUntilTicks, DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(5000).Ticks);

            int[] delays = { 100, 600, 1500, 3500 };
            foreach (var delay in delays)
            {
                await Task.Delay(delay);
                try
                {
                    var settings = _settingsAccessor();
                    var outputDevices = _deviceService.GetSafeOutputDevices();
                    if (outputDevices.Count == 0) continue;

                    // 1. 各出力デバイス（裏デバイスを含む）の保存音量を復元
                    foreach (var dev in outputDevices)
                    {
                        string devKey = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(dev.Name);
                        if (settings.DeviceMasterVolumes.TryGetValue(devKey, out float savedVol) ||
                            settings.DeviceMasterVolumes.TryGetValue(dev.Name, out savedVol))
                        {
                            float curVol = dev.Volume;
                            if (Math.Abs(curVol - savedVol) > 0.01f)
                            {
                                _deviceService.SetDeviceVolumeDirect(dev.Id, savedVol * 100f);
                                dev.Volume = savedVol;
                                SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"Restored volume for device '{dev.Name}': {savedVol * 100f:F0}%");
                            }
                        }
                    }

                    // 2. 既定デバイス（特に FxSound）のマスター音量を復元
                    string defName = AudioDeviceHelper.GetDefaultDeviceName();
                    if (!string.IsNullOrEmpty(defName))
                    {
                        string defKey = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(defName);
                        if (settings.DeviceMasterVolumes.TryGetValue(defKey, out float savedVol) ||
                            (settings.DeviceMasterVolumes.TryGetValue(defName, out savedVol) && savedVol < 0.99f))
                        {
                            float curMaster = AudioDeviceHelper.GetMasterVolume() / 100f;
                            if (Math.Abs(curMaster - savedVol) > 0.01f)
                            {
                                AudioDeviceHelper.SetMasterVolume(savedVol * 100f);
                                SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"Restored master volume for '{defKey}': {savedVol * 100f:F0}%");
                            }
                        }
                        else if (defName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
                        {
                            // 保存値がない場合でも、裏デバイスの実音量を確実につかんでマスター音量に反映
                            var (fxId, fxName) = AudioDeviceHelper.GetFxSoundOutputDevice();
                            var realVol = AudioDeviceHelper.GetDeviceVolumeDirect(fxId, fxName);
                            if (realVol.HasValue)
                            {
                                float volVal = realVol.Value;
                                AudioDeviceHelper.SetMasterVolume(volVal);
                                settings.DeviceMasterVolumes[defKey] = volVal / 100f;
                                if (!string.IsNullOrEmpty(fxName))
                                {
                                    settings.DeviceMasterVolumes[fxName] = volVal / 100f;
                                }
                                SwiftVolumeSettingsHelper.SaveSettingsDebounced(settings);
                                SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"Synced FxSound master volume to hardware real volume: {volVal:F0}%");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"RestoreAllDeviceVolumesAsync error: {ex.Message}");
                }
            }
        });
    }

    private void TryRestoreDeviceVolume(bool forceFxSoundOnly = false)
    {
        try
        {
            string devName = AudioDeviceHelper.GetDefaultDeviceName();
            if (string.IsNullOrEmpty(devName)) return;

            bool isFxSound = devName.Contains("FxSound", StringComparison.OrdinalIgnoreCase);
            if (forceFxSoundOnly && !isFxSound) return;

            string key = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(devName);
            var settings = _settingsAccessor();
            if (settings.DeviceMasterVolumes.TryGetValue(key, out float savedVol) ||
                (settings.DeviceMasterVolumes.TryGetValue(devName, out savedVol) && savedVol < 0.99f))
            {
                float currentVol = AudioDeviceHelper.GetMasterVolume() / 100f;
                if (isFxSound || Math.Abs(currentVol - savedVol) > 0.02f)
                {
                    Interlocked.Exchange(ref _restoringUntilTicks, DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(isFxSound ? 2500 : 800).Ticks);
                    AudioDeviceHelper.SetMasterVolume(savedVol * 100f);
                    SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"Startup volume accurately restored for '{key}': {savedVol * 100f:F0}%");
                }
            }
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"TryRestoreDeviceVolume error: {ex.Message}");
        }
    }

    private void StartFxSoundStartupWatchdog()
    {
        // FxSound 非導入環境では不要な起動時オーディオ列挙ループを実行しない
        if (_fxSoundWatcher == null)
        {
            try
            {
                string initialDef = AudioDeviceHelper.GetDefaultDeviceName();
                if (string.IsNullOrEmpty(initialDef) || !initialDef.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch
            {
                return;
            }
        }

        // Windows再起動時やアプリ再起動時の FxSound 遅延起動・音量リセットを監視し、設定音量を確実に維持
        Task.Run(async () =>
        {
            int[] delays = { 500, 1200, 2500, 4500, 7500 };
            foreach (var delay in delays)
            {
                await Task.Delay(delay);
                try
                {
                    string defName = AudioDeviceHelper.GetDefaultDeviceName();
                    if (!string.IsNullOrEmpty(defName) && defName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
                    {
                        string key = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(defName);
                        var settings = _settingsAccessor();
                        if (settings.DeviceMasterVolumes.TryGetValue(key, out float savedVol) ||
                            settings.DeviceMasterVolumes.TryGetValue(defName, out savedVol))
                        {
                            float curVol = AudioDeviceHelper.GetMasterVolume() / 100f;
                            if (Math.Abs(curVol - savedVol) > 0.02f)
                            {
                                Interlocked.Exchange(ref _restoringUntilTicks, DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(2000).Ticks);
                                AudioDeviceHelper.SetMasterVolume(savedVol * 100f);
                                SanmiToys.Core.Services.AppLogger.Info("SwiftVolume", $"FxSound startup watchdog reapplied volume for '{key}': {savedVol * 100f:F0}%");
                            }
                        }
                    }
                }
                catch { }
            }
        });
    }

    private void ApplyAllAppVolumesAsync()
    {
        _ = Task.Run(() => ScanAppVolumes(resetExcluded: true));
    }

    private void ScanAppVolumes(bool resetExcluded)
    {
        bool CanScan() => _isStarted && !_isSuspended;
        if (!CanScan() || Interlocked.CompareExchange(ref _appVolumeScanInProgress, 1, 0) != 0) return;
        try
        {
            var settings = _settingsAccessor();
            if (resetExcluded) SwiftVolumeSettingsHelper.PurgeExcludedAppVolumes(settings);
            if (_deviceService.InitializeAppSessionVolumes(settings, CanScan, resetExcluded))
                SwiftVolumeSettingsHelper.SaveSettingsDebounced(settings);
        }
        finally
        {
            Interlocked.Exchange(ref _appVolumeScanInProgress, 0);
        }
    }

    public void Stop()
    {
        UnsubscribePowerEvents();

        var app = Application.Current;
        if (app != null)
        {
            if (app.Dispatcher.CheckAccess())
            {
                StopInternal();
            }
            else
            {
                app.Dispatcher.InvokeAsync(StopInternal);
            }
        }
    }

    private static void SafeSetIconVisibility(TaskbarIcon? icon, Visibility visibility)
    {
        if (icon == null) return;
        try
        {
            if (icon.Visibility != visibility)
            {
                icon.Visibility = visibility;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SwiftVolume] SafeSetIconVisibility failed: {ex.Message}");
        }
    }

    private void StopInternal()
    {
        _isStarted = false;
        if (_openTrayMenu != null) _openTrayMenu.IsOpen = false;
        try { _pollTimer.Stop(); } catch { }
        try { _micPollTimer.Stop(); } catch { }

        SafeSetIconVisibility(_speakerIcon, Visibility.Collapsed);
        SafeSetIconVisibility(_micIcon, Visibility.Collapsed);

        if (_mixerWindow != null)
        {
            try { _mixerWindow.Hide(); } catch { }
        }
    }

    private void InitSpeakerIcon()
    {
        if (_speakerIcon != null)
        {
            SafeSetIconVisibility(_speakerIcon, Visibility.Visible);
            return;
        }

        _speakerIcon = new TaskbarIcon
        {
            Id = SpeakerTrayIconGuid,
            ToolTipText = "SwiftVolume",
            Visibility = Visibility.Visible
        };
        _speakerIcon.TrayMouseMove += (s, e) =>
        {
            _lastSpeakerMouseMoveTick = Environment.TickCount64;
            SwiftVolumeNativeMethods.GetCursorPos(out var p);
            _lastSpeakerMouseX = p.X;
            _lastSpeakerMouseY = p.Y;
        };
        _speakerIcon.TrayLeftMouseUp += (s, e) =>
        {
            OpenMixerAtClick();
        };
        _speakerIcon.TrayRightMouseUp += (s, e) =>
        {
            ShowTrayContextMenu();
        };
        _speakerIcon.TrayMiddleMouseDown += (s, e) =>
        {
            var settings = _settingsAccessor();
            if (settings.MiddleClickMuteAll)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        var (vol, muted) = AudioDeviceHelper.ToggleMute();
                        UpdateIconsExplicit(vol, muted);
                        _onVolumeChanged?.Invoke(vol, muted);
                    }
                    catch { }
                });
            }
        };
        _speakerIcon.PreviewMouseWheel += (s, e) =>
        {
            var settings = _settingsAccessor();
            if (!settings.EnableTaskbarVolumeWheel) return;

            float delta = e.Delta > 0 ? 1.0f : -1.0f;
            _ = Task.Run(() =>
            {
                try
                {
                    float newVol = AudioDeviceHelper.StepVolume(delta);
                    bool isMuted = AudioDeviceHelper.GetIsMuted();
                    _onVolumeChanged?.Invoke(newVol, isMuted);
                    UpdateIcons(newVol, isMuted, true);
                }
                catch { }
            });
        };
        try { _speakerIcon.ForceCreate(); } catch { }
    }

    private void InitMicIcon()
    {
        if (_micIcon != null)
        {
            UpdateMicVisibility();
            return;
        }

        _micIcon = new TaskbarIcon
        {
            Id = MicTrayIconGuid,
            ToolTipText = LocalizationService.Instance["SwiftVolume_Tray_MicTooltip"]
        };

        _micIcon.TrayLeftMouseUp += (s, e) =>
        {
            OpenMixerAtClick();
        };

        _micIcon.TrayRightMouseUp += (s, e) =>
        {
            ShowTrayContextMenu();
        };

        _micIcon.TrayMiddleMouseDown += (s, e) =>
        {
            _ = Task.Run(() =>
            {
                try
                {
                    bool newMuted = AudioDeviceHelper.ToggleAllInputMute();
                    SyncExplicitMicMuteState(newMuted);
                    _onMicMuteChanged?.Invoke(newMuted);
                }
                catch { }
            });
        };

        UpdateMicVisibility();
        try
        {
            if (_settingsAccessor().ShowMicTrayIcon)
            {
                _micIcon.ForceCreate();
            }
        }
        catch { }
    }

    public void UpdateMicVisibility()
    {
        if (_micIcon == null) return;
        var settings = _settingsAccessor();
        bool show = settings.ShowMicTrayIcon;
        SafeSetIconVisibility(_micIcon, show ? Visibility.Visible : Visibility.Collapsed);
        if (show)
        {
            try { _micIcon.ForceCreate(); } catch { }
            UpdateMicIcon(force: true);
        }
        SyncMicPollTimerState();
    }

    public void UpdateSettings()
    {
        UpdateMicVisibility();
    }

    /// <summary>
    /// 指定された物理スクリーン座標 (x, y) が SwiftVolume のスピーカーアイコン上にあるかを判定します。
    /// （SanmiToys 本体のアイコンや通知領域の他のアイコン・時計は完全に除外）
    /// </summary>
    public bool IsCursorOnSpeakerIcon(int x, int y)
    {
        if (_speakerIcon == null || _speakerIcon.Visibility != Visibility.Visible) return false;

        try
        {
            // 1. Shell_NotifyIconGetRect による Explorer 上の正確なアイコン矩形判定 (Win7〜Win11公式API)
            var nid = new NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                hWnd = _speakerIcon.TrayIcon?.WindowHandle ?? IntPtr.Zero,
                guidItem = SpeakerTrayIconGuid
            };

            int hr = Shell_NotifyIconGetRect(ref nid, out RECT rc);
            if (hr == 0) // S_OK
            {
                // アイコンの境界付近でも確実に反応するようマージン (±3px) を付与
                if (x >= rc.Left - 3 && x <= rc.Right + 3 &&
                    y >= rc.Top - 3 && y <= rc.Bottom + 3)
                {
                    return true;
                }
            }
        }
        catch { }

        // 2. 直近 (1200ms以内) に SV アイコン上で TrayMouseMove イベントを受信しており、
        //    かつその座標の近傍 (32px以内) にある場合のフォールバック判定
        if (Environment.TickCount64 - _lastSpeakerMouseMoveTick < 1200)
        {
            int dx = x - _lastSpeakerMouseX;
            int dy = y - _lastSpeakerMouseY;
            if ((dx * dx + dy * dy) <= 36 * 36)
            {
                return true;
            }
        }

        return false;
    }

    private void OpenMixerAtClick()
    {
        SwiftVolumeNativeMethods.GetCursorPos(out var click);
        GetOrCreateMixerWindow().ShowNearClick(click);
    }

    private void ShowTrayContextMenu()
    {
        if (!_isStarted) return;

        SwiftVolumeNativeMethods.GetCursorPos(out var click);
        if (_openTrayMenu != null) _openTrayMenu.IsOpen = false;

        var (_, workArea, scaleX, scaleY) = ScreenWorkAreaHelper.GetPhysicalMonitorInfoAtPoint(click.X, click.Y);
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            MaxWidth = workArea.Width / scaleX,
            MaxHeight = workArea.Height / scaleY
        };
        _openTrayMenu = menu;
        IntPtr popupHwnd = IntPtr.Zero;

        bool CloseOnOutsideClick(int message, NativeMethods.POINT point, uint _)
        {
            if (message is not (NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN))
                return false;

            if (!NativeMethods.GetWindowRect(popupHwnd, out var bounds)) return false;
            if (point.X < bounds.Left || point.X >= bounds.Right || point.Y < bounds.Top || point.Y >= bounds.Bottom)
                menu.Dispatcher.InvokeAsync(() => menu.IsOpen = false, DispatcherPriority.Input);
            return false;
        }

        void PositionMenu()
        {
            if (!menu.IsOpen || popupHwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(popupHwnd, out var bounds))
                return;

            var (left, top) = WindowPlacementHelper.CalculateClickPosition(
                new System.Windows.Point(click.X, click.Y), workArea, bounds.Right - bounds.Left,
                bounds.Bottom - bounds.Top, gap: 4 * scaleX, padding: 0);
            SwiftVolumeNativeMethods.SetWindowPos(popupHwnd, IntPtr.Zero, (int)Math.Round(left), (int)Math.Round(top), 0, 0,
                SwiftVolumeNativeMethods.SWP_NOSIZE | SwiftVolumeNativeMethods.SWP_NOZORDER | SwiftVolumeNativeMethods.SWP_NOACTIVATE);
        }

        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is not System.Windows.Interop.HwndSource popup) return;
            popupHwnd = popup.Handle;
            PositionMenu();
            GlobalMouseHookService.Instance.RegisterHandler(CloseOnOutsideClick, GlobalMouseMessageFilter.Buttons);
        };
        menu.SizeChanged += (_, _) => menu.Dispatcher.InvokeAsync(PositionMenu, DispatcherPriority.Loaded);
        menu.Closed += (_, _) =>
        {
            if (popupHwnd != IntPtr.Zero)
                GlobalMouseHookService.Instance.UnregisterHandler(CloseOnOutsideClick);
            if (_openTrayMenu == menu) _openTrayMenu = null;
        };

        PopulateFullContextMenu(menu, _cachedInputDevices, _cachedOutputDevices);
        menu.IsOpen = true;
        _ = RefreshTrayMenuDevicesAsync(menu);
    }

    private async Task RefreshTrayMenuDevicesAsync(ContextMenu menu)
    {
        bool needsInitialDevices = _cachedInputDevices.Count == 0 && _cachedOutputDevices.Count == 0;
        await RefreshCachedDevicesAsync();
        if (needsInitialDevices && menu.IsOpen)
            PopulateFullContextMenu(menu, _cachedInputDevices, _cachedOutputDevices);
    }

    private async Task RefreshCachedDevicesAsync()
    {
        try
        {
            var inTask = Task.Run(() => _deviceService.GetSafeInputDevices());
            var outTask = Task.Run(() => _deviceService.GetSafeOutputDevices());
            var metaTask = Task.Run(() =>
            {
                string activeOutId = AudioDeviceHelper.GetDefaultOutputDeviceId();
                string activeInId = AudioDeviceHelper.GetDefaultInputDeviceId();
                string defName = AudioDeviceHelper.GetDefaultDeviceName();
                string? fxId = null;
                string? fxName = null;
                if (defName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
                {
                    var (fid, fname) = AudioDeviceHelper.GetFxSoundOutputDevice();
                    fxId = fid;
                    fxName = fname;
                }
                return (activeOutId, activeInId, defName, fxId, fxName);
            });
            await Task.WhenAll(inTask, outTask, metaTask);
            _cachedInputDevices = inTask.Result;
            _cachedOutputDevices = outTask.Result;
            var meta = metaTask.Result;
            _cachedActiveOutputId = meta.activeOutId;
            _cachedActiveInputId = meta.activeInId;
            _cachedDefaultDeviceName = meta.defName;
            _cachedFxActiveId = meta.fxId;
            _cachedFxActiveName = meta.fxName;
        }
        catch { }
    }

    private void PopulateFullContextMenu(ContextMenu menu, List<SafeDeviceInfo> inputDevices, List<SafeDeviceInfo> outputDevices)
    {
        menu.Items.Clear();

        var loc = SanmiToys.Core.Services.LocalizationService.Instance;

        // UIスレッドで同期COM呼び出しを避けるため、バックグラウンドで最新化したキャッシュを使用
        string activeOutId = _cachedActiveOutputId;
        string activeInId = _cachedActiveInputId;
        string? fxActiveId = _cachedFxActiveId;
        string? fxActiveName = _cachedFxActiveName;

        // 1. 既定のマイク 一覧
        try
        {
            if (inputDevices.Count > 0)
            {
                var micHeader = new MenuItem 
                { 
                    Header = loc["SwiftVolume_Tray_DefaultMic"], 
                    IsEnabled = false, 
                    FontWeight = FontWeights.SemiBold 
                };
                menu.Items.Add(micHeader);

                foreach (var dev in inputDevices)
                {
                    bool isDefault = !string.IsNullOrEmpty(activeInId)
                        ? dev.Id.Equals(activeInId, StringComparison.OrdinalIgnoreCase)
                        : dev.IsDefault;

                    var devItem = new MenuItem
                    {
                        Header = $"  {dev.Name}",
                        IsCheckable = true,
                        IsChecked = isDefault
                    };
                    string capturedId = dev.Id;
                    string capturedName = dev.Name;
                    devItem.Click += (s, e) =>
                    {
                        var settings = _settingsAccessor();
                        _cachedInputDevices.ForEach(d => d.IsDefault = (d.Id == capturedId));
                        if (settings.ShowDeviceSwitchHud)
                        {
                            _onDeviceSwitching?.Invoke(capturedName, true);
                        }
                        _ = Task.Run(() =>
                        {
                            PolicyConfig.SetDefaultDevice(capturedId);
                            if (settings.ShowDeviceSwitchHud)
                            {
                                _onDeviceSwitched?.Invoke(capturedName, true);
                            }
                            UpdateIcons(force: true);
                            _ = RefreshCachedDevicesAsync();
                        });
                    };
                    menu.Items.Add(devItem);
                }

                menu.Items.Add(new Separator());
            }
        }
        catch { }

        // 2. 既定のスピーカー 一覧
        try
        {
            if (outputDevices.Count > 0)
            {
                var spkHeader = new MenuItem 
                { 
                    Header = loc["SwiftVolume_Tray_DefaultSpeaker"], 
                    IsEnabled = false, 
                    FontWeight = FontWeights.SemiBold 
                };
                menu.Items.Add(spkHeader);

                foreach (var dev in outputDevices)
                {
                    bool isDefault = false;
                    if (!string.IsNullOrEmpty(fxActiveId) || !string.IsNullOrEmpty(fxActiveName))
                    {
                        isDefault = (!string.IsNullOrEmpty(fxActiveId) && dev.Id.Equals(fxActiveId, StringComparison.OrdinalIgnoreCase))
                                 || (!string.IsNullOrEmpty(fxActiveName) && (dev.Name.Contains(fxActiveName, StringComparison.OrdinalIgnoreCase) || fxActiveName.Contains(dev.Name, StringComparison.OrdinalIgnoreCase)));
                        if (!isDefault && !string.IsNullOrEmpty(activeOutId))
                        {
                            isDefault = dev.Id.Equals(activeOutId, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    else if (!string.IsNullOrEmpty(activeOutId))
                    {
                        isDefault = dev.Id.Equals(activeOutId, StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        isDefault = dev.IsDefault;
                    }

                    var devItem = new MenuItem
                    {
                        Header = $"  {dev.Name}",
                        IsCheckable = true,
                        IsChecked = isDefault
                    };
                    string capturedId = dev.Id;
                    string capturedName = dev.Name;
                    devItem.Click += (s, e) =>
                    {
                        _ = Task.Run(async () =>
                        {
                            var settings = _settingsAccessor();
                            _cachedOutputDevices.ForEach(d => d.IsDefault = (d.Id == capturedId));

                            // 1. 直ちに切り替え中HUDを表示
                            if (settings.ShowDeviceSwitchHud)
                            {
                                _onDeviceSwitching?.Invoke(capturedName, false);
                            }

                            // 2. 音量をスムーズにフェードアウト
                            Interlocked.Exchange(ref _restoringUntilTicks, DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(3000).Ticks);
                            await AudioDeviceHelper.FadeOutMasterVolumeAsync(durationMs: 70);

                            // 3. デバイス変更完了を待つ
                            AudioDeviceHelper.PreApplyDeviceVolume(capturedId);
                            PolicyConfig.SetDefaultDevice(capturedId);

                            // 4. 切り替え先音量の特定
                            float targetVol = dev.Volume * 100f;
                            string effKey = AudioDeviceHelper.GetEffectiveDeviceVolumeKey(capturedName);
                            if (settings.DeviceMasterVolumes.TryGetValue(effKey, out float savedVol) ||
                                settings.DeviceMasterVolumes.TryGetValue(capturedName, out savedVol))
                            {
                                targetVol = savedVol * 100f;
                            }

                            // 5. 切り替え先音量へスムーズにフェードイン適用
                            await AudioDeviceHelper.FadeInMasterVolumeAsync(targetVol, durationMs: 120, onStep: vol =>
                            {
                                UpdateIcons(vol, false, true);
                                _onVolumeChanged?.Invoke(vol, false);
                            });

                            UpdateIcons(force: true);
                            _ = RefreshCachedDevicesAsync();
                        });
                    };
                    menu.Items.Add(devItem);
                }

                menu.Items.Add(new Separator());
            }
        }
        catch { }

        // 3. その他のメニュー
        var openItem = new MenuItem { Header = loc["SwiftVolume_Hotkey_OpenMixer"], FontWeight = FontWeights.SemiBold };
        openItem.Click += (s, e) => OpenMixerAtClick();
        menu.Items.Add(openItem);

        var soundSettingsItem = new MenuItem { Header = loc["SwiftVolume_OpenSoundSettings"] };
        soundSettingsItem.Click += (s, e) => OpenSystemUrl("ms-settings:sound");
        menu.Items.Add(soundSettingsItem);

        var volMixerItem = new MenuItem { Header = loc["SwiftVolume_OpenWindowsMixer"] };
        volMixerItem.Click += (s, e) => OpenSystemUrl("ms-settings:apps-volume");
        menu.Items.Add(volMixerItem);

        menu.Items.Add(new Separator());

        // 4. SanmiToys を開く / 終了
        var openSanmiToysItem = new MenuItem { Header = loc["Tray_OpenSanmiToys"] };
        openSanmiToysItem.Click += (s, e) => _openSettingsAction();
        menu.Items.Add(openSanmiToysItem);

        var exitItem = new MenuItem { Header = loc["Tray_Exit"] };
        exitItem.Click += (s, e) => Application.Current.Shutdown();
        menu.Items.Add(exitItem);
    }

    private static void OpenSystemUrl(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// ホットキーハンドラなどから呼ばれる明示的更新。
    /// 通知コールバックのデバウンスを設定し、遅延再検証も行う。
    /// </summary>
    public void UpdateIconsExplicit(float vol, bool muted)
    {
        Debug.WriteLine($"[SV-ICON] UpdateIconsExplicit: vol={vol}, muted={muted}");
        // 通知コールバックを一時的に抑制
        Interlocked.Exchange(ref _lastExplicitUpdateTicks, DateTime.UtcNow.Ticks);
        UpdateIcons(vol, muted, true);

        // 遅延再検証: 200ms後にデバイスから実際の状態を読み直して確定
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            try
            {
                float actualVol = AudioDeviceHelper.GetMasterVolume();
                bool actualMuted = AudioDeviceHelper.GetIsMuted();
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    Debug.WriteLine($"[SV-ICON] Re-verify: vol={actualVol}, muted={actualMuted}");
                    _lastSpeakerVol = actualVol;
                    _lastSpeakerMuted = actualMuted;
                    UpdateSpeakerIconGraphic(actualVol, actualMuted);
                });
            }
            catch { }
        });
    }

    public void UpdateIcons(float? explicitVol = null, bool? explicitMuted = null, bool force = false)
    {
        if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
        {
            // バックグラウンドスレッドからの呼び出し:
            // COM アクセス (GetMasterVolume/GetIsMuted) をこのスレッドで済ませてから UI スレッドへ
            float vol = explicitVol ?? AudioDeviceHelper.GetMasterVolume();
            bool muted = explicitMuted ?? AudioDeviceHelper.GetIsMuted();
            Application.Current.Dispatcher.InvokeAsync(() => UpdateIcons(vol, muted, force));
            return;
        }

        // ここは UI スレッド。explicitVol/explicitMuted は必ず渡されることを保証する
        // (UI スレッドで COM を直接呼ばないようにする)
        if (explicitVol == null || explicitMuted == null)
        {
            // 値がない場合はバックグラウンドで取得してから再呼び出し
            _ = Task.Run(() =>
            {
                try
                {
                    float vol = AudioDeviceHelper.GetMasterVolume();
                    bool muted = AudioDeviceHelper.GetIsMuted();
                    Application.Current?.Dispatcher.InvokeAsync(() => UpdateIcons(vol, muted, force));
                }
                catch { }
            });
            return;
        }

        try
        {
            float vol = explicitVol.Value;
            bool isSpkMuted = explicitMuted.Value;

            if (force || Math.Abs(_lastSpeakerVol - vol) > 0.5f || _lastSpeakerMuted != isSpkMuted)
            {
                _lastSpeakerVol = vol;
                _lastSpeakerMuted = isSpkMuted;
                UpdateSpeakerIconGraphic(vol, isSpkMuted);
            }
        }
        catch { }
    }

    /// <summary>
    /// UI 操作・ホットキー・トレイ中クリックなど明示的なマイクミュート操作の結果をトレイ状態へ即時同期し、
    /// 直後のバックグラウンドポーリングによる二重通知・二重 SE 再生を防止します。
    /// </summary>
    /// <param name="isMuted">新しいマイクミュート状態</param>
    public void SyncExplicitMicMuteState(bool isMuted)
    {
        Interlocked.Increment(ref _explicitMicMuteGeneration);
        Interlocked.Exchange(ref _lastExplicitMicMuteTicks, Environment.TickCount64);
        _lastMicMuted = isMuted;
        _hasInitializedMicState = true;
        UpdateMicIcon(explicitMuted: isMuted, explicitActive: false, force: true);
    }

    public void UpdateMicIcon(bool? explicitMuted = null, bool? explicitActive = null, bool force = false)
    {
        if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
        {
            bool muted = explicitMuted ?? AudioDeviceHelper.GetIsInputMuted();
            bool active = explicitActive ?? false;
            Application.Current.Dispatcher.InvokeAsync(() => UpdateMicIcon(muted, active, force));
            return;
        }

        if (explicitMuted == null || explicitActive == null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    bool muted = AudioDeviceHelper.GetIsInputMuted();
                    Application.Current?.Dispatcher.InvokeAsync(() => UpdateMicIcon(muted, false, force));
                }
                catch { }
            });
            return;
        }

        try
        {
            bool isMuted = explicitMuted.Value;
            bool isActive = explicitActive.Value;

            if (force || _lastMicMuted != isMuted || _lastMicActive != isActive)
            {
                bool muteChanged = _lastMicMuted != isMuted;
                _lastMicMuted = isMuted;
                _lastMicActive = isActive;
                UpdateMicIconGraphic(isMuted, isActive);

                bool withinExplicitGrace = (Environment.TickCount64 - Interlocked.Read(ref _lastExplicitMicMuteTicks)) < MIC_MUTE_POLL_GRACE_MS;
                if (muteChanged && !force && _hasInitializedMicState && !withinExplicitGrace)
                {
                    _onMicMuteChanged?.Invoke(isMuted);
                }
                _hasInitializedMicState = true;
                SyncMicPollTimerState();
            }
        }
        catch { }
    }


    private string _currentIconKey = "";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _pngBytesCache = new();

    private static bool IsSystemDarkTheme() => !SanmiToys.Core.Services.SystemThemeService.Instance.IsSystemLightTheme;

    private void UpdateSpeakerIconGraphic(float volume, bool isMuted)
    {
        if (_speakerIcon == null) return;

        // 0.0〜1.0スケールが渡された場合も0〜100%に正規化
        float vol = (volume > 0f && volume <= 1.0f) ? volume * 100f : volume;
        vol = Math.Clamp(vol, 0f, 100f);

        int stage = 0;
        if (vol > 0 && !isMuted)
        {
            if (vol <= 33.3f) stage = 1;
            else if (vol <= 66.6f) stage = 2;
            else stage = 3;
        }

        string prefix = IsSystemDarkTheme() ? "spk_white" : "spk_dark";
        string cacheKey = (isMuted || stage == 0) ? $"{prefix}_0" : $"{prefix}_{stage}";

        _speakerIcon.ToolTipText = $"{string.Format(SanmiToys.Core.Services.LocalizationService.Instance["SwiftVolume_Tray_SpeakerTooltip"], (int)vol)}{(isMuted ? SanmiToys.Core.Services.LocalizationService.Instance["SwiftVolume_Tray_MutedSuffix"] : "")}";

        // 同じアイコンキーかつアイコンが存在する場合は再描画をスキップ
        if (cacheKey == _currentIconKey && _speakerIcon.Icon != null)
        {
            return;
        }

        _currentIconKey = cacheKey;

        var icon = CreateFreshSpeakerIcon(cacheKey);
        if (icon != null)
        {
            var oldIcon = _currentSpeakerDrawingIcon;
            _currentSpeakerDrawingIcon = icon;
            try { _speakerIcon.Icon = icon; } catch { }
            if (oldIcon != null && !ReferenceEquals(oldIcon, icon))
            {
                try { oldIcon.Dispose(); } catch { }
            }
            SafeSetIconVisibility(_speakerIcon, Visibility.Visible);
            Debug.WriteLine($"[SV-ICON] Set Fresh Icon: {cacheKey} (vol={vol})");
        }
    }

    private static byte[]? GetSpeakerPngBytes(string cacheKey)
    {
        if (_pngBytesCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            string iconPath = $"/SanmiToys.Modules.SwiftVolume;component/Icons/{cacheKey}.png";
            var uri = new Uri($"pack://application:,,,{iconPath}", UriKind.Absolute);

            var resourceInfo = Application.GetResourceStream(uri);
            if (resourceInfo == null) return null;

            using var stream = resourceInfo.Stream;
            using var origBitmap = new System.Drawing.Bitmap(stream);

            bool isDarkTheme = cacheKey.StartsWith("spk_white", StringComparison.OrdinalIgnoreCase);
            bool isMute = cacheKey.EndsWith("_0", StringComparison.OrdinalIgnoreCase);

            // まず 64x64 へ高品質縮小してから非アクティブ暗色グレー波を透明化し、4MB LOH アロケーションを根絶
            using var workingBitmap = new System.Drawing.Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var wg = System.Drawing.Graphics.FromImage(workingBitmap))
            {
                wg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                wg.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                wg.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                wg.DrawImage(origBitmap, 0, 0, 64, 64);
            }

            if (!isMute)
            {
                var rect = new System.Drawing.Rectangle(0, 0, workingBitmap.Width, workingBitmap.Height);
                var data = workingBitmap.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                int totalBytes = data.Height * data.Stride;
                byte[] pixelBuffer = new byte[totalBytes];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixelBuffer, 0, totalBytes);

                for (int i = 0; i < totalBytes; i += 4)
                {
                    byte r = pixelBuffer[i + 2];
                    byte a = pixelBuffer[i + 3];
                    if (a > 20)
                    {
                        if (isDarkTheme && r < 120)
                        {
                            pixelBuffer[i + 3] = 0; // 完全透明化
                        }
                        else if (!isDarkTheme && r > 80)
                        {
                            pixelBuffer[i + 3] = 0; // 完全透明化
                        }
                    }
                }

                System.Runtime.InteropServices.Marshal.Copy(pixelBuffer, 0, data.Scan0, totalBytes);
                workingBitmap.UnlockBits(data);
            }

            using var resizedBitmap = new System.Drawing.Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(resizedBitmap))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(workingBitmap, 0, 0, 32, 32);
            }

            using var ms = new MemoryStream();
            resizedBitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            byte[] bytes = ms.ToArray();

            _pngBytesCache[cacheKey] = bytes;
            return bytes;
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"Failed to load PNG {cacheKey}: {ex.Message}");
        }

        return null;
    }

    private static System.Drawing.Icon? CreateFreshSpeakerIcon(string cacheKey)
    {
        byte[]? bytes = GetSpeakerPngBytes(cacheKey);
        if (bytes == null || bytes.Length == 0) return null;
        return CreateIconFromPng(bytes, 32, 32);
    }

    private void UpdateMicIconGraphic(bool isMuted, bool isActive)
    {
        if (_micIcon == null || _micIcon.Visibility != Visibility.Visible) return;

        string theme = IsSystemDarkTheme() ? "white" : "dark";
        string state;
        if (isMuted) state = "off";
        else if (isActive) state = "active";
        else state = "on";

        string cacheKey = $"mic_{theme}_{state}";

        var loc = SanmiToys.Core.Services.LocalizationService.Instance;
        string statusText = isMuted ? loc["SwiftVolume_Tray_MutedSuffix"] : "";
        _micIcon.ToolTipText = $"{loc["SwiftVolume_Tray_MicTooltip"]}{statusText}";

        // 同じアイコンキーかつアイコンが存在する場合は再描画をスキップ
        if (cacheKey == _currentMicIconKey && _micIcon.Icon != null)
        {
            return;
        }

        _currentMicIconKey = cacheKey;

        var icon = CreateFreshMicIcon(cacheKey);
        if (icon != null)
        {
            var oldIcon = _currentMicDrawingIcon;
            _currentMicDrawingIcon = icon;
            try { _micIcon.Icon = icon; } catch { }
            if (oldIcon != null && !ReferenceEquals(oldIcon, icon))
            {
                try { oldIcon.Dispose(); } catch { }
            }
            SafeSetIconVisibility(_micIcon, Visibility.Visible);
            Debug.WriteLine($"[SV-MIC-ICON] Set Fresh Mic Icon: {cacheKey} (muted={isMuted}, active={isActive})");
        }
    }

    private static byte[]? GetMicPngBytes(string cacheKey)
    {
        if (_pngBytesCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            string iconPath = $"/SanmiToys.Modules.SwiftVolume;component/Icons/{cacheKey}.png";
            var uri = new Uri($"pack://application:,,,{iconPath}", UriKind.Absolute);

            var resourceInfo = Application.GetResourceStream(uri);
            if (resourceInfo == null) return null;

            using var stream = resourceInfo.Stream;
            using var origBitmap = new System.Drawing.Bitmap(stream);

            using var resizedBitmap = new System.Drawing.Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(resizedBitmap))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(origBitmap, 0, 0, 32, 32);
            }

            using var ms = new MemoryStream();
            resizedBitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            byte[] bytes = ms.ToArray();

            _pngBytesCache[cacheKey] = bytes;
            return bytes;
        }
        catch (Exception ex)
        {
            SanmiToys.Core.Services.AppLogger.Warn("SwiftVolume", $"Failed to load Mic PNG {cacheKey}: {ex.Message}");
        }

        return null;
    }

    private static System.Drawing.Icon? CreateFreshMicIcon(string cacheKey)
    {
        byte[]? bytes = GetMicPngBytes(cacheKey);
        if (bytes == null || bytes.Length == 0) return null;
        return CreateIconFromPng(bytes, 32, 32);
    }

    private static System.Drawing.Icon? CreateIconFromPng(byte[] pngBytes, int width, int height)
    {
        try
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            // ICONHEADER (6 bytes)
            bw.Write((short)0); // Reserved
            bw.Write((short)1); // Type 1 = ICO
            bw.Write((short)1); // Image count = 1

            // ICONDIRENTRY (16 bytes)
            bw.Write((byte)(width == 256 ? 0 : width));   // Width
            bw.Write((byte)(height == 256 ? 0 : height)); // Height
            bw.Write((byte)0);  // Color count (0 = >=8bpp)
            bw.Write((byte)0);  // Reserved
            bw.Write((short)1); // Color planes
            bw.Write((short)32);// Bits per pixel
            bw.Write((int)pngBytes.Length); // Image data size
            bw.Write((int)22);  // Offset of image data (6 + 16 = 22)

            // Image data (PNG format is valid inside ICO container since Windows Vista)
            bw.Write(pngBytes);
            bw.Flush();

            ms.Position = 0;
            return new System.Drawing.Icon(ms, width, height);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        try { AudioDeviceHelper.MasterVolumeChanged -= _masterVolumeChangedHandler; } catch { }
        try { AudioDeviceHelper.DefaultDeviceChanged -= _defaultDeviceChangedHandler; } catch { }
        try { AudioDeviceHelper.InputMuteChanged -= _inputMuteChangedHandler; } catch { }
        try { Stop(); } catch { }
        try
        {
            _fxSoundWatcher?.Dispose();
            _fxSoundWatcher = null;
        }
        catch { }
        try
        {
            _currentSpeakerDrawingIcon?.Dispose();
            _currentSpeakerDrawingIcon = null;
        }
        catch { }
        try
        {
            _currentMicDrawingIcon?.Dispose();
            _currentMicDrawingIcon = null;
        }
        catch { }
        try
        {
            _speakerIcon?.Dispose();
            _speakerIcon = null;
        }
        catch { }
        try
        {
            _micIcon?.Dispose();
            _micIcon = null;
        }
        catch { }
        try { _meteringService.Dispose(); } catch { }
        try { _deviceService.Dispose(); } catch { }
    }
}

