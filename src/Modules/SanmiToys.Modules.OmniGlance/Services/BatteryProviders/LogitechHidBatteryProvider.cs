using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SanmiToys.Modules.OmniGlance.Models;
using Windows.Devices.Enumeration;

namespace SanmiToys.Modules.OmniGlance.Services.BatteryProviders;

public class LogitechHidBatteryProvider : IBatteryProvider
{
    private const ushort LOGITECH_VID = 0x046D;
    private const string PROP_BATTERY_PERCENTAGE = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private const long GHubMissingBackoffMs = BatteryMonitorService.DefaultScanIntervalMs;
    private long _ghubSkipUntilTicks;

    public string ProviderName => "LogitechHid";

    public async Task<List<DeviceBatteryInfo>> GetDevicesAsync(OmniGlanceSettings settings)
    {
        var result = new List<DeviceBatteryInfo>();

        // 1. 最優先: G HUB リアルタイム WebSocket API (ws://127.0.0.1:9010)
        // 未導入・未起動時はバックオフして不要な TCP 接続失敗とソケット確保を繰り返さない
        long nowTicks = Environment.TickCount64;
        if (nowTicks >= Interlocked.Read(ref _ghubSkipUntilTicks))
        {
            try
            {
                var (connected, wsDevices) = await QueryGHubWebSocketAsync(settings).ConfigureAwait(false);
                if (connected)
                {
                    Interlocked.Exchange(ref _ghubSkipUntilTicks, 0);
                    if (wsDevices.Count > 0)
                    {
                        return wsDevices;
                    }
                }
                else
                {
                    Interlocked.Exchange(ref _ghubSkipUntilTicks, nowTicks + GHubMissingBackoffMs);
                }
            }
            catch
            {
                Interlocked.Exchange(ref _ghubSkipUntilTicks, nowTicks + GHubMissingBackoffMs);
            }
        }

        // 2. フォールバック: 共有 HID スナップショットから Logitech デバイスを抽出（WinRT クエリ重複を防止）
        try
        {
            var devices = await SharedHidSnapshot.GetHidDevicesAsync().ConfigureAwait(false);

            foreach (var dev in devices)
            {
                try
                {
                    string idUpper = dev.Id.ToUpperInvariant();
                    if (!idUpper.Contains("VID_046D") && !idUpper.Contains("LOGITECH"))
                    {
                        continue;
                    }

                    if (dev.Properties.TryGetValue(PROP_BATTERY_PERCENTAGE, out var batVal) && batVal != null)
                    {
                        int level = -1;
                        if (batVal is byte b) level = b;
                        else if (batVal is int i) level = i;
                        else if (int.TryParse(batVal.ToString(), out int parsed)) level = parsed;

                        if (level >= 0 && level <= 100)
                        {
                            string name = dev.Name;
                            if (string.IsNullOrWhiteSpace(name) && dev.Properties.TryGetValue("System.ItemNameDisplay", out var dispName) && dispName != null)
                            {
                                name = dispName.ToString() ?? "Logitech Device";
                            }
                            if (string.IsNullOrWhiteSpace(name)) name = "Logitech Wireless Device";

                            if (result.Any(r => r.Name == name)) continue;

                            var cat = GuessCategory(name);
                            result.Add(new DeviceBatteryInfo
                            {
                                Id = $"LOGI_{dev.Id}",
                                Name = name,
                                Category = cat,
                                BatteryLevel = level,
                                IsCharging = false,
                                IsConnected = true,
                                IsLowBattery = level <= settings.LowBatteryThreshold && level > settings.CriticalBatteryThreshold,
                                IsCriticalBattery = level <= settings.CriticalBatteryThreshold
                            });
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return result;
    }

    /// <summary>
    /// G HUB のローカル WebSocket に問い合わせて
    /// リアルタイムのデバイス一覧と正確なバッテリー残量・充電状態を取得する
    /// </summary>
    private static async Task<(bool Connected, List<DeviceBatteryInfo> Devices)> QueryGHubWebSocketAsync(OmniGlanceSettings settings)
    {
        var devices = new List<DeviceBatteryInfo>();
        bool connected = false;

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "file://");
        ws.Options.AddSubProtocol("json");

        // localhost の IPv6 接続待ちを避け、監視サービスの5秒の期限内で応答を待つ。
        using var cts = new CancellationTokenSource(3500);

        try
        {
            await ws.ConnectAsync(new Uri("ws://127.0.0.1:9010"), cts.Token);
            if (ws.State != WebSocketState.Open) return (false, devices);
            connected = true;

            // 1. デバイス一覧を要求
            await SendWsMessageAsync(ws, "{\"verb\":\"GET\",\"path\":\"/devices/list\"}", cts.Token);

            var listMsg = await ReceiveWsMessageMatchingAsync(ws, m => m.Contains("/devices/list"), cts.Token);
            if (string.IsNullOrEmpty(listMsg)) return (connected, devices);

            using var listDoc = JsonDocument.Parse(listMsg);
            if (!listDoc.RootElement.TryGetProperty("payload", out var payloadElem) ||
                !payloadElem.TryGetProperty("deviceInfos", out var infosElem))
            {
                return (connected, devices);
            }

            foreach (var item in infosElem.EnumerateArray())
            {
                string devId = item.TryGetProperty("id", out var idProp) ? (idProp.GetString() ?? "") : "";
                string displayName = item.TryGetProperty("displayName", out var dnProp) ? (dnProp.GetString() ?? "") : "";
                string devType = item.TryGetProperty("deviceType", out var dtProp) ? (dtProp.GetString() ?? "") : "";
                string state = item.TryGetProperty("state", out var stProp) ? (stProp.GetString() ?? "") : "";

                if (string.IsNullOrEmpty(devId) || state.Equals("INACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 2. 対象デバイスのバッテリーステータスを要求
                await SendWsMessageAsync(ws, $"{{\"verb\":\"GET\",\"path\":\"/battery/{devId}/state\"}}", cts.Token);
                var batMsg = await ReceiveWsMessageMatchingAsync(ws, m => m.Contains($"/battery/{devId}/state"), cts.Token);

                if (string.IsNullOrEmpty(batMsg)) continue;

                using var batDoc = JsonDocument.Parse(batMsg);
                if (batDoc.RootElement.TryGetProperty("payload", out var batPayload)
                    && batPayload.ValueKind == JsonValueKind.Object)
                {
                    if (batPayload.TryGetProperty("percentage", out var pctElem)
                        && pctElem.ValueKind == JsonValueKind.Number && pctElem.TryGetInt32(out int pct))
                    {
                        pct = Math.Clamp(pct, 0, 100);
                        bool isCharging = batPayload.TryGetProperty("charging", out var chProp) && chProp.ValueKind == JsonValueKind.True;

                        string name = !string.IsNullOrWhiteSpace(displayName) ? displayName : "Logitech Device";
                        var cat = devType.Equals("MOUSE", StringComparison.OrdinalIgnoreCase)
                            ? DeviceCategory.Mouse
                            : GuessCategory(name);

                        devices.Add(new DeviceBatteryInfo
                        {
                            Id = $"LOGI_{devId}",
                            Name = name,
                            Category = cat,
                            BatteryLevel = pct,
                            IsCharging = isCharging,
                            IsConnected = true,
                            IsLowBattery = !isCharging && pct <= settings.LowBatteryThreshold && pct > settings.CriticalBatteryThreshold,
                            IsCriticalBattery = !isCharging && pct <= settings.CriticalBatteryThreshold
                        });
                    }
                }
            }
        }
        catch { }

        return (connected, devices);
    }

    private static async Task SendWsMessageAsync(ClientWebSocket ws, string message, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private static async Task<string?> ReceiveWsMessageMatchingAsync(ClientWebSocket ws, Func<string, bool> predicate, CancellationToken ct)
    {
        var buffer = new byte[65536];
        for (int i = 0; i < 8; i++) // 最大8メッセージまで巡回
        {
            if (ws.State != WebSocketState.Open || ct.IsCancellationRequested) break;

            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close || message.Length + result.Count > 1024 * 1024)
                    return null;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            if (predicate(text))
            {
                return text;
            }
        }
        return null;
    }

    private static DeviceCategory GuessCategory(string name)
    {
        string lower = name.ToLowerInvariant();
        if (lower.Contains("keyboard") || lower.Contains("g913") || lower.Contains("g915") || lower.Contains("craft")) return DeviceCategory.Keyboard;
        if (lower.Contains("headset") || lower.Contains("pro x") || lower.Contains("g733") || lower.Contains("g435") || lower.Contains("g935") || lower.Contains("yeti")) return DeviceCategory.Headset;
        return DeviceCategory.Mouse; // G PRO, G502, MX Master 等
    }
}
