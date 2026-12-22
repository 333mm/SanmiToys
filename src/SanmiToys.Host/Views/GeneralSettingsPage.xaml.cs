using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SanmiToys.Core.Services;
using SanmiToys.Host.Services;
using Wpf.Ui.Controls;

namespace SanmiToys.Host.Views;

public partial class GeneralSettingsPage : Page
{
    private bool _isInitializing = true;
    private bool _updateBusy;
    private string? _updateReleaseUrl;

    // サポート用URL
    private const string SUPPORT_OFUSE_URL = "https://ofuse.me/d3a3316d";
    private const string SUPPORT_KOFI_URL = "https://ko-fi.com/sanmiri";

    public GeneralSettingsPage()
    {
        InitializeComponent();

        // バージョン情報表示
        AppVersionText.Text = $"SanmiToys v{UpdateService.Instance.GetCurrentVersionString()}";
        UpdateVersionText.Text = AppVersionText.Text;

        // 言語一覧設定（先にインスタンスを初期化してシステム言語表記を反映）
        var currentLang = LocalizationService.Instance.CurrentLanguageCode;
        LanguageCombo.ItemsSource = LocalizationService.SupportedLanguages;
        var selectedOpt = LocalizationService.SupportedLanguages.FirstOrDefault(l => l.Code == currentLang)
                          ?? LocalizationService.SupportedLanguages[0];
        LanguageCombo.SelectedItem = selectedOpt;

        // スタートアップ＆トレイ設定
        StartupSwitch.IsChecked = StartupManager.IsStartupEnabled();
        RunAsAdminStartupSwitch.IsChecked = StartupManager.IsRunAsAdminOnStartupEnabled();
        MinimizeToTraySwitch.IsChecked = SettingsService.Instance.GetGeneralSetting("MinimizeToTray", true);
        NotifyOnUpdateSwitch.IsChecked = SettingsService.Instance.GetGeneralSetting("NotifyOnUpdate", true);
        PreDownloadSwitch.IsChecked = SettingsService.Instance.GetGeneralSetting(UpdateService.PreDownloadSetting, false);
        PreDownloadOptions.Visibility = UpdateService.Instance.CanPreDownloadUpdates ? Visibility.Visible : Visibility.Collapsed;

        // Microsoft Store版ではストアがアップデートを管理するためセクションを非表示
        if (UpdateService.IsStoreMode)
        {
            UpdatesSectionPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            Loaded += (_, _) =>
            {
                UpdateService.Instance.UpdatePrepared += OnUpdatePrepared;
                UpdateService.Instance.UpdateFound += OnUpdateFound;
                if (!_updateBusy && UpdateService.Instance.LatestResult is { } result)
                    ShowUpdateResult(result);
            };
            Unloaded += (_, _) =>
            {
                UpdateService.Instance.UpdatePrepared -= OnUpdatePrepared;
                UpdateService.Instance.UpdateFound -= OnUpdateFound;
            };
        }

        _isInitializing = false;
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;

        if (LanguageCombo.SelectedItem is LanguageOption option)
        {
            LocalizationService.Instance.CurrentLanguageCode = option.Code;
        }
    }

