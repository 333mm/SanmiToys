using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SanmiToys.Modules.OmniGlance.Models;

namespace SanmiToys.Modules.OmniGlance.Services.BatteryProviders;

/// <summary>
/// Windows の標準「スマートフォン連携 (Phone Link / Microsoft.YourPhone)」から
/// スマートフォンの接続状態およびバッテリー情報を取得するプロバイダー。
/// </summary>
public class PhoneLinkBatteryProvider : IBatteryProvider
{
    private const long MissingDirBackoffMs = 5 * 60 * 1000;
    private string? _cachedPackageDir;
    private long _dirCheckBackoffUntilTicks;
    private DateTime _lastMetaWriteUtc = DateTime.MinValue;
    private DateTime _lastCompanionWriteUtc = DateTime.MinValue;
    private string _cachedDeviceName = "スマートフォン";
    private string _cachedDeviceId = "phonelink_phone";
    private bool _cachedIsLinked = true;
    private int _cachedBatteryLevel = -1;
    private bool _cachedIsCharging;
    private bool _cachedIsConnected = true;

    public string ProviderName => "PhoneLink";

    public Task<List<DeviceBatteryInfo>> GetDevicesAsync(OmniGlanceSettings settings)
    {
        var result = new List<DeviceBatteryInfo>();

        try
        {
            string? packageDir = _cachedPackageDir;
            if (string.IsNullOrEmpty(packageDir) || !Directory.Exists(packageDir))
            {
                long nowTicks = Environment.TickCount64;
                if (nowTicks < _dirCheckBackoffUntilTicks)
                {
                    return Task.FromResult(result);
                }

                packageDir = FindYourPhonePackageDirectory();
                if (string.IsNullOrEmpty(packageDir) || !Directory.Exists(packageDir))
                {
                    _cachedPackageDir = null;
                    _dirCheckBackoffUntilTicks = nowTicks + MissingDirBackoffMs;
                    return Task.FromResult(result);
                }

                _cachedPackageDir = packageDir;
            }

            string companionPath = Path.Combine(packageDir, "LocalState", "StartMenu", "StartMenuCompanion.json");
            string metaPath = Path.Combine(packageDir, "LocalCache", "DeviceMetadataStorage.json");

            if (!File.Exists(companionPath))
            {
                return Task.FromResult(result);
            }

            // 1. メタデータ更新日時が変わったときだけ JSON を再読み込み・再パース
            if (File.Exists(metaPath))
            {
                DateTime metaWriteUtc = File.GetLastWriteTimeUtc(metaPath);
                if (metaWriteUtc != _lastMetaWriteUtc)
                {
                    string deviceName = "スマートフォン";
                    string deviceId = "phonelink_phone";
                    bool isLinked = true;

                    try
                    {
                        string metaJsonStr = ReadFileShared(metaPath);
                        using var metaDoc = JsonDocument.Parse(metaJsonStr);
                        if (metaDoc.RootElement.TryGetProperty("DeviceMetadatas", out var devMetas))
                        {
                            foreach (var userProp in devMetas.EnumerateObject())
                            {
                                if (userProp.Value.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var devElem in userProp.Value.EnumerateArray())
                                    {
                                        bool linked = devElem.TryGetProperty("IsLinked", out var lp) && lp.GetBoolean();
                                        if (devElem.TryGetProperty("Metadata", out var metaElem))
                                        {
                                            if (metaElem.TryGetProperty("Id", out var idElem))
                                            {
                                                deviceId = "phonelink_" + idElem.GetString();
                                            }

                                            if (metaElem.TryGetProperty("Metadata", out var innerMeta))
                                            {
                                                if (innerMeta.TryGetProperty("DisplayName", out var nameElem))
                                                {
                                                    string? dn = nameElem.GetString();
                                                    if (!string.IsNullOrWhiteSpace(dn))
                                                    {
                                                        deviceName = dn;
                                                    }
                                                }
                                            }
                                        }

                                        if (linked)
                                        {
                                            isLinked = true;
                                            break;
                                        }
                                    }
                                }
                                if (isLinked && deviceName != "スマートフォン") break;
                            }
                        }

                        _cachedDeviceName = deviceName;
                        _cachedDeviceId = deviceId;
                        _cachedIsLinked = isLinked;
                        _lastMetaWriteUtc = metaWriteUtc;
                    }
                    catch { }
                }
            }

            if (!_cachedIsLinked)
            {
                return Task.FromResult(result);
            }

            // 2. StartMenuCompanion.json も mtime 未変化ならディスク読込・JSON パースを完全スキップ
            DateTime compWriteUtc = File.GetLastWriteTimeUtc(companionPath);
            if (compWriteUtc != _lastCompanionWriteUtc)
            {
                string compJsonStr = ReadFileShared(companionPath);
                if (string.IsNullOrWhiteSpace(compJsonStr))
                {
                    return Task.FromResult(result);
                }

                int batteryLevel = -1;
                bool isCharging = false;
                bool isConnected = true;

                using (var compDoc = JsonDocument.Parse(compJsonStr))
                {
                    if (_cachedDeviceName == "スマートフォン" && compDoc.RootElement.TryGetProperty("speak", out var speakElem))
                    {
                        string? speak = speakElem.GetString();
                        if (!string.IsNullOrWhiteSpace(speak))
                        {
                            var parts = speak.Split(new[] { " - ", " – ", " — " }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
                            {
                                _cachedDeviceName = parts[0].Trim();
                            }
                        }
                    }

                    ExtractBatteryInfoFromElement(compDoc.RootElement, ref batteryLevel, ref isCharging, ref isConnected);
                }

                _cachedBatteryLevel = batteryLevel;
                _cachedIsCharging = isCharging;
                _cachedIsConnected = isConnected;
                _lastCompanionWriteUtc = compWriteUtc;
            }

            if (_cachedBatteryLevel >= 0)
            {
                result.Add(new DeviceBatteryInfo
                {
                    Id = _cachedDeviceId,
                    Name = _cachedDeviceName,
                    Category = DeviceCategory.Phone,
                    BatteryLevel = _cachedBatteryLevel,
                    IsCharging = _cachedIsCharging,
                    IsConnected = _cachedIsConnected,
                    IsLowBattery = !_cachedIsCharging && _cachedBatteryLevel <= settings.LowBatteryThreshold && _cachedBatteryLevel > settings.CriticalBatteryThreshold,
                    IsCriticalBattery = !_cachedIsCharging && _cachedBatteryLevel <= settings.CriticalBatteryThreshold
                });
            }
        }
        catch { }

        return Task.FromResult(result);
    }

