using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SanmiToys.Core.Services;

/// <summary>
/// アプリケーション全体および各モジュールの JSON 設定を管理するサービス。
/// アトミック書き込み（一時ファイル経由置換）および重複書き込み抑止によりディスク I/O 負荷と破損リスクを低減します。
/// </summary>
public class SettingsService
{
    private static readonly Lazy<SettingsService> _instance = new(() => new SettingsService());
    public static SettingsService Instance => _instance.Value;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };

    private readonly string _settingsFolder;
    private readonly string _settingsFilePath;
    private JsonObject _rootObject = new();
    private System.Threading.Timer? _deferredSaveTimer;
    private bool _hasPendingSave;

    public event Action<string>? SettingsChanged;

    private readonly object _lock = new();

    public SettingsService()
    {
        _settingsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SanmiToys");
        _settingsFilePath = Path.Combine(_settingsFolder, "settings.json");
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_settingsFilePath))
                {
                    var json = File.ReadAllText(_settingsFilePath);
                    _rootObject = JsonNode.Parse(json)?.AsObject() ?? new JsonObject();
                }
                else
                {
                    _rootObject = new JsonObject();
                }
            }
            catch
            {
                _rootObject = new JsonObject();
            }
        }
    }

    /// <summary>
    /// 現在の設定をディスクへアトミック書き込みします。
    /// </summary>
    public void Save()
    {
        lock (_lock)
        {
            _hasPendingSave = false;
            WriteAtomicLocked();
        }
    }

    /// <summary>
    /// 短時間の連続更新をまとめて遅延書き込みします（スライダー操作等のディスク I/O 削減向け）。
    /// </summary>
    public void SaveDeferred(int debounceMs = 250)
    {
        lock (_lock)
        {
            _hasPendingSave = true;
            _deferredSaveTimer ??= new System.Threading.Timer(_ => Flush(), null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _deferredSaveTimer.Change(debounceMs, System.Threading.Timeout.Infinite);
        }
    }

    /// <summary>
    /// 遅延書き込み待ちの設定があれば即座にディスクへ反映します（アプリ終了時などに呼び出します）。
    /// </summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_hasPendingSave) return;
            _hasPendingSave = false;
            WriteAtomicLocked();
        }
    }

    private void WriteAtomicLocked()
    {
        try
        {
            if (!Directory.Exists(_settingsFolder))
            {
                Directory.CreateDirectory(_settingsFolder);
            }

            string json = _rootObject.ToJsonString(_jsonOptions);
            string tempPath = _settingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsService] Save failed: {ex.Message}");
        }
    }

    public T GetModuleSettings<T>(string moduleId) where T : new()
    {
        lock (_lock)
        {
            if (_rootObject.TryGetPropertyValue(moduleId, out var node) && node != null)
            {
                try
                {
                    return node.Deserialize<T>(_jsonOptions) ?? new T();
                }
                catch
                {
                    return new T();
                }
            }
            return new T();
        }
    }

    public void SetModuleSettings<T>(string moduleId, T settings)
    {
        lock (_lock)
        {
            var node = JsonSerializer.SerializeToNode(settings, _jsonOptions);
            _rootObject[moduleId] = node;

            // settings オブジェクト内の IsEnabled プロパティも同期抽出
            if (node is JsonObject obj && obj.TryGetPropertyValue("IsEnabled", out var isEnabledNode))
            {
                _rootObject[$"{moduleId}_Enabled"] = isEnabledNode?.GetValue<bool>() ?? false;
            }

            WriteAtomicLocked();
        }
        SettingsChanged?.Invoke(moduleId);
    }

    public bool IsModuleEnabled(string moduleId, bool defaultValue = false)
    {
        lock (_lock)
        {
            if (_rootObject.TryGetPropertyValue($"{moduleId}_Enabled", out var node) && node != null)
            {
                return node.GetValue<bool>();
            }
            if (_rootObject.TryGetPropertyValue(moduleId, out var modNode) && modNode is JsonObject obj && obj.TryGetPropertyValue("IsEnabled", out var enNode))
            {
                return enNode?.GetValue<bool>() ?? defaultValue;
            }
            return defaultValue;
        }
    }

    public void SetModuleEnabled(string moduleId, bool enabled)
    {
        bool changed = false;
        lock (_lock)
        {
            bool currentFlag = _rootObject.TryGetPropertyValue($"{moduleId}_Enabled", out var existing)
                               && existing != null
                               && existing.GetValue<bool>();
            bool hasFlag = _rootObject.ContainsKey($"{moduleId}_Enabled");

            if (!hasFlag || currentFlag != enabled)
            {
                _rootObject[$"{moduleId}_Enabled"] = enabled;
                changed = true;
            }

            if (_rootObject.TryGetPropertyValue(moduleId, out var modNode) && modNode is JsonObject obj)
            {
                bool currentNested = obj.TryGetPropertyValue("IsEnabled", out var nested)
                                     && nested != null
                                     && nested.GetValue<bool>();
                if (!obj.ContainsKey("IsEnabled") || currentNested != enabled)
                {
                    obj["IsEnabled"] = enabled;
                    changed = true;
                }
            }

            if (changed)
            {
                WriteAtomicLocked();
            }
        }

        if (changed)
        {
            SettingsChanged?.Invoke(moduleId);
        }
    }

    public T GetGeneralSetting<T>(string key, T defaultValue = default!)
    {
        lock (_lock)
        {
            if (_rootObject.TryGetPropertyValue($"General_{key}", out var node) && node != null)
            {
                try
                {
                    return node.GetValue<T>();
                }
                catch
                {
                    return defaultValue;
                }
            }
            return defaultValue;
        }
    }

    public void SetGeneralSetting<T>(string key, T value)
    {
        lock (_lock)
        {
            _rootObject[$"General_{key}"] = JsonValue.Create(value);
            WriteAtomicLocked();
        }
        SettingsChanged?.Invoke($"General_{key}");
    }
}
