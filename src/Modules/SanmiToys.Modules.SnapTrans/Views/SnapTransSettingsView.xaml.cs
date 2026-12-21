using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Models;

namespace SanmiToys.Modules.SnapTrans.Views;

public partial class SnapTransSettingsView : System.Windows.Controls.UserControl
{
    private const uint VkTab = 0x09;
    private const uint VkLWin = 0x5B;
    private const uint VkRWin = 0x5C;

    private readonly SnapTransModule _module;
    private readonly SettingsService _settingsService;
    private readonly SnapTransSettings _settings;
    private bool _isInitializing = true;
    private IntPtr _captureHookId = IntPtr.Zero;
    private NativeMethods.LowLevelKeyboardProc? _captureHookProc;
    private bool _isHotkeyCaptureFocused;
    private long _lastCaptureAppliedTick;

    public SnapTransSettingsView(SnapTransModule module, SettingsService settingsService, SnapTransSettings settings)
    {
        InitializeComponent();
        _module = module;
        _settingsService = settingsService;
        _settings = settings;

        LoadSettingsToUi();
        _isInitializing = false;

        this.Unloaded += (_, _) =>
        {
            _isHotkeyCaptureFocused = false;
            StopCaptureKeyboardHook();
            _module.UpdateHotkeyRegistration();
        };
    }

    private void LoadSettingsToUi()
    {
        EnableSwitch.IsChecked = _settings.IsEnabled;
        UpdateHotkeyBoxDisplay();

        ProviderCombo.SelectedIndex = (int)_settings.Provider;

        TargetLangCombo.SelectedIndex = _settings.TargetLanguage switch
        {
            "ja" => 1,
            "en" => 2,
            "zh-Hans" or "zh-CN" => 3,
            "zh-Hant" or "zh-TW" => 4,
            "ko" => 5,
            "de" => 6,
            "fr" => 7,
            "es" => 8,
            _ => 0
        };

        DeepLApiKeyBox.Password = _settings.DeepLApiKey;
        GeminiApiKeyBox.Password = _settings.GeminiApiKey;
        OpenAiApiKeyBox.Password = _settings.OpenAiApiKey;

        AutoCopySwitch.IsChecked = _settings.AutoCopyToClipboard;
        CopySourceSwitch.IsChecked = _settings.CopyOcrToClipboard;
        CopyTranslatedSwitch.IsChecked = _settings.CopyTranslationToClipboard;
        AutoCopyOptionsPanel.Visibility = _settings.AutoCopyToClipboard ? Visibility.Visible : Visibility.Collapsed;
        AutoSpeakSwitch.IsChecked = _settings.AutoSpeakResult;

        EnableSelectionToolbarSwitch.IsChecked = _settings.EnableSelectionToolbar;
        SelectionToolbarOptionsPanel.Visibility = _settings.EnableSelectionToolbar ? Visibility.Visible : Visibility.Collapsed;
        EnableDoubleClickSwitch.IsChecked = _settings.EnableDoubleClickSelection;
        SelectionModifierCombo.SelectedIndex = _settings.SelectionToolbarModifier switch
        {
            "Ctrl" => 1,
            "Alt" => 2,
            "Shift" => 3,
            _ => 0
        };

        ApiKeysExpander.IsExpanded = _settings.Provider != TranslationProviderType.GoogleWeb;
    }

    private void SaveSettings()
    {
        if (_isInitializing) return;
        _settingsService.SetModuleSettings(_module.Id, _settings);
    }

    private void OnEnableSelectionToolbarChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = EnableSelectionToolbarSwitch.IsChecked == true;
        _settings.EnableSelectionToolbar = enabled;
        SelectionToolbarOptionsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        SaveSettings();
        _module.UpdateSelectionEngineState();
    }

    private void OnEnableDoubleClickChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.EnableDoubleClickSelection = EnableDoubleClickSwitch.IsChecked == true;
        SaveSettings();
    }

    private void OnSelectionModifierChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.SelectionToolbarModifier = SelectionModifierCombo.SelectedIndex switch
        {
            1 => "Ctrl",
            2 => "Alt",
            3 => "Shift",
            _ => "None"
        };
        SaveSettings();
    }

    private void OnEnableChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _module.IsEnabled = EnableSwitch.IsChecked == true;
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.Provider = (TranslationProviderType)ProviderCombo.SelectedIndex;
        ApiKeysExpander.IsExpanded = _settings.Provider != TranslationProviderType.GoogleWeb;
        SaveSettings();
    }

    private void OnTargetLangChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.TargetLanguage = TargetLangCombo.SelectedIndex switch
        {
            1 => "ja",
            2 => "en",
            3 => "zh-Hans",
            4 => "zh-Hant",
            5 => "ko",
            6 => "de",
            7 => "fr",
            8 => "es",
            _ => LocalizationService.SystemLanguageCode
        };
        SaveSettings();
    }

    private void OnApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.DeepLApiKey = DeepLApiKeyBox.Password;
        _settings.GeminiApiKey = GeminiApiKeyBox.Password;
        _settings.OpenAiApiKey = OpenAiApiKeyBox.Password;
        SaveSettings();
    }

    private bool _isSyncingCopySwitches = false;

    private void OnAutoCopyChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool isAutoCopy = AutoCopySwitch.IsChecked == true;
        _settings.AutoCopyToClipboard = isAutoCopy;
        AutoCopyOptionsPanel.Visibility = isAutoCopy ? Visibility.Visible : Visibility.Collapsed;

        // 親がONになった際に両方OFFの場合はデフォルトで翻訳後テキストをONにする
        if (isAutoCopy && CopySourceSwitch.IsChecked != true && CopyTranslatedSwitch.IsChecked != true)
        {
            _isSyncingCopySwitches = true;
            CopyTranslatedSwitch.IsChecked = true;
            _settings.CopyTranslationToClipboard = true;
            _settings.CopyOcrToClipboard = false;
            _isSyncingCopySwitches = false;
        }

        SaveSettings();
    }

    private void OnCopySourceChecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isSyncingCopySwitches) return;
        _isSyncingCopySwitches = true;
        CopyTranslatedSwitch.IsChecked = false;
        _settings.CopyOcrToClipboard = true;
        _settings.CopyTranslationToClipboard = false;
        _isSyncingCopySwitches = false;
        SaveSettings();
    }

    private void OnCopySourceUnchecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isSyncingCopySwitches) return;
        _settings.CopyOcrToClipboard = false;
        SaveSettings();
    }

    private void OnCopyTranslatedChecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isSyncingCopySwitches) return;
        _isSyncingCopySwitches = true;
        CopySourceSwitch.IsChecked = false;
        _settings.CopyTranslationToClipboard = true;
        _settings.CopyOcrToClipboard = false;
        _isSyncingCopySwitches = false;
        SaveSettings();
    }

    private void OnCopyTranslatedUnchecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _isSyncingCopySwitches) return;
        _settings.CopyTranslationToClipboard = false;
        SaveSettings();
    }

    private void OnAutoSpeakChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.AutoSpeakResult = AutoSpeakSwitch.IsChecked == true;
        SaveSettings();
    }

    private void UpdateHotkeyBoxDisplay()
    {
        HotkeyInputBox.Text = FormatHotkeyDisplay(
            _settings.HotkeyCtrl,
            _settings.HotkeyAlt,
            _settings.HotkeyShift,
            _settings.HotkeyWin,
            _settings.HotkeyKey,
            LocalizationService.Instance["Common_NotSet"]);
    }

    internal static string FormatHotkeyDisplay(
        bool ctrl,
        bool alt,
        bool shift,
        bool win,
        string? keyName,
        string notSetText)
    {
        if (string.IsNullOrWhiteSpace(keyName) || keyName.Equals("None", System.StringComparison.OrdinalIgnoreCase))
        {
            return notSetText;
        }

        var parts = new System.Collections.Generic.List<string>();
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (win) parts.Add("Win");
        parts.Add(FormatKeyForDisplay(keyName));

        return string.Join(" + ", parts);
    }

    internal static string FormatKeyForDisplay(string keyName)
    {
        string trimmed = keyName.Trim();
        if (trimmed.Length == 2 &&
            (trimmed[0] == 'D' || trimmed[0] == 'd') &&
            char.IsDigit(trimmed[1]))
        {
            return trimmed.Substring(1);
        }

        if (trimmed.Length == 7 &&
            trimmed.StartsWith("NumPad", System.StringComparison.OrdinalIgnoreCase) &&
            char.IsDigit(trimmed[6]))
        {
            return "Num" + trimmed.Substring(6);
        }

        return trimmed;
    }

    internal static Key ResolveActualKey(System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key;
        if (key == Key.System)
        {
            key = e.SystemKey;
        }

        if (key == Key.ImeProcessed)
        {
            key = e.ImeProcessedKey;
        }

        if (key == Key.DeadCharProcessed)
        {
            key = e.DeadCharProcessedKey;
        }

        return key;
    }

    internal static bool IsModifierOrPendingKey(Key key)
    {
        return key is Key.LeftCtrl or Key.RightCtrl or
                      Key.LeftAlt or Key.RightAlt or
                      Key.LeftShift or Key.RightShift or
                      Key.LWin or Key.RWin or
                      Key.None or Key.ImeProcessed or Key.DeadCharProcessed or Key.System;
    }

    private void ClearHotkeyInputFocus()
    {
        _isHotkeyCaptureFocused = false;
        StopCaptureKeyboardHook();
        Keyboard.ClearFocus();
        var scope = FocusManager.GetFocusScope(HotkeyInputBox);
        if (scope != null)
        {
            FocusManager.SetFocusedElement(scope, null);
        }
    }

    private void ApplyRegistrationResult(bool registered)
    {
        if (registered || !_module.IsEnabled || string.IsNullOrEmpty(_settings.HotkeyKey) || _settings.HotkeyKey == "None")
        {
            HotkeyStatusText.Text = string.Empty;
            HotkeyStatusText.Visibility = Visibility.Collapsed;
        }
        else
        {
            HotkeyStatusText.Text = "⚠ 他のアプリと競合しているため登録できませんでした";
            HotkeyStatusText.Visibility = Visibility.Visible;
        }
    }

    private void OnHotkeyInputBoxGotFocus(object sender, RoutedEventArgs e)
    {
        // 入力中に登録済みホットキーが横取りされるのを防ぐため一時解除
        _isHotkeyCaptureFocused = true;
        _module.SuspendHotkeyRegistration();
        HotkeyStatusText.Visibility = Visibility.Collapsed;
        HotkeyInputBox.Text = LocalizationService.Instance["Common_PressKeys"];
        StartCaptureKeyboardHook();
    }

    private void OnHotkeyInputBoxLostFocus(object sender, RoutedEventArgs e)
    {
        _isHotkeyCaptureFocused = false;
        StopCaptureKeyboardHook();
        UpdateHotkeyBoxDisplay();
        ApplyRegistrationResult(_module.UpdateHotkeyRegistration());
    }

    private void OnHotkeyInputBoxPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Alt キーを離した際にウィンドウのシステムメニューへフォーカスが飛ぶのを防止
        e.Handled = true;
    }

    private void OnHotkeyInputBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;

        var key = ResolveActualKey(e);
        var modifiers = Keyboard.Modifiers;
        bool ctrl = (modifiers & ModifierKeys.Control) != 0;
        bool alt = (modifiers & ModifierKeys.Alt) != 0 || e.Key == Key.System;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        bool win = (modifiers & ModifierKeys.Windows) != 0 ||
                   Keyboard.IsKeyDown(Key.LWin) ||
                   Keyboard.IsKeyDown(Key.RWin);

        HandleCapturedKey(key, ctrl, alt, shift, win);
    }

    private void HandleCapturedKey(Key key, bool ctrl, bool alt, bool shift, bool win)
    {
        if (key == Key.Escape && !ctrl && !alt && !shift && !win)
        {
            UpdateHotkeyBoxDisplay();
            ApplyRegistrationResult(_module.UpdateHotkeyRegistration());
            ClearHotkeyInputFocus();
            return;
        }

        if (key is Key.Delete or Key.Back && !ctrl && !alt && !shift && !win)
        {
            _settings.HotkeyKey = "None";
            _settings.HotkeyCtrl = false;
            _settings.HotkeyAlt = false;
            _settings.HotkeyShift = false;
            _settings.HotkeyWin = false;
            SaveSettings();
            ApplyRegistrationResult(_module.UpdateHotkeyRegistration());
            UpdateHotkeyBoxDisplay();
            ClearHotkeyInputFocus();
            return;
        }

        // 装飾キー単体・IME未確定キーの場合は途中経過を表示
        if (IsModifierOrPendingKey(key))
        {
            var tempParts = new System.Collections.Generic.List<string>();
            if (ctrl) tempParts.Add("Ctrl");
            if (alt) tempParts.Add("Alt");
            if (shift) tempParts.Add("Shift");
            if (win) tempParts.Add("Win");
            tempParts.Add("...");
            HotkeyInputBox.Text = string.Join(" + ", tempParts);
            return;
        }

        // PreviewKeyDown と低レベルフックの二重処理を抑止
        long now = Environment.TickCount64;
        if (now - _lastCaptureAppliedTick < 40)
        {
            return;
        }
        _lastCaptureAppliedTick = now;

        // メインキーが押されたのでホットキーとして確定（内部保存は Key enum 名で保持し表示時のみ整形）
        _settings.HotkeyCtrl = ctrl;
        _settings.HotkeyAlt = alt;
        _settings.HotkeyShift = shift;
        _settings.HotkeyWin = win;
        _settings.HotkeyKey = key.ToString();

        SaveSettings();
        bool registered = _module.UpdateHotkeyRegistration();
        UpdateHotkeyBoxDisplay();
        ApplyRegistrationResult(registered);
        ClearHotkeyInputFocus();
    }

    private void StartCaptureKeyboardHook()
    {
        if (_captureHookId != IntPtr.Zero) return;

        try
        {
            _captureHookProc = CaptureKeyboardHookCallback;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            var hModule = curModule != null ? NativeMethods.GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
            _captureHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _captureHookProc, hModule, 0);
        }
        catch
        {
            _captureHookId = IntPtr.Zero;
            _captureHookProc = null;
        }
    }

    private void StopCaptureKeyboardHook()
    {
        if (_captureHookId != IntPtr.Zero)
        {
            try
            {
                NativeMethods.UnhookWindowsHookEx(_captureHookId);
            }
            catch { }
            _captureHookId = IntPtr.Zero;
            _captureHookProc = null;
        }
    }

    private IntPtr CaptureKeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _isHotkeyCaptureFocused)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                uint vk = kbd.vkCode;

                // Alt+Tab 等のウィンドウ切替は OS 側を阻害しない
                if (vk != VkTab)
                {
                    var key = KeyInterop.KeyFromVirtualKey((int)vk);
                    bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                    bool alt = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0 || msg == NativeMethods.WM_SYSKEYDOWN;
                    bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                    bool win = (NativeMethods.GetAsyncKeyState((int)VkLWin) & 0x8000) != 0 ||
                               (NativeMethods.GetAsyncKeyState((int)VkRWin) & 0x8000) != 0;

                    // 非修飾キー（Alt+Q 等）なら PreviewKeyDown に届かない環境・IME/他アプリ干渉時でも確実に確定
                    if (!IsModifierOrPendingKey(key))
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (_isHotkeyCaptureFocused)
                            {
                                HandleCapturedKey(key, ctrl, alt, shift, win);
                            }
                        });
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_captureHookId, nCode, wParam, lParam);
    }

    private void OnClearHotkeyClicked(object sender, RoutedEventArgs e)
    {
        _settings.HotkeyKey = "None";
        _settings.HotkeyCtrl = false;
        _settings.HotkeyAlt = false;
        _settings.HotkeyShift = false;
        _settings.HotkeyWin = false;
        SaveSettings();
        ApplyRegistrationResult(_module.UpdateHotkeyRegistration());
        UpdateHotkeyBoxDisplay();
    }

    private void OnTriggerSnippingClicked(object sender, RoutedEventArgs e)
    {
        _module.TriggerSnipping();
    }
}