    private void OnStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enable = StartupSwitch.IsChecked == true;
        StartupManager.SetStartup(enable);
        if (!enable)
        {
            _isInitializing = true;
            RunAsAdminStartupSwitch.IsChecked = false;
            _isInitializing = false;
        }
    }

    private void OnRunAsAdminStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enable = RunAsAdminStartupSwitch.IsChecked == true;

        if (enable && !SanmiToys.Core.Helpers.ElevationHelper.IsRunningAsAdministrator)
        {
            // 非管理者状態から ON にした場合は UAC 昇格再起動してタスクスケジューラ登録を完了させる
            SettingsService.Instance.SetGeneralSetting(StartupManager.RunAsAdminSettingKey, true);
            SettingsService.Instance.Flush();
            if (!SanmiToys.Core.Helpers.ElevationHelper.RestartAsAdministrator("GeneralSettings"))
            {
                // UAC キャンセル時は元に戻す
                SettingsService.Instance.SetGeneralSetting(StartupManager.RunAsAdminSettingKey, false);
                _isInitializing = true;
                RunAsAdminStartupSwitch.IsChecked = false;
                _isInitializing = false;
            }
            return;
        }

        StartupManager.SetRunAsAdminOnStartup(enable);
        if (enable)
        {
            _isInitializing = true;
            StartupSwitch.IsChecked = true;
            _isInitializing = false;
        }
    }

    private void OnMinimizeToTrayChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SettingsService.Instance.SetGeneralSetting("MinimizeToTray", MinimizeToTraySwitch.IsChecked == true);
    }

    private void OnNotifyOnUpdateChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SettingsService.Instance.SetGeneralSetting("NotifyOnUpdate", NotifyOnUpdateSwitch.IsChecked == true);
    }

    private async void OnPreDownloadChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = PreDownloadSwitch.IsChecked == true;
        SettingsService.Instance.SetGeneralSetting(UpdateService.PreDownloadSetting, enabled);
        if (enabled && UpdateService.Instance.LatestResult is { } result)
            await UpdateService.Instance.TryPrepareUpdateAsync(result);
    }

    private void OnUpdatePrepared() => Dispatcher.InvokeAsync(() =>
    {
        if (!_updateBusy && IsLoaded && UpdateService.Instance.LatestResult is { } result)
            ShowUpdateResult(result);
    });

    private async void OnCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        _updateBusy = true;
        CheckUpdatesBtn.IsEnabled = false;
        ApplyUpdateBtn.Visibility = Visibility.Collapsed;
        OpenUpdateReleaseBtn.Visibility = Visibility.Collapsed;
        UpdateProgressRing.Visibility = Visibility.Visible;
        UpdateInfoBar.IsOpen = false;

        try
        {
            ShowUpdateResult(await UpdateService.Instance.CheckForUpdatesAsync());
        }
        catch (Exception ex)
        {
            AppLogger.Warn("GeneralSettings", $"Update check failed: {ex.Message}");
            ShowUpdateError("General_UpdateError");
        }
        finally
        {
            _updateBusy = false;
            CheckUpdatesBtn.IsEnabled = true;
            UpdateProgressRing.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowUpdateResult(UpdateCheckResult result)
    {
        var loc = LocalizationService.Instance;
        ApplyUpdateBtn.Visibility = result.HasUpdate && result.IsVelopack ? Visibility.Visible : Visibility.Collapsed;
        OpenUpdateReleaseBtn.Visibility = result.HasUpdate && !string.IsNullOrWhiteSpace(result.ReleaseUrl)
            ? Visibility.Visible : Visibility.Collapsed;
        _updateReleaseUrl = result.ReleaseUrl;
        UpdateInfoBar.Title = loc["General_UpdatesSection"];
        UpdateInfoBar.IsOpen = true;

        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            ShowUpdateError("General_UpdateError");
        }
        else if (result.HasUpdate)
        {
            UpdateInfoBar.Severity = InfoBarSeverity.Success;
            string key = result.IsVelopack && UpdateService.Instance.IsUpdatePrepared(result.LatestVersion)
                ? "General_UpdatePrepared" : "General_UpdateAvailable";
            UpdateInfoBar.Message = string.Format(loc[key], result.LatestVersion);
        }
        else
        {
            UpdateInfoBar.Severity = InfoBarSeverity.Informational;
            UpdateInfoBar.Message = string.Format(loc["General_UpToDate"], result.CurrentVersion);
        }
    }

    private void ShowUpdateError(string message)
    {
        UpdateInfoBar.IsOpen = true;
        UpdateInfoBar.Title = LocalizationService.Instance["General_UpdatesSection"];
        UpdateInfoBar.Severity = InfoBarSeverity.Error;
        UpdateInfoBar.Message = LocalizationService.Instance[message];
    }

    private void OnOpenUpdateReleaseClicked(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_updateReleaseUrl)) OpenUrl(_updateReleaseUrl);
    }

    private async void OnApplyUpdateClicked(object sender, RoutedEventArgs e)
    {
        _updateBusy = true;
        ApplyUpdateBtn.IsEnabled = false;
        CheckUpdatesBtn.IsEnabled = false;
        UpdateProgressRing.Visibility = Visibility.Visible;
        UpdateInfoBar.IsOpen = true;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        var loc = LocalizationService.Instance;
        UpdateInfoBar.Title = loc["General_UpdatesSection"];
        UpdateInfoBar.Message = loc["Nav_ApplyingUpdate"];

        try
        {
            bool applied = await UpdateService.Instance.DownloadAndApplyVelopackUpdateAsync(percent =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (_updateBusy)
                        UpdateInfoBar.Message = string.Format(loc["General_UpdatingMessage"], percent);
                });
            });

            if (!applied)
                ShowUpdateError("Nav_UpdateFailed");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("GeneralSettings", $"Update failed: {ex.Message}");
            ShowUpdateError("Nav_UpdateFailed");
        }
        finally
        {
            _updateBusy = false;
            ApplyUpdateBtn.IsEnabled = true;
            CheckUpdatesBtn.IsEnabled = true;
            UpdateProgressRing.Visibility = Visibility.Collapsed;
        }
    }

    private void OnUpdateFound(UpdateCheckResult _) => OnUpdatePrepared();

    private void OnSupportOfuseClicked(object sender, RoutedEventArgs e)
    {
        OpenUrl(SUPPORT_OFUSE_URL);
    }

    private void OnSupportKoFiClicked(object sender, RoutedEventArgs e)
    {
        OpenUrl(SUPPORT_KOFI_URL);
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to open URL {url}: {ex.Message}");
        }
    }
}
