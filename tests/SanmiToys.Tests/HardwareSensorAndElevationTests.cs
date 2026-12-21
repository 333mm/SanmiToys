using System;
using System.IO;
using System.Xml.Linq;
using SanmiToys.Core.Helpers;
using SanmiToys.Core.Services;
using SanmiToys.Modules.OmniGlance.Services;
using Wpf.Ui.Controls;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// 高精度ハードウェア温度センサー選択ロジックおよび管理者権限自動起動タスク生成の単体テスト。
/// </summary>
public class HardwareSensorAndElevationTests
{
    [Fact]
    public void HardwareSensorReader_SelectBestCpuTemperature_PrioritizesIntelPackageAndAmdTdie()
    {
        // Intel: CPU Package を最優先し、Distance to TjMax を無視すること
        var intelSensors = new (string Name, float Value)[]
        {
            ("Core #0 Distance to TjMax", 48.0f),
            ("CPU Core #0", 54.0f),
            ("Core Average", 55.2f),
            ("CPU Package", 58.6f)
        };
        Assert.Equal(58.6, HardwareSensorReader.SelectBestCpuTemperature(intelSensors));

        // AMD Ryzen: Core (Tctl/Tdie) を最優先すること
        var amdSensors = new (string Name, float Value)[]
        {
            ("CCD1 (Tdie)", 61.5f),
            ("Core (Tctl/Tdie)", 64.2f),
            ("Core Average", 59.0f)
        };
        Assert.Equal(64.2, HardwareSensorReader.SelectBestCpuTemperature(amdSensors));

        // 異常値 (0℃ / 200℃ / NaN) は除外すること
        var invalidSensors = new (string Name, float Value)[]
        {
            ("CPU Package", 0f),
            ("Core Average", float.NaN),
            ("Core Max", 200f)
        };
        Assert.Null(HardwareSensorReader.SelectBestCpuTemperature(invalidSensors));
    }

    [Fact]
    public void HardwareSensorReader_SelectBestGpuTemperature_PrefersGpuCoreOverHotSpot()
    {
        var gpuSensors = new (string Name, float Value)[]
        {
            ("GPU Hot Spot", 79.4f),
            ("GPU Memory Junction", 74.0f),
            ("GPU Core", 63.8f)
        };
        Assert.Equal(63.8, HardwareSensorReader.SelectBestGpuTemperature(gpuSensors));

        // 複数 GPU (iGPU + dGPU) では温度が高い方 (アクティブ GPU Core) を優先
        var dualGpuSensors = new (string Name, float Value)[]
        {
            ("GPU Core", 42.0f),
            ("GPU Core", 67.3f)
        };
        Assert.Equal(67.3, HardwareSensorReader.SelectBestGpuTemperature(dualGpuSensors));
    }

    [Fact]
    public void HardwareSensorReader_SelectBestCpuPowerWatts_PrefersPlatformAndAvoidsDoubleCountingCores()
    {
        // Intel RAPL: Platform (PSys) + Package + Cores + Memory が同時存在する場合、
        // Package + Memory のみ採用し Cores を二重計上しないこと
        var intelPowers = new (string Name, float Value)[]
        {
            ("CPU Package", 28.4f),
            ("CPU Cores", 21.0f),
            ("CPU Memory", 3.6f),
            ("CPU Platform", 54.2f)
        };
        var (platformW, cpuPkgW) = HardwareSensorReader.SelectBestCpuPowerWatts(intelPowers);
        Assert.Equal(54.2, platformW);
        Assert.Equal(32.0, cpuPkgW);

        // AMD Ryzen: Package のみ存在
        var amdPowers = new (string Name, float Value)[]
        {
            ("Package", 45.5f),
            ("Core #0", 5.2f),
            ("Core #1", 4.8f)
        };
        var (amdPlatform, amdCpu) = HardwareSensorReader.SelectBestCpuPowerWatts(amdPowers);
        Assert.Null(amdPlatform);
        Assert.Equal(45.5, amdCpu);
    }

