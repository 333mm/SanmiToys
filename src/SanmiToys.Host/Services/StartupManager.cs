using System;
using System.Diagnostics;
using Microsoft.Win32;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;

namespace SanmiToys.Host.Services;

/// <summary>
/// Windows 起動時の自動起動（通常レジストリ Run / 管理者権限タスクスケジューラ）を統合管理します。
/// </summary>
public static class StartupManager
{
    private const string AppName = "SanmiToys";
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunAsAdminSettingKey = "RunAsAdminOnStartup";

    public static bool IsRunAsAdminOnStartupEnabled()
        => SettingsService.Instance.GetGeneralSetting(RunAsAdminSettingKey, false);

    public static bool IsStartupEnabled()
    {
        if (IsRunRegistryEnabled()) return true;
        if (IsRunAsAdminOnStartupEnabled() && ElevationHelper.IsElevatedAutoStartTaskEnabled()) return true;
        return false;
    }

    private static bool IsRunRegistryEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
            return key?.GetValue(AppName) != null;
        }
        catch
        {
            return false;
        }
    }

    private static void SetRunRegistry(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true);
            if (key == null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    key.SetValue(AppName, $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue(AppName, false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StartupManager] Registry error: {ex.Message}");
        }
    }

    /// <summary>
    /// Windows 自動起動の ON/OFF を切り替えます。
    /// 管理者権限自動起動が有効かつ管理者実行中の場合は、UAC 不要のタスクスケジューラ起動を登録します。
    /// </summary>
    public static void SetStartup(bool enable)
    {
        if (!enable)
        {
            SetRunRegistry(false);
            SettingsService.Instance.SetGeneralSetting(RunAsAdminSettingKey, false);
            if (ElevationHelper.IsRunningAsAdministrator)
            {
                ElevationHelper.DisableElevatedAutoStartTask();
            }
            return;
        }

        if (IsRunAsAdminOnStartupEnabled() && ElevationHelper.IsRunningAsAdministrator)
        {
            if (ElevationHelper.EnableElevatedAutoStartTask())
            {
                // 二重起動防止のため通常 Run エントリを削除
                SetRunRegistry(false);
                AppLogger.Info("Startup", "Registered elevated Task Scheduler auto-start (RunLevel=HighestAvailable).");
                return;
            }
        }

        SetRunRegistry(true);
    }

    /// <summary>
    /// 管理者権限で自動起動する設定を切り替えます。
    /// </summary>
    public static void SetRunAsAdminOnStartup(bool enable)
    {
        SettingsService.Instance.SetGeneralSetting(RunAsAdminSettingKey, enable);

        if (enable)
        {
            if (ElevationHelper.IsRunningAsAdministrator)
            {
                if (ElevationHelper.EnableElevatedAutoStartTask())
                {
                    SetRunRegistry(false);
                    AppLogger.Info("Startup", "Switched auto-start to elevated Task Scheduler task.");
                }
            }
        }
        else
        {
            bool wasStartupEnabled = IsStartupEnabled();
            if (ElevationHelper.IsRunningAsAdministrator)
            {
                ElevationHelper.DisableElevatedAutoStartTask();
            }
            if (wasStartupEnabled)
            {
                SetRunRegistry(true);
            }
        }
    }

    /// <summary>
    /// 管理者権限起動時に呼び出され、管理者自動起動設定が ON であればタスクスケジューラの実行パスを最新化します。
    /// </summary>
    public static void SyncElevatedAutoStartIfAdmin()
    {
        if (!ElevationHelper.IsRunningAsAdministrator) return;
        if (!IsRunAsAdminOnStartupEnabled()) return;

        if (ElevationHelper.EnableElevatedAutoStartTask())
        {
            SetRunRegistry(false);
            AppLogger.Info("Startup", "Synced elevated Task Scheduler auto-start task.");
        }
    }
}
