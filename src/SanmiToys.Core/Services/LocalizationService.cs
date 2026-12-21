using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using FontFamily = System.Windows.Media.FontFamily;

namespace SanmiToys.Core.Services;

/// <summary>
/// 表示言語の選択肢を表します。
/// </summary>
public class LanguageOption : INotifyPropertyChanged
{
    private string _displayName;

    /// <summary>
    /// 言語コード（システム言語の場合は "auto"）。
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// UI 上に表示される言語名。
    /// </summary>
    public string DisplayName
    {
        get => _displayName;
        internal set
        {
            if (_displayName != value)
            {
                _displayName = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
            }
        }
    }

    /// <summary>
    /// ネイティブまたは英語の言語名。
    /// </summary>
    public string NativeName { get; }

    internal string? DisplayNameLocalizationKey { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LanguageOption(string code, string displayName, string nativeName, string? displayNameLocalizationKey = null)
    {
        Code = code;
        _displayName = displayName;
        NativeName = nativeName;
        DisplayNameLocalizationKey = displayNameLocalizationKey;
    }
}

/// <summary>
/// アプリケーション全体の多言語ローカライズとシステム言語解決を管理します。
/// 各言語辞書は埋め込み JSON リソースから必要時のみ遅延ロードし、FrozenDictionary で高速参照します。
/// </summary>
public class LocalizationService : INotifyPropertyChanged
{
    /// <summary>
    /// システム言語を自動使用する言語コード。
    /// </summary>
    public const string SystemLanguageCode = "auto";

    private static readonly Lazy<LocalizationService> _instance = new(() => new LocalizationService());
    public static LocalizationService Instance => _instance.Value;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? LanguageChanged;

    public static readonly IReadOnlyList<LanguageOption> SupportedLanguages = new List<LanguageOption>
    {
        new(SystemLanguageCode, "System Language", "Auto", "General_Language_System"),
        new("ja", "日本語", "Japanese"),
        new("en", "English", "English"),
        new("zh-Hans", "简体中文", "Simplified Chinese"),
        new("zh-Hant", "繁體中文", "Traditional Chinese"),
        new("ko", "한국어", "Korean"),
        new("de", "Deutsch", "German"),
        new("fr", "Français", "French"),
        new("es", "Español", "Spanish")
    };

    private static readonly Assembly ResourceAssembly = typeof(LocalizationService).Assembly;
    private static readonly ConcurrentDictionary<string, FrozenDictionary<string, string>> _loadedDictionaries = new(StringComparer.Ordinal);
    private static readonly FrozenDictionary<string, string> _emptyDictionary = FrozenDictionary<string, string>.Empty;

    private string _currentLanguageCode = SystemLanguageCode;
    private string _effectiveLanguageCode = "en";
    private FrozenDictionary<string, string> _activeDictionary = _emptyDictionary;
    private FontFamily _currentFontFamily = new("Segoe UI Variable Text, Segoe UI, sans-serif");

    /// <summary>
    /// 現在設定されている言語コード（デフォルトはシステム言語を示す "auto"）。
    /// 変更時に設定ファイルへ永続化されます。
    /// </summary>
    public string CurrentLanguageCode
    {
        get => _currentLanguageCode;
        set
        {
            string normalized = NormalizeLanguageCode(value);
            if (_currentLanguageCode != normalized)
            {
                _currentLanguageCode = normalized;
                SettingsService.Instance.SetGeneralSetting("Language", normalized);
                UpdateEffectiveLanguage();
            }
        }
    }

    /// <summary>
    /// 実際に適用されている言語コード（"auto" 時はシステム言語から解決されたコード）。
    /// </summary>
    public string EffectiveLanguageCode => _effectiveLanguageCode;

    public FontFamily CurrentFontFamily => _currentFontFamily;

    public string this[string key] => GetString(key);

    /// <summary>
    /// テスト用: 現在メモリ上にロード済みの言語辞書数を返します。
    /// </summary>
    internal static int LoadedLanguageCount => _loadedDictionaries.Count;

    public LocalizationService()
    {
        var saved = SettingsService.Instance.GetGeneralSetting("Language", SystemLanguageCode);
        _currentLanguageCode = NormalizeLanguageCode(saved);
        UpdateEffectiveLanguage();
    }

    /// <summary>
    /// 設定ファイルへ保存せずに一時的に表示言語を切り替えます（テストやスクリーンショット生成向け）。
    /// </summary>
    /// <param name="languageCode">適用する言語コード</param>
    public void SetTemporaryLanguage(string? languageCode)
    {
        string normalized = NormalizeLanguageCode(languageCode);
        if (_currentLanguageCode != normalized)
        {
            _currentLanguageCode = normalized;
            UpdateEffectiveLanguage();
        }
    }

