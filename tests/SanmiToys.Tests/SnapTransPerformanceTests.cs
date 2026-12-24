using System;
using System.Net;
using System.Net.Http;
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
        TranslationService.StoreCachedTranslation(key, "こんにちは世界", "en");

        string result = await service.TranslateAsync("  Hello world  ", settings);
        Assert.Equal("こんにちは世界", result);

        var detailed = await service.TranslateDetailedAsync("Hello world", settings, CancellationToken.None);
        Assert.Equal(new TranslationResult("こんにちは世界", "en", "ja"), detailed);
    }

    [Theory]
    [InlineData("SOURCE: en\r\n第一行\n第二行", "第一行\n第二行", "en")]
    [InlineData("SOURCE: und\nこんにちは", "こんにちは", null)]
    [InlineData("こんにちは", "こんにちは", null)]
    public void TranslationService_ParsesAiLanguageWithoutChangingTranslatedText(
        string response, string expectedText, string? expectedLanguage)
    {
        Assert.Equal(new TranslationResult(expectedText, expectedLanguage),
            TranslationService.ParseAiTranslation(response));
    }

    [Fact]
    public void TranslationService_ParsesGoogleDetectedLanguage()
    {
        var result = TranslationService.ParseGoogleSingleResponse("""[[["こんにちは"],["世界"]],null,"en"]""");
        Assert.Equal(new TranslationResult("こんにちは世界", "en"), result);
    }

    [Theory]
    [InlineData("He11o world", "Hello world", "Hello world", "Hello world")]
    [InlineData("Hello world", "Hello world", "Hello wor1d", "Hello world")]
    [InlineData("Hello world", "Hello", "Hello", "Hello world")]
    public void OcrService_ChangesPrimaryTextOnlyWhenAlternativesAgreeAndPreserveContent(
        string primary, string soft, string nearest, string expected)
    {
        Assert.Equal(expected, OcrService.SelectVerifiedText(primary, soft, nearest));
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
    public async Task TranslationService_GeminiStartsImmediatelyAndReusesSuccessfulFallback()
    {
        using var discoveryCancellation = new CancellationTokenSource();
        var calls = new List<string>();
        using var client = new HttpClient(new GeminiHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                calls.Add("list");
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, discoveryCancellation.Token);
                await Task.Delay(Timeout.Infinite, linked.Token);
                throw new InvalidOperationException();
            }

            string model = request.RequestUri!.Segments[^1].Split(':')[0];
            calls.Add(model);
            Assert.Equal(HttpVersion.Version20, request.Version);
            if (model == "gemini-3.5-flash-lite")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            return GeminiSuccess();
        }));
        var service = new TranslationService(client);
        var settings = new SnapTransSettings
        {
            Provider = TranslationProviderType.Gemini,
            TargetLanguage = "ja",
            GeminiApiKey = "test-fallback-key"
        };

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var first = await service.TranslateDetailedAsync("First fallback sample", settings, cts.Token);
            var second = await service.TranslateDetailedAsync("Second fallback sample", settings, cts.Token);

            Assert.Equal(new TranslationResult("こんにちは", "en", "ja"), first);
            Assert.Equal(first, second);
            Assert.Equal(new[] { "gemini-3.5-flash-lite", "list", "gemini-helium", "gemini-helium" }, calls);
        }
        finally
        {
            discoveryCancellation.Cancel();
            await service.WarmUpAsync(settings);
        }
    }

    [Fact]
    public async Task TranslationService_GeminiStopsAfterInvalidCredentials()
    {
        int requests = 0;
        using var client = new HttpClient(new GeminiHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }));
        var service = new TranslationService(client);
        var settings = new SnapTransSettings { Provider = TranslationProviderType.Gemini, GeminiApiKey = "invalid-test-key" };

        string result = await service.TranslateAsync("Gemini invalid credentials example", settings);

        Assert.Contains("HTTP 401", result);
        Assert.Equal(1, requests);
    }

    private static HttpResponseMessage GeminiSuccess() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"SOURCE: en\nこんにちは"}]}}]}""")
    };

    private sealed class GeminiHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    [Fact]
    public void TranslationService_BuildPreferredGeminiModelList_PrefersNewestStableFlashLite()
    {
        var models = TranslationService.BuildPreferredGeminiModelList(new[]
        {
            "gemini-2.5-flash-lite",
            "gemini-3.1-flash",
            "gemini-3.1-flash-lite",
            "gemini-3.5-flash-lite",
            "gemini-3.8-flash",
            "gemini-helium",
            "gemini-3.2-flash-preview",
            "gemini-3.1-flash-image",
            "gemini-3.1-flash-lite"
        });

        Assert.Equal("gemini-3.5-flash-lite", models[0]);
        Assert.True(models.IndexOf("gemini-helium") < models.IndexOf("gemini-3.8-flash"));
        Assert.DoesNotContain("gemini-3.1-flash-image", models);
        Assert.Equal(1, models.Count(model => model == "gemini-3.1-flash-lite"));
        Assert.True(models.IndexOf("gemini-3.2-flash-preview") > models.IndexOf("gemini-3.1-flash"));
    }

    [Fact]
    public void TranslationService_BuildGeminiRequestPayload_DisablesThinkingOnGemini25Models()
    {
        string json25 = TranslationService.BuildGeminiRequestPayload("gemini-2.5-flash-lite", "Japanese", "Test");
        using (var doc = JsonDocument.Parse(json25))
        {
            var genCfg = doc.RootElement.GetProperty("generationConfig");
            Assert.Equal(0, genCfg.GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
        }

        string json20 = TranslationService.BuildGeminiRequestPayload("gemini-2.0-flash", "Japanese", "Test");
        using (var doc = JsonDocument.Parse(json20))
        {
            var genCfg = doc.RootElement.GetProperty("generationConfig");
            Assert.False(genCfg.TryGetProperty("thinkingConfig", out _));
        }

        string jsonFallback = TranslationService.BuildGeminiRequestPayload("gemini-2.5-flash", "Japanese", "Test", useFastThinking: false);
        using (var doc = JsonDocument.Parse(jsonFallback))
        {
            var genCfg = doc.RootElement.GetProperty("generationConfig");
            Assert.False(genCfg.TryGetProperty("thinkingConfig", out _));
        }
    }

    [Theory]
    [InlineData("gemini-3.5-flash-lite", "MINIMAL")]
    [InlineData("gemini-3.6-flash", "MINIMAL")]
    [InlineData("gemini-3.8-flash", "LOW")]
    [InlineData("gemini-helium", "MINIMAL")]
    public void TranslationService_BuildGeminiRequestPayload_UsesLowestSupportedThinkingLevel(string model, string level)
    {
        string json = TranslationService.BuildGeminiRequestPayload(model, "Japanese", "Translate this.");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(level, root.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.Equal("Translate this.", root.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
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