    internal static (int BatteryLevel, bool IsCharging, bool IsConnected) ParseCompanionJson(string compJsonStr)
    {
        int batteryLevel = -1;
        bool isCharging = false;
        bool isConnected = true;

        using var compDoc = JsonDocument.Parse(compJsonStr);
        ExtractBatteryInfoFromElement(compDoc.RootElement, ref batteryLevel, ref isCharging, ref isConnected);
        return (batteryLevel, isCharging, isConnected);
    }

    private static void ExtractBatteryInfoFromElement(JsonElement element, ref int batteryLevel, ref bool isCharging, ref bool isConnected)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    // 通知プレビュー等（無関係な通知本文に % が含まれる）を除外
                    if (prop.Name.Equals("preview", StringComparison.OrdinalIgnoreCase) ||
                        prop.Name.Equals("selectAction", StringComparison.OrdinalIgnoreCase) ||
                        prop.Name.Equals("companionActions", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string pName = prop.Name.ToLowerInvariant();
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string strVal = prop.Value.GetString() ?? "";
                        string lower = strVal.ToLowerInvariant();

                        // 1. バッテリー関連キーワードを明示的に含むテキストからのみ残量・充電状態を抽出
                        if (pName is "text" or "tooltip" or "alttext")
                        {
                            bool hasBatteryKeyword = lower.Contains("バッテリー") || lower.Contains("バッテリ") || lower.Contains("battery");
                            if (hasBatteryKeyword)
                            {
                                var m = Regex.Match(strVal, @"(\d{1,3})\s*%");
                                if (m.Success && int.TryParse(m.Groups[1].Value, out int b))
                                {
                                    if (batteryLevel < 0)
                                    {
                                        batteryLevel = Math.Clamp(b, 0, 100);
                                    }
                                }

                                if (lower.Contains("充電") || lower.Contains("charging") || lower.Contains("charged"))
                                {
                                    isCharging = true;
                                }
                            }

                            if (pName is "tooltip" or "alttext")
                            {
                                if (lower.Contains("切断") || lower.Contains("disconnected") || lower.Contains("オフライン"))
                                {
                                    isConnected = false;
                                }
                            }
                        }
                    }
                    else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        ExtractBatteryInfoFromElement(prop.Value, ref batteryLevel, ref isCharging, ref isConnected);
                    }
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ExtractBatteryInfoFromElement(item, ref batteryLevel, ref isCharging, ref isConnected);
                }
                break;
        }
    }

    private static string? FindYourPhonePackageDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string packagesRoot = Path.Combine(localAppData, "Packages");

        if (!Directory.Exists(packagesRoot)) return null;

        // 1. 代表的なパッケージフォルダ名
        string standardPath = Path.Combine(packagesRoot, "Microsoft.YourPhone_8wekyb3d8bbwe");
        if (Directory.Exists(standardPath))
        {
            return standardPath;
        }

        // 2. 見つからない場合はワイルドカード検索
        try
        {
            var matches = Directory.GetDirectories(packagesRoot, "*YourPhone*");
            foreach (var match in matches)
            {
                if (File.Exists(Path.Combine(match, "LocalState", "StartMenu", "StartMenuCompanion.json")))
                {
                    return match;
                }
            }

            if (matches.Length > 0) return matches[0];
        }
        catch { }

        return null;
    }

    private static string ReadFileShared(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