    /// <summary>
    /// 指定された言語コードを正規化します。未指定またはサポート外の場合はシステム言語（"auto"）を返します。
    /// </summary>
    /// <param name="languageCode">正規化対象の言語コード</param>
    /// <returns>正規化済みの言語コード</returns>
    public static string NormalizeLanguageCode(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return SystemLanguageCode;
        }

        string trimmed = languageCode.Trim();
        if (trimmed.Equals(SystemLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            return SystemLanguageCode;
        }

        foreach (var option in SupportedLanguages)
        {
            if (option.Code.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return option.Code;
            }
        }

        return SystemLanguageCode;
    }

    /// <summary>
    /// システムの UI カルチャからサポート対象の言語コードを解決します。
    /// </summary>
    /// <param name="uiCulture">解決元のカルチャ（省略時は <see cref="CultureInfo.CurrentUICulture"/> を使用）</param>
    /// <returns>サポート対象の言語コード（該当なしの場合は "en"）</returns>
    public static string ResolveSystemLanguageCode(CultureInfo? uiCulture = null)
    {
        var culture = uiCulture ?? CultureInfo.CurrentUICulture;
        string uiLang = culture?.Name ?? string.Empty;
        if (string.IsNullOrWhiteSpace(uiLang))
        {
            uiLang = CultureInfo.InstalledUICulture.Name;
        }

        if (uiLang.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return "ja";
        if (uiLang.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || uiLang.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || uiLang.Equals("zh-SG", StringComparison.OrdinalIgnoreCase))
            return "zh-Hans";
        if (uiLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return "zh-Hant";
        if (uiLang.StartsWith("ko", StringComparison.OrdinalIgnoreCase))
            return "ko";
        if (uiLang.StartsWith("de", StringComparison.OrdinalIgnoreCase))
            return "de";
        if (uiLang.StartsWith("fr", StringComparison.OrdinalIgnoreCase))
            return "fr";
        if (uiLang.StartsWith("es", StringComparison.OrdinalIgnoreCase))
            return "es";

        return "en";
    }

    private static FrozenDictionary<string, string> GetOrLoadDictionary(string langCode)
    {
        return _loadedDictionaries.GetOrAdd(langCode, static code =>
        {
            string resourceName = $"SanmiToys.Core.Resources.Localization.{code}.json";
            using Stream? stream = ResourceAssembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                return _emptyDictionary;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
                if (parsed == null || parsed.Count == 0)
                {
                    return _emptyDictionary;
                }
                return parsed.ToFrozenDictionary(StringComparer.Ordinal);
            }
            catch
            {
                return _emptyDictionary;
            }
        });
    }

    private void UpdateEffectiveLanguage()
    {
        _effectiveLanguageCode = _currentLanguageCode == SystemLanguageCode
            ? ResolveSystemLanguageCode()
            : _currentLanguageCode;

        _activeDictionary = GetOrLoadDictionary(_effectiveLanguageCode);

        // 各言語に最適なモダンUIフォントチェーンを設定
        _currentFontFamily = _effectiveLanguageCode switch
        {
            "ja" => new FontFamily("Segoe UI Variable Text, Yu Gothic UI, Meiryo UI, Segoe UI"),
            "zh-Hans" => new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            "zh-Hant" => new FontFamily("Segoe UI Variable Text, Microsoft JhengHei UI, Segoe UI"),
            "ko" => new FontFamily("Segoe UI Variable Text, Malgun Gothic, Segoe UI"),
            _ => new FontFamily("Segoe UI Variable Text, Segoe UI, Aptos, Inter, sans-serif")
        };

        foreach (var option in SupportedLanguages)
        {
            if (!string.IsNullOrEmpty(option.DisplayNameLocalizationKey))
            {
                option.DisplayName = GetString(option.DisplayNameLocalizationKey);
            }
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguageCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EffectiveLanguageCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentFontFamily)));
        LanguageChanged?.Invoke();
    }

    public string GetString(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;

        if (_activeDictionary.TryGetValue(key, out var val))
        {
            return val;
        }

        // Fallback to en
        if (_effectiveLanguageCode != "en")
        {
            var enDict = GetOrLoadDictionary("en");
            if (enDict.TryGetValue(key, out var enVal))
            {
                return enVal;
            }
        }

        // Fallback to ja
        if (_effectiveLanguageCode != "ja")
        {
            var jaDict = GetOrLoadDictionary("ja");
            if (jaDict.TryGetValue(key, out var jaVal))
            {
                return jaVal;
            }
        }

        return key;
    }
}