    [Fact]
    public void HardwareSensorReader_SelectBestGpuPowerWatts_PrefersBoardTotalPowerOverCore()
    {
        var gpuPowers = new (string Name, float Value)[]
        {
            ("GPU Core", 95.0f),
            ("GPU Package", 132.6f)
        };
        Assert.Equal(132.6, HardwareSensorReader.SelectBestGpuPowerWatts(gpuPowers));

        var amdGpuPowers = new (string Name, float Value)[]
        {
            ("GPU PPT", 148.2f),
            ("GPU ASIC", 118.0f)
        };
        Assert.Equal(148.2, HardwareSensorReader.SelectBestGpuPowerWatts(amdGpuPowers));
    }

    [Fact]
    public void ElevationPromptPolicy_OnlyTriggersForTempAndPowerWhenNotAdmin()
    {
        Assert.True(OmniTrayIconManager.RequiresElevationForAccurateReading(OmniTrayIconManager.KeyCpuTemp));
        Assert.True(OmniTrayIconManager.RequiresElevationForAccurateReading(OmniTrayIconManager.KeyGpuTemp));
        Assert.True(OmniTrayIconManager.RequiresElevationForAccurateReading(OmniTrayIconManager.KeyPowerUsage));
        Assert.False(OmniTrayIconManager.RequiresElevationForAccurateReading(OmniTrayIconManager.KeyCpuUsage));
        Assert.False(OmniTrayIconManager.RequiresElevationForAccurateReading(OmniTrayIconManager.KeyRamUsage));
        Assert.False(OmniTrayIconManager.RequiresElevationForAccurateReading(OmniTrayIconManager.KeyBatteryPrefix + "MOUSE"));

        var prevAdmin = ElevationHelper.IsRunningAsAdminOverrideForTest;
        var prevPrompt = ElevationHelper.PromptConfirmOverrideForTest;
        try
        {
            int promptCalls = 0;
            ElevationHelper.PromptConfirmOverrideForTest = _ =>
            {
                promptCalls++;
                return false;
            };

            // すでに管理者権限のときは確認ダイアログを出さないこと
            ElevationHelper.IsRunningAsAdminOverrideForTest = true;
            Assert.False(ElevationHelper.PromptElevationForAccurateSensors("OmniGlance"));
            Assert.Equal(0, promptCalls);

            // 非管理者状態のときは確認ダイアログが出ること
            ElevationHelper.IsRunningAsAdminOverrideForTest = false;
            ElevationHelper.PromptElevationForAccurateSensors("OmniGlance");
            Assert.Equal(1, promptCalls);
        }
        finally
        {
            ElevationHelper.IsRunningAsAdminOverrideForTest = prevAdmin;
            ElevationHelper.PromptConfirmOverrideForTest = prevPrompt;
        }
    }

