using System.Globalization;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Models;
using SanmiToys.Modules.SnapTrans.Services;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// アプリ表示言語および SnapTrans 翻訳先言語のデフォルトがシステム言語（"auto"）として
/// 正しく解決・表示されることを検証するユニットテスト。
/// </summary>
[Collection("Localization")]
public class DefaultLanguageTests
{
    [Fact]
    public void SupportedLanguages_FirstOptionIsSystemLanguage()
    {
        Assert.NotEmpty(LocalizationService.SupportedLanguages);
        Assert.Equal(LocalizationService.SystemLanguageCode, LocalizationService.SupportedLanguages[0].Code);
        Assert.Equal("auto", LocalizationService.SystemLanguageCode);
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("   ", "auto")]
    [InlineData("auto", "auto")]
    [InlineData("AUTO", "auto")]
    [InlineData("unknown-lang", "auto")]
    [InlineData("ja", "ja")]
    [InlineData("JA", "ja")]
    [InlineData("en", "en")]
    [InlineData("zh-hans", "zh-Hans")]
    [InlineData("zh-hant", "zh-Hant")]
    [InlineData("ko", "ko")]
    [InlineData("de", "de")]
    [InlineData("fr", "fr")]
    [InlineData("es", "es")]
    public void LocalizationService_NormalizeLanguageCode_FallsBackToSystemLanguage(string? input, string expected)
    {
        Assert.Equal(expected, LocalizationService.NormalizeLanguageCode(input));
    }

    [Theory]
    [InlineData("ja-JP", "ja")]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-SG", "zh-Hans")]
    [InlineData("zh-Hans", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-HK", "zh-Hant")]
    [InlineData("zh-Hant", "zh-Hant")]
    [InlineData("ko-KR", "ko")]
    [InlineData("de-DE", "de")]
    [InlineData("fr-FR", "fr")]
    [InlineData("es-ES", "es")]
    [InlineData("it-IT", "en")]
    public void LocalizationService_ResolveSystemLanguageCode_MapsSystemCultureAccurately(string cultureName, string expected)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        Assert.Equal(expected, LocalizationService.ResolveSystemLanguageCode(culture));
    }

    [Fact]
    public void LocalizationService_SystemLanguageOption_LocalizesDisplayNameAcrossAllLanguages()
    {
        var loc = LocalizationService.Instance;
        string originalLang = loc.CurrentLanguageCode;
        string[] languages = ["ja", "en", "zh-Hans", "zh-Hant", "ko", "de", "fr", "es"];

        try
        {
            foreach (var lang in languages)
            {
                loc.SetTemporaryLanguage(lang);
                string localizedLabel = loc["General_Language_System"];

                Assert.False(string.IsNullOrWhiteSpace(localizedLabel), $"General_Language_System is missing in '{lang}'");
                Assert.NotEqual("General_Language_System", localizedLabel);
                Assert.Equal(localizedLabel, LocalizationService.SupportedLanguages[0].DisplayName);
            }
        }
        finally
        {
            loc.SetTemporaryLanguage(originalLang);
        }
    }

    [Fact]
    public void LocalizationService_SetTemporaryLanguage_DoesNotOverwritePersistedSetting()
    {
        var loc = LocalizationService.Instance;
        string originalLang = loc.CurrentLanguageCode;
        string persistedBefore = SettingsService.Instance.GetGeneralSetting("Language", LocalizationService.SystemLanguageCode);
        string tempLang = originalLang == "en" ? "ja" : "en";

        try
        {
            loc.SetTemporaryLanguage(tempLang);
            Assert.Equal(tempLang, loc.CurrentLanguageCode);
            Assert.Equal(tempLang, loc.EffectiveLanguageCode);
            Assert.Equal(persistedBefore, SettingsService.Instance.GetGeneralSetting("Language", LocalizationService.SystemLanguageCode));
        }
        finally
        {
            loc.SetTemporaryLanguage(originalLang);
        }
    }

    [Fact]
    public void SnapTransSettings_DefaultTargetLanguage_IsSystemLanguage()
    {
        var settings = new SnapTransSettings();
        Assert.Equal(LocalizationService.SystemLanguageCode, settings.TargetLanguage);
    }

    [Theory]
    [InlineData("auto", "ja-JP", "ja", "ja", "JA", "Japanese")]
    [InlineData("auto", "en-US", "en", "en", "EN-US", "English")]
    [InlineData("auto", "zh-CN", "zh-Hans", "zh-CN", "ZH-HANS", "Simplified Chinese")]
    [InlineData("auto", "zh-TW", "zh-Hant", "zh-TW", "ZH-HANT", "Traditional Chinese")]
    [InlineData("auto", "ko-KR", "ko", "ko", "KO", "Korean")]
    [InlineData("auto", "de-DE", "de", "de", "DE", "German")]
    [InlineData("auto", "fr-FR", "fr", "fr", "FR", "French")]
    [InlineData("auto", "es-ES", "es", "es", "ES", "Spanish")]
    [InlineData("", "en-GB", "en", "en", "EN-US", "English")]
    [InlineData(null, "ja-JP", "ja", "ja", "JA", "Japanese")]
    [InlineData("zh-CN", "en-US", "zh-Hans", "zh-CN", "ZH-HANS", "Simplified Chinese")]
    [InlineData("zh-TW", "en-US", "zh-Hant", "zh-TW", "ZH-HANT", "Traditional Chinese")]
    public void TranslationService_ResolveAndFormatTargetLanguage_UsesSystemLanguageForAuto(
        string? configuredTarget,
        string systemCultureName,
        string expectedResolved,
        string expectedGoogle,
        string expectedDeepL,
        string expectedAi)
    {
        var culture = CultureInfo.GetCultureInfo(systemCultureName);
        string resolved = TranslationService.ResolveTargetLanguage(configuredTarget, culture);

        Assert.Equal(expectedResolved, resolved);
        Assert.Equal(expectedGoogle, TranslationService.FormatGoogleTargetLanguage(resolved));
        Assert.Equal(expectedDeepL, TranslationService.FormatDeepLTargetLanguage(resolved));
        Assert.Equal(expectedAi, TranslationService.FormatAiTargetLanguage(resolved));
    }
}
