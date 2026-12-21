using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace SanmiToys.Core.Helpers;

/// <summary>
/// 管理者権限（UAC）の判定、管理者権限での再起動、および Windows タスクスケジューラによる
/// UAC ダイアログなしの管理者権限自動起動（RunLevel=HighestAvailable）を管理するヘルパー。
/// </summary>
public static class ElevationHelper
{
    public const string ElevatedStartupTaskName = "SanmiToysElevatedStartup";
    public const string ElevatedRestartArg = "--elevated-restart";
    public const string NavigateArgPrefix = "--navigate";

    private static readonly Lazy<bool> _isRunningAsAdmin = new(CheckRunningAsAdministrator);
    private static int _isElevationPromptOpen;

    /// <summary>
    /// テスト用フック: 管理者権限判定を差し替えて検証可能にします。
    /// </summary>
    internal static bool? IsRunningAsAdminOverrideForTest { get; set; }

    /// <summary>
    /// テスト用フック: 管理者権限確認ダイアログのユーザー応答を差し替えて検証可能にします。
    /// </summary>
    internal static Func<string, bool>? PromptConfirmOverrideForTest { get; set; }

    /// <summary>
    /// 現在のプロセスが管理者権限で実行されているかどうかを返します。
    /// </summary>
    public static bool IsRunningAsAdministrator => IsRunningAsAdminOverrideForTest ?? _isRunningAsAdmin.Value;

    /// <summary>
    /// 管理者権限で再起動する際に、既存プロセスを安全に終了させるためのフック（App 起動時に登録）。
    /// </summary>
    public static Action? RequestGracefulShutdownForRestart { get; set; }

    private static bool CheckRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// UAC 昇格プロンプトを表示して現在の実行ファイルを管理者権限で再起動します。
    /// ユーザーが UAC をキャンセルした場合は false を返します。
    /// </summary>
    /// <param name="navigateModuleId">再起動後に自動で開くモジュール ID（例: "OmniGlance"）</param>
    public static bool RestartAsAdministrator(string? navigateModuleId = null)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        string args = ElevatedRestartArg;
        if (!string.IsNullOrWhiteSpace(navigateModuleId))
        {
            args += $" {NavigateArgPrefix} {navigateModuleId}";
        }

        try
        {
            bool alreadyAdmin = IsRunningAsAdministrator;
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = true,
                Verb = alreadyAdmin ? string.Empty : "runas",
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };

            Process.Start(psi);
            RequestGracefulShutdownForRestart?.Invoke();
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: ユーザーが UAC ダイアログで「いいえ」を選択
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// CPU 温度・GPU 温度・消費電力など正確なハードウェアセンサー取得に管理者権限が必要なオプションが
    /// 有効化された際、非管理者状態であれば管理者権限での再起動＋自動起動昇格を確認します。
    /// </summary>
    /// <param name="navigateModuleId">再起動後に戻すモジュール ID</param>
    /// <returns>昇格再起動が開始された場合は true</returns>
    public static bool PromptElevationForAccurateSensors(string navigateModuleId = "OmniGlance")
    {
        if (IsRunningAsAdministrator) return false;
        if (System.Threading.Interlocked.CompareExchange(ref _isElevationPromptOpen, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            bool confirmed;
            if (PromptConfirmOverrideForTest != null)
            {
                confirmed = PromptConfirmOverrideForTest(navigateModuleId);
                return confirmed;
            }

            var loc = SanmiToys.Core.Services.LocalizationService.Instance;
            string title = loc["OmniGlance_AdminPrompt_Title"];
            string body = loc["OmniGlance_AdminPrompt_Body"];

            var result = System.Windows.MessageBox.Show(
                body,
                title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);

            confirmed = result == System.Windows.MessageBoxResult.Yes;
            if (!confirmed)
            {
                return false;
            }

            var settingsSvc = SanmiToys.Core.Services.SettingsService.Instance;
            bool prevFlag = settingsSvc.GetGeneralSetting("RunAsAdminOnStartup", false);
            settingsSvc.SetGeneralSetting("RunAsAdminOnStartup", true);
            settingsSvc.Flush();

            if (!RestartAsAdministrator(navigateModuleId))
            {
                settingsSvc.SetGeneralSetting("RunAsAdminOnStartup", prevFlag);
                return false;
            }

            return true;
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _isElevationPromptOpen, 0);
        }
    }

    /// <summary>
    /// 管理者権限での自動起動用 Windows タスクスケジューラ定義 XML を生成します。
    /// バッテリー駆動時でも起動し、72 時間実行制限で強制終了されない設定を含みます。
    /// </summary>
    internal static string BuildElevatedTaskXml(string userId, string exePath, string arguments = "--minimized")
    {
        string escapedUser = SecurityElement.Escape(userId) ?? string.Empty;
        string escapedExe = SecurityElement.Escape(exePath) ?? string.Empty;
        string escapedArgs = SecurityElement.Escape(arguments) ?? string.Empty;
        string workingDir = SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? string.Empty) ?? string.Empty;

        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Start SanmiToys with elevated privileges on user logon for accurate hardware temperature monitoring.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{escapedUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escapedExe}</Command>
      <Arguments>{escapedArgs}</Arguments>
      <WorkingDirectory>{workingDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
    }

    /// <summary>
    /// 管理者権限自動起動タスクがタスクスケジューラに登録されているかを確認します。
    /// </summary>
    public static bool IsElevatedAutoStartTaskEnabled()
    {
        return RunSchtasks($"/Query /TN \"{ElevatedStartupTaskName}\"") == 0;
    }

    /// <summary>
    /// 管理者権限で自動起動するためのタスクスケジューラエントリを登録・更新します（管理者権限が必要）。
    /// </summary>
    public static bool EnableElevatedAutoStartTask(string? exePath = null)
    {
        if (!IsRunningAsAdministrator) return false;

        string targetExe = string.IsNullOrWhiteSpace(exePath) ? (Environment.ProcessPath ?? string.Empty) : exePath;
        if (string.IsNullOrWhiteSpace(targetExe) || !File.Exists(targetExe)) return false;

        string? tempXml = null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            string userId = identity.Name;
            string xml = BuildElevatedTaskXml(userId, targetExe, "--minimized");

            tempXml = Path.Combine(Path.GetTempPath(), $"sanmitoys_elevated_task_{Environment.ProcessId}.xml");
            File.WriteAllText(tempXml, xml, Encoding.Unicode);

            int exitCode = RunSchtasks($"/Create /TN \"{ElevatedStartupTaskName}\" /XML \"{tempXml}\" /F");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tempXml != null)
            {
                try { File.Delete(tempXml); } catch { }
            }
        }
    }

    /// <summary>
    /// 管理者権限自動起動タスクをタスクスケジューラから削除します。
    /// </summary>
    public static bool DisableElevatedAutoStartTask()
    {
        int exitCode = RunSchtasks($"/Delete /TN \"{ElevatedStartupTaskName}\" /F");
        return exitCode == 0;
    }

    private static int RunSchtasks(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return -1;
            proc.WaitForExit(5000);
            return proc.HasExited ? proc.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }
}