    [Fact]
    public void ElevationHelper_BuildElevatedTaskXml_ProducesValidHighestAvailableTaskDefinition()
    {
        string xml = ElevationHelper.BuildElevatedTaskXml(
            @"DESKTOP\User&Test",
            @"C:\Program Files\SanmiToys\SanmiToys.Host.exe",
            "--minimized");

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal(@"C:\Program Files\SanmiToys\SanmiToys.Host.exe", doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal("--minimized", doc.Descendants(ns + "Arguments").Single().Value);
        Assert.Equal(@"DESKTOP\User&Test", doc.Descendants(ns + "Principal").Single().Element(ns + "UserId")!.Value);
    }

    [Fact]
    public void AdminSensorUiSymbols_AreValidWpfUiSymbols()
    {
        Assert.True(Enum.IsDefined(typeof(SymbolRegular), SymbolRegular.Shield24));
        Assert.True(Enum.IsDefined(typeof(SymbolRegular), SymbolRegular.ShieldError24));
        Assert.True(Enum.IsDefined(typeof(SymbolRegular), SymbolRegular.ShieldCheckmark24));
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hant")]
    [InlineData("ko")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    public void AdminSensorLocalizationKeys_ResolveAcrossAllLanguages(string langCode)
    {
        var loc = new LocalizationService();
        loc.SetTemporaryLanguage(langCode);

        string[] keys =
        {
            "OmniGlance_AdminSensor_NeededTitle",
            "OmniGlance_AdminSensor_NeededDesc",
            "OmniGlance_AdminSensor_RestartBtn",
            "OmniGlance_AdminSensor_ActiveTitle",
            "OmniGlance_AdminSensor_ActiveDesc",
            "OmniGlance_AdminSensor_PawnIoTitle",
            "OmniGlance_AdminSensor_PawnIoDesc",
            "OmniGlance_AdminSensor_PawnIoBtn",
            "OmniGlance_AdminSensor_PawnIoDownloading",
            "OmniGlance_AdminSensor_PawnIoInstalling",
            "OmniGlance_AdminSensor_PawnIoRestarting",
            "OmniGlance_AdminSensor_PawnIoFailedTitle",
            "OmniGlance_AdminSensor_PawnIoFailedBody",
            "OmniGlance_AdminPrompt_Title",
            "OmniGlance_AdminPrompt_Body",
            "OmniGlance_Sensor_EstimatedSuffix",
            "OmniGlance_Graph_EstimatedAdminHint",
            "General_RunAsAdminStartup_Title",
            "General_RunAsAdminStartup_Desc"
        };

        foreach (var key in keys)
        {
            string val = loc[key];
            Assert.False(string.IsNullOrWhiteSpace(val));
            Assert.NotEqual(key, val);
        }
    }

    [Fact]
    public void HardwareSensorReader_EnsureInitialized_LoadsDependenciesWithoutError()
    {
        using var reader = new HardwareSensorReader();
        reader.EnsureInitialized();
        Assert.True(reader.IsInitialized);
    }

    [Fact]
    public void BuildInstallerScript_CleansPublishDirAndVerifiesDepsAssemblyVersions()
    {
        string scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "build-installer.ps1"));
        Assert.True(File.Exists(scriptPath), $"build-installer.ps1 not found at {scriptPath}");

        string script = File.ReadAllText(scriptPath);
        Assert.Contains("Remove-Item -Recurse -Force $publishDir", script);
        Assert.Contains("SanmiToys.Host.deps.json", script);
        Assert.Contains("GetAssemblyName", script);
    }

    [Fact]
    public void PawnIoInstallerService_ExtractsReleaseUrlAndValidatesPeExecutable()
    {
        Assert.Equal("-install -silent", PawnIoInstallerService.SilentInstallArguments);

        string sampleJson = """
        {
          "tag_name": "2.2.0",
          "assets": [
            { "name": "checksums.txt", "browser_download_url": "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/checksums.txt" },
            { "name": "PawnIO_setup.exe", "browser_download_url": "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe" }
          ]
        }
        """;
        Assert.Equal(
            "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe",
            PawnIoInstallerService.ExtractSetupDownloadUrlFromGitHubJson(sampleJson));

        // JSON 異常時やアセット欠損時は公式 latest リダイレクト URL へフォールバックすること
        Assert.Equal(
            PawnIoInstallerService.DirectLatestDownloadUrl,
            PawnIoInstallerService.ExtractSetupDownloadUrlFromGitHubJson("{ invalid json"));
        Assert.Equal(
            PawnIoInstallerService.DirectLatestDownloadUrl,
            PawnIoInstallerService.ExtractSetupDownloadUrlFromGitHubJson(null));

        // PE (MZ) 検証
        string tempValid = Path.Combine(Path.GetTempPath(), $"pawnio_test_valid_{Guid.NewGuid():N}.exe");
        string tempInvalid = Path.Combine(Path.GetTempPath(), $"pawnio_test_invalid_{Guid.NewGuid():N}.exe");
        try
        {
            byte[] validBytes = new byte[120 * 1024];
            validBytes[0] = (byte)'M';
            validBytes[1] = (byte)'Z';
            File.WriteAllBytes(tempValid, validBytes);
            Assert.True(PawnIoInstallerService.IsValidPeExecutable(tempValid));

            File.WriteAllBytes(tempInvalid, System.Text.Encoding.UTF8.GetBytes("<html>Not Found</html>"));
            Assert.False(PawnIoInstallerService.IsValidPeExecutable(tempInvalid));
        }
        finally
        {
            if (File.Exists(tempValid)) File.Delete(tempValid);
            if (File.Exists(tempInvalid)) File.Delete(tempInvalid);
        }
    }
}
