using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SanmiToys.Modules.SnapTrans.Models;
using SanmiToys.Modules.SnapTrans.Services;
using SanmiToys.Modules.SnapTrans.Views;
using Xunit;

namespace SanmiToys.Tests;

/// <summary>
/// SnapTrans の翻訳レスポンス高速化・キャッシュ・非ブロッキングクリップボード・読み込みインジケーターの単体テスト。
/// </summary>
public class SnapTransPerformanceTests
{
    [Fact]
    public async Task TranslationService_CacheHit_ReturnsImmediatelyWithoutNetworkCall()
    {
        TranslationService.ClearCache();
        var service = new TranslationService();
        var settings = new SnapTransSettings
        {
            Provider = TranslationProviderType.Gemini,
            TargetLanguage = "ja",
            GeminiApiKey = "" // キャッシュヒット時は API キー検証・ネットワーク通信を通らず即返却される
        };

        string key = TranslationService.BuildCacheKey(TranslationProviderType.Gemini, "ja", "Hello world");
        TranslationService.StoreCachedTranslation(key, "こんにちは世界");

        string result = await service.TranslateAsync("  Hello world  ", settings);
        Assert.Equal("こんにちは世界", result);
    }

    [Fact]
    public void TranslationService_Cache_DoesNotStoreErrorMessages()
    {
        TranslationService.ClearCache();
        string key = TranslationService.BuildCacheKey(TranslationProviderType.Gemini, "ja", "error-sample");

        TranslationService.StoreCachedTranslation(key, "[Gemini 翻訳エラー] HTTP 429");
        Assert.False(TranslationService.TryGetCachedTranslation(key, out _));

        TranslationService.StoreCachedTranslation(key, "Gemini APIキーが設定されていません。設定画面で登録してください。");
        Assert.False(TranslationService.TryGetCachedTranslation(key, out _));
    }

    [Fact]
    public void TranslationService_BuildFastGeminiModelList_PrioritizesCachedAndRealLowLatencyModels()
    {
        var defaultList = TranslationService.BuildFastGeminiModelList();
        Assert.NotEmpty(defaultList);
        Assert.Equal("gemini-3.5-flash-lite", defaultList[0]);
        Assert.DoesNotContain(defaultList, m => m.Contains("preview", StringComparison.OrdinalIgnoreCase));

        var withCached = TranslationService.BuildFastGeminiModelList("gemini-2.0-flash");
        Assert.Equal("gemini-2.0-flash", withCached[0]);
        Assert.Equal(defaultList.Count, withCached.Count); // 重複しないこと
    }

    [Fact]
    public void TranslationService_BuildPreferredGeminiModelList_PrefersNewestStableFlashLite()
    {
        var models = TranslationService.BuildPreferredGeminiModelList(new[]
        {
            "gemini-2.5-flash-lite",
            "gemini-3.1-flash",
            "gemini-3.1-flash-lite",
            "gemini-3.2-flash-preview",
            "gemini-3.1-flash-image",
            "gemini-3.1-flash-lite"
        });

        Assert.Equal("gemini-3.1-flash-lite", models[0]);
        Assert.DoesNotContain("gemini-3.1-flash-image", models);
        Assert.Equal(1, models.Count(model => model == "gemini-3.1-flash-lite"));
        Assert.True(models.IndexOf("gemini-3.2-flash-preview") > models.IndexOf("gemini-3.1-flash"));
    }

    [Fact]
    public void TranslationService_BuildGeminiRequestPayload_DisablesThinkingOnGemini25Models()
    {
        string json25 = TranslationService.BuildGeminiRequestPayload("gemini-2.5-flash-lite", "Japanese", "Test", disableThinking: true);
        using (var doc = JsonDocument.Parse(json25))
        {
            var genCfg = doc.RootElement.GetProperty("generationConfig");
            Assert.Equal(0, genCfg.GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
        }

        string json20 = TranslationService.BuildGeminiRequestPayload("gemini-2.0-flash", "Japanese", "Test", disableThinking: true);
        using (var doc = JsonDocument.Parse(json20))
        {
            var genCfg = doc.RootElement.GetProperty("generationConfig");
            Assert.False(genCfg.TryGetProperty("thinkingConfig", out _));
        }

        string jsonFallback = TranslationService.BuildGeminiRequestPayload("gemini-2.5-flash", "Japanese", "Test", disableThinking: false);
        using (var doc = JsonDocument.Parse(jsonFallback))
        {
            var genCfg = doc.RootElement.GetProperty("generationConfig");
            Assert.False(genCfg.TryGetProperty("thinkingConfig", out _));
        }
    }

    [Fact]
    public async Task TranslationService_TranslateAsync_RespectsCancellationToken()
    {
        var service = new TranslationService();
        var settings = new SnapTransSettings
        {
            Provider = TranslationProviderType.GoogleWeb,
            TargetLanguage = "ja"
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await service.TranslateAsync("Cancel me", settings, cts.Token));
    }

    [Fact]
    public async Task FastClipboardHelper_EmptyOrNullInput_ReturnsFalseWithoutThrowing()
    {
        Assert.False(await FastClipboardHelper.SetTextAsync(null));
        Assert.False(await FastClipboardHelper.SetTextAsync(string.Empty));
        Assert.False(FastClipboardHelper.TrySetTextDirect(string.Empty));
    }

    [Fact]
    public void TranslationLoadingIndicator_ClampPosition_KeepsIndicatorInsideVirtualScreen()
    {
        var bounds = new Rect(0, 0, 1920, 1080);

        var (left1, top1) = TranslationLoadingIndicator.ClampPosition(-50, -30, 42, 42, bounds);
        Assert.Equal(4, left1);
        Assert.Equal(4, top1);

        var (left2, top2) = TranslationLoadingIndicator.ClampPosition(2000, 1200, 42, 42, bounds);
        Assert.Equal(1920 - 42 - 4, left2);
        Assert.Equal(1080 - 42 - 4, top2);
    }

    [Fact]
    public async Task OcrService_PerformOcrDetailedAsync_RespectsCancellationToken()
    {
        var ocrService = new OcrService();
        using var bmp = new System.Drawing.Bitmap(32, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ocrService.PerformOcrDetailedAsync(bmp, "Auto", cts.Token));
    }
}
