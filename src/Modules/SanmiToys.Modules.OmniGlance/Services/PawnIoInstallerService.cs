using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;

namespace SanmiToys.Modules.OmniGlance.Services;

/// <summary>
/// PawnIO ドライバの自動インストール結果を表します。
/// </summary>
public readonly record struct PawnIoInstallResult(
    bool Success,
    bool NeedsRestart,
    string? ErrorMessage = null);

/// <summary>
/// Intel / AMD CPU ハードウェアセンサー読み取りに必要な署名済みドライバ（PawnIO）を
/// 公式リリースから自動ダウンロードしてサイレントインストールするサービス。
/// </summary>
public static class PawnIoInstallerService
{
    public const string OfficialWebsiteUrl = "https://pawnio.eu/";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/namazso/PawnIO.Setup/releases/latest";
    public const string DirectLatestDownloadUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";
    public const string SilentInstallArguments = "-install -silent";

    private static readonly HttpClient _httpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SanmiToys-App");
        return client;
    }

    /// <summary>
    /// レジストリまたはサービス登録を参照し、現時点で PawnIO ドライバがシステムに導入されているかを動的に確認します。
    /// （LibreHardwareMonitor の PawnIo.IsInstalled はプロセス起動時の静的キャッシュのため、インストール直後の検証に使用します）
    /// </summary>
    public static bool IsPawnIoRegisteredInSystem()
    {
        try
        {
            using var serviceKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            if (serviceKey != null) return true;
        }
        catch { }

        try
        {
            using var uninstallKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (uninstallKey != null) return true;
        }
        catch { }

        try
        {
            string driverPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "PawnIO",
                "PawnIO.sys");
            if (File.Exists(driverPath)) return true;
        }
        catch { }

        return HardwareSensorReader.IsPawnIoInstalled();
    }

    /// <summary>
    /// GitHub Releases API の JSON レスポンスから <c>PawnIO_setup.exe</c> のダウンロード URL を抽出します。
    /// 取得できない場合は公式の最新リダイレクト URL へフォールバックします。
    /// </summary>
    internal static string ExtractSetupDownloadUrlFromGitHubJson(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        if (asset.TryGetProperty("name", out var nameProp)
                            && string.Equals(nameProp.GetString(), "PawnIO_setup.exe", StringComparison.OrdinalIgnoreCase)
                            && asset.TryGetProperty("browser_download_url", out var urlProp))
                        {
                            string? url = urlProp.GetString();
                            if (!string.IsNullOrWhiteSpace(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            {
                                return url;
                            }
                        }
                    }
                }
            }
            catch
            {
                // パース失敗時はダイレクト URL へフォールバック
            }
        }

        return DirectLatestDownloadUrl;
    }

    /// <summary>
    /// ダウンロードされたバイナリが有効な Windows 実行ファイル（MZ ヘッダ・十分なサイズ）かを検証します。
    /// </summary>
    internal static bool IsValidPeExecutable(string filePath, long minimumBytes = 100 * 1024)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < minimumBytes) return false;

            using var fs = File.OpenRead(filePath);
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            return b0 == 'M' && b1 == 'Z';
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// PawnIO ドライバを自動ダウンロードし、サイレントインストールを実行します。
    /// 直接ダウンロードに失敗した場合は winget によるインストールも試行します。
    /// </summary>
    /// <param name="onPhaseChanged">進行フェーズ通知コールバック（"downloading" / "installing"）</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    public static async Task<PawnIoInstallResult> InstallAsync(
        Action<string>? onPhaseChanged = null,
        CancellationToken cancellationToken = default)
    {
        if (IsPawnIoRegisteredInSystem())
        {
            return new PawnIoInstallResult(true, NeedsRestart: !HardwareSensorReader.IsPawnIoInstalled());
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "SanmiToys");
        string installerPath = Path.Combine(tempDir, $"PawnIO_setup_{Environment.ProcessId}.exe");

        try
        {
            Directory.CreateDirectory(tempDir);
            onPhaseChanged?.Invoke("downloading");

            string downloadUrl = await ResolveDownloadUrlAsync(cancellationToken).ConfigureAwait(false);
            AppLogger.Info("OmniGlance", $"Downloading PawnIO installer from {downloadUrl}");

            bool downloaded = await DownloadFileAsync(downloadUrl, installerPath, cancellationToken).ConfigureAwait(false);
            if (!downloaded && !string.Equals(downloadUrl, DirectLatestDownloadUrl, StringComparison.OrdinalIgnoreCase))
            {
                downloaded = await DownloadFileAsync(DirectLatestDownloadUrl, installerPath, cancellationToken).ConfigureAwait(false);
            }

            if (downloaded && IsValidPeExecutable(installerPath))
            {
                onPhaseChanged?.Invoke("installing");
                int exitCode = await RunInstallerAsync(installerPath, cancellationToken).ConfigureAwait(false);
                AppLogger.Info("OmniGlance", $"PawnIO_setup.exe exited with code {exitCode}");

                if (exitCode == 0 || IsPawnIoRegisteredInSystem())
                {
                    return new PawnIoInstallResult(true, NeedsRestart: true);
                }
            }

            // フォールバック: winget による自動インストールを試行
            onPhaseChanged?.Invoke("installing");
            AppLogger.Info("OmniGlance", "Direct PawnIO install did not succeed; attempting winget fallback.");
            int wingetExit = await RunWingetFallbackAsync(cancellationToken).ConfigureAwait(false);
            AppLogger.Info("OmniGlance", $"winget PawnIO install exited with code {wingetExit}");

            if (wingetExit == 0 || IsPawnIoRegisteredInSystem())
            {
                return new PawnIoInstallResult(true, NeedsRestart: true);
            }

            return new PawnIoInstallResult(false, NeedsRestart: false, ErrorMessage: "Installer did not complete successfully.");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OmniGlance", $"PawnIO auto-install error: {ex.Message}");
            return new PawnIoInstallResult(false, NeedsRestart: false, ErrorMessage: ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(installerPath)) File.Delete(installerPath);
            }
            catch { }
        }
    }

    private static async Task<string> ResolveDownloadUrlAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            string json = await _httpClient.GetStringAsync(LatestReleaseApiUrl, cts.Token).ConfigureAwait(false);
            return ExtractSetupDownloadUrlFromGitHubJson(json);
        }
        catch
        {
            return DirectLatestDownloadUrl;
        }
    }

    private static async Task<bool> DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;

            await using var src = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OmniGlance", $"Failed to download PawnIO installer ({url}): {ex.Message}");
            return false;
        }
    }

    private static async Task<int> RunInstallerAsync(string installerPath, CancellationToken cancellationToken)
    {
        bool alreadyAdmin = ElevationHelper.IsRunningAsAdministrator;
        var psi = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = SilentInstallArguments,
            UseShellExecute = !alreadyAdmin,
            CreateNoWindow = alreadyAdmin,
            WindowStyle = ProcessWindowStyle.Hidden,
            Verb = alreadyAdmin ? string.Empty : "runas"
        };

        using var proc = Process.Start(psi);
        if (proc == null) return -1;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));
        await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static async Task<int> RunWingetFallbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = "install --id namazso.PawnIO -e --silent --accept-source-agreements --accept-package-agreements",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return -1;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
