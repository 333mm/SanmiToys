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

    // サポート用URL
    private const string SUPPORT_OFUSE_URL = "https://ofuse.me/d3a3316d";
    private const string SUPPORT_KOFI_URL = "https://ko-fi.com/sanmiri";

    public GeneralSettingsPage()
    {
        InitializeComponent();

        // バージョン情報表示
        AppVersionText.Text = $"SanmiToys v{UpdateService.Instance.GetCurrentVersionString()}";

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

        // Microsoft Store版ではストアがアップデートを管理するためセクションを非表示
        if (UpdateService.IsStoreMode)
        {
            UpdatesSectionPanel.Visibility = Visibility.Collapsed;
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

    private async void OnCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        ApplyUpdateBtn.Visibility = Visibility.Collapsed;
        UpdateProgressRing.Visibility = Visibility.Visible;
        UpdateInfoBar.IsOpen = false;

        try
        {
            var result = await UpdateService.Instance.CheckForUpdatesAsync();

            UpdateInfoBar.IsOpen = true;
            if (!string.IsNullOrEmpty(result.ErrorMessage))
            {
                UpdateInfoBar.Severity = InfoBarSeverity.Error;
                UpdateInfoBar.Title = LocalizationService.Instance["General_UpdatesSection"];
                UpdateInfoBar.Message = LocalizationService.Instance["General_UpdateError"];
            }
            else if (result.HasUpdate)
            {
                UpdateInfoBar.Severity = InfoBarSeverity.Success;
                UpdateInfoBar.Title = LocalizationService.Instance["General_UpdatesSection"];
                UpdateInfoBar.Message = string.Format(LocalizationService.Instance["General_UpdateAvailable"], result.LatestVersion);

                if (result.IsVelopack)
                {
                    ApplyUpdateBtn.Visibility = Visibility.Visible;
                }
                else if (!string.IsNullOrEmpty(result.ReleaseUrl))
                {
                    OpenUrl(result.ReleaseUrl);
                }
            }
            else
            {
                UpdateInfoBar.Severity = InfoBarSeverity.Informational;
                UpdateInfoBar.Title = LocalizationService.Instance["General_UpdatesSection"];
                UpdateInfoBar.Message = string.Format(LocalizationService.Instance["General_UpToDate"], result.CurrentVersion);
            }
        }
        catch (Exception ex)
        {
            UpdateInfoBar.IsOpen = true;
            UpdateInfoBar.Severity = InfoBarSeverity.Error;
            UpdateInfoBar.Title = LocalizationService.Instance["General_UpdatesSection"];
            UpdateInfoBar.Message = ex.Message;
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
            UpdateProgressRing.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnApplyUpdateClicked(object sender, RoutedEventArgs e)
    {
        ApplyUpdateBtn.IsEnabled = false;
        CheckUpdatesBtn.IsEnabled = false;
        UpdateProgressRing.Visibility = Visibility.Visible;
        UpdateInfoBar.IsOpen = true;
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Title = LocalizationService.Instance["General_UpdatesSection"];
        UpdateInfoBar.Message = string.Format(LocalizationService.Instance["General_UpdatingMessage"], 0);

        try
        {
            await UpdateService.Instance.DownloadAndApplyVelopackUpdateAsync(percent =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    UpdateInfoBar.Message = string.Format(LocalizationService.Instance["General_UpdatingMessage"], percent);
                });
            });
        }
        catch (Exception ex)
        {
            UpdateInfoBar.Severity = InfoBarSeverity.Error;
            UpdateInfoBar.Message = ex.Message;
            ApplyUpdateBtn.IsEnabled = true;
            CheckUpdatesBtn.IsEnabled = true;
            UpdateProgressRing.Visibility = Visibility.Collapsed;
        }
    }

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
