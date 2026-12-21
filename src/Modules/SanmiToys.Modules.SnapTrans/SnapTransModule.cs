using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Interfaces;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Models;
using SanmiToys.Modules.SnapTrans.Services;
using SanmiToys.Modules.SnapTrans.Views;

namespace SanmiToys.Modules.SnapTrans;

public class SnapTransModule : IToyModule
{
    private const int HOTKEY_ID = 0x5354; // 'ST' (SnapTrans)
    private readonly SettingsService _settingsService;
    private SnapTransSettings _settings = new();
    private readonly OcrService _ocrService = new();
    private readonly TranslationService _translationService = new();
    private readonly TextToSpeechService _ttsService = new();
    private readonly TextSelectionEngine _selectionEngine;

    private HwndSource? _hwndSource;
    private bool _isHotkeyRegistered = false;

    public string Id => "SnapTrans";
    public string Name => "SnapTrans";
    public string Description => LocalizationService.Instance["SnapTrans_Desc"];
    public string IconGlyph => "\uE8C1"; // Translate icon

    public bool IsEnabled
    {
        get => _settings.IsEnabled;
        set
        {
            if (_settings.IsEnabled != value)
            {
                _settings.IsEnabled = value;
                _settingsService.SetModuleSettings(Id, _settings);

                if (value)
                {
                    UpdateHotkeyRegistration();
                    UpdateSelectionEngineState();
                    _ = _translationService.WarmUpAsync(_settings);
                }
                else
                {
                    UnregisterHotkey();
                    _selectionEngine.Stop();
                }
            }
        }
    }

    public SnapTransModule(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _settings = _settingsService.GetModuleSettings<SnapTransSettings>(Id);
        _settings.IsEnabled = _settingsService.IsModuleEnabled(Id, false);
        _selectionEngine = new TextSelectionEngine(() => _settings, _translationService, _ttsService);
    }

    public Task InitializeAsync()
    {
        if (_settings.IsEnabled)
        {
            Start();
            _ = _translationService.WarmUpAsync(_settings);
        }

        return Task.CompletedTask;
    }

    public void Start()
    {
        EnsureMessageWindow();
        if (IsEnabled)
        {
            UpdateHotkeyRegistration();
            UpdateSelectionEngineState();
        }
    }

    public void Stop()
    {
        UnregisterHotkey();
        _selectionEngine.Stop();
        _ttsService.Stop();
        if (_hwndSource != null)
        {
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    public void UpdateSelectionEngineState()
    {
        if (IsEnabled && _settings.EnableSelectionToolbar)
        {
            _selectionEngine.Start();
        }
        else
        {
            _selectionEngine.Stop();
        }
    }

    private static void RunOnUi(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher == null) return;
        if (app.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            app.Dispatcher.InvokeAsync(action);
        }
    }

    private void EnsureMessageWindow()
    {
        if (_hwndSource == null)
        {
            RunOnUi(() =>
            {
                var parameters = new HwndSourceParameters("SnapTransHotkeyMessageSink")
                {
                    Width = 0,
                    Height = 0,
                    PositionX = 0,
                    PositionY = 0,
                    WindowStyle = 0x800000 // WS_BORDER invisible
                };
                _hwndSource = new HwndSource(parameters);
                _hwndSource.AddHook(HwndHook);
            });
        }
    }

    private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            handled = true;
            _ = HandleHotkeyTriggerAsync();
        }
        return IntPtr.Zero;
    }

    private async Task HandleHotkeyTriggerAsync()
    {
        if (!IsEnabled) return;

        // テキスト選択ミニポップアップが有効な場合、選択中のテキストがあればツールバーを優先表示
        if (_settings.EnableSelectionToolbar)
        {
            bool triggered = await _selectionEngine.TryTriggerToolbarNearCursorAsync().ConfigureAwait(false);
            if (triggered)
            {
                return;
            }
        }

        // 選択テキストがなければ画面キャプチャ（スニッピング）を起動
        TriggerSnipping();
    }

    public bool UpdateHotkeyRegistration()
    {
        EnsureMessageWindow();
        if (_hwndSource == null) return false;

        UnregisterHotkey();

        if (!IsEnabled) return true;

        uint modifiers = NativeMethods.MOD_NOREPEAT;
        if (_settings.HotkeyCtrl) modifiers |= NativeMethods.MOD_CONTROL;
        if (_settings.HotkeyAlt) modifiers |= NativeMethods.MOD_ALT;
        if (_settings.HotkeyShift) modifiers |= NativeMethods.MOD_SHIFT;
        if (_settings.HotkeyWin) modifiers |= NativeMethods.MOD_WIN;

        if (TryParseHotkeyKey(_settings.HotkeyKey, out var key))
        {
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            if (vk != 0)
            {
                _isHotkeyRegistered = NativeMethods.RegisterHotKey(_hwndSource.Handle, HOTKEY_ID, modifiers, vk);
                return _isHotkeyRegistered;
            }
        }

        return true;
    }

    /// <summary>
    /// 設定画面でホットキー入力ボックスにフォーカスがある間、既存のグローバルホットキーを一時解除します。
    /// </summary>
    public void SuspendHotkeyRegistration()
    {
        UnregisterHotkey();
    }

    /// <summary>
    /// 保存されているホットキー文字列（"T", "D1", "1", "NumPad1", "Num1" 等）を WPF の <see cref="Key"/> へ安全に変換します。
    /// 数字文字列（"1" 等）が <see cref="Enum.TryParse{TEnum}(string?, bool, out TEnum)"/> で <see cref="Key.Cancel"/> 等に誤変換されるのを防ぎます。
    /// </summary>
    internal static bool TryParseHotkeyKey(string? keyName, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        string trimmed = keyName.Trim();
        if (trimmed.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Length == 1 && char.IsDigit(trimmed[0]))
        {
            key = (Key)((int)Key.D0 + (trimmed[0] - '0'));
            return true;
        }

        if (trimmed.Length == 4 &&
            trimmed.StartsWith("Num", StringComparison.OrdinalIgnoreCase) &&
            char.IsDigit(trimmed[3]))
        {
            key = (Key)((int)Key.NumPad0 + (trimmed[3] - '0'));
            return true;
        }

        if (Enum.TryParse<Key>(trimmed, ignoreCase: true, out var parsed) && parsed != Key.None)
        {
            key = parsed;
            return true;
        }

        return false;
    }

    private void UnregisterHotkey()
    {
        if (_isHotkeyRegistered && _hwndSource != null)
        {
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID);
            _isHotkeyRegistered = false;
        }
    }

    public void TriggerSnipping()
    {
        if (!IsEnabled) return;

        // プチフリーズ防止: バックグラウンドスレッドで画面キャプチャを非同期取得
        Task.Run(() =>
        {
            var virtualBounds = System.Windows.Forms.SystemInformation.VirtualScreen;
            var capturedFullBitmap = new System.Drawing.Bitmap(virtualBounds.Width, virtualBounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(capturedFullBitmap))
            {
                g.CopyFromScreen(virtualBounds.Left, virtualBounds.Top, 0, 0, virtualBounds.Size, System.Drawing.CopyPixelOperation.SourceCopy);
            }

            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                var win = new SnippingWindow(capturedFullBitmap, virtualBounds, _settings, _ocrService, _translationService, _ttsService);
                win.Show();
            });
        });
    }

    public object? CreateSettingsView()
    {
        return new SnapTransSettingsView(this, _settingsService, _settings);
    }
}
