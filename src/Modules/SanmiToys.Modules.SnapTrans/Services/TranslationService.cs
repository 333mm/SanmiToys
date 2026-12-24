using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using SanmiToys.Core.Services;
using SanmiToys.Modules.SnapTrans.Models;

namespace SanmiToys.Modules.SnapTrans.Services;

internal sealed record TranslationResult(string Text, string? SourceLanguage = null, string? TargetLanguage = null);

/// <summary>
/// 各種翻訳プロバイダー（Google Web / DeepL / Gemini / OpenAI）を介したテキスト翻訳サービス。
/// HTTP/2 コネクション再利用、インメモリ LRU キャッシュ、および利用可能な最新低レイテンシモデルの事前解決により高速に応答します。
/// </summary>
public class TranslationService
{
    private const int MaxCacheEntries = 128;
    private const int MaxGeminiModelAttempts = 3;

    /// <summary>
    /// Gemini 翻訳で直接試行する実在・低レイテンシ優先のデフォルトモデル一覧。
    /// </summary>
    internal static readonly string[] DefaultGeminiModels =
    {
        "gemini-3.5-flash-lite",
        "gemini-helium",
        "gemini-3.8-flash",
        "gemini-3.6-flash"
    };

    private static readonly HttpClient _httpClient;
    private static readonly object _cacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, TranslationResult Value)>> _cacheMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, TranslationResult Value)> _cacheLru = new();
    private readonly HttpClient _geminiHttpClient;
    private readonly object _geminiModelLock = new();
    private GeminiModelState? _geminiModelState;

    private sealed class GeminiModelState(string keyFingerprint)
    {
        public string KeyFingerprint { get; } = keyFingerprint;
        public Task<IReadOnlyList<string>>? Discovery { get; set; }
        public DateTime DiscoveryStartedUtc { get; set; }
        public string? SuccessfulModel { get; set; }
        public bool SuccessfulModelUsesFastThinking { get; set; }
        public DateTime SuccessfulModelExpiresUtc { get; set; }
    }

    static TranslationService()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("*/*");
    }

    public TranslationService() : this(_httpClient) { }

    internal TranslationService(HttpClient geminiHttpClient)
    {
        _geminiHttpClient = geminiHttpClient;
    }

    /// <summary>
    /// 翻訳先言語コードを解決します。未指定または "auto" の場合はシステム言語を使用します。
    /// </summary>
    /// <param name="targetLanguage">設定された翻訳先言語コード</param>
    /// <param name="systemCulture">システム言語解決に使用するカルチャ（省略時は現在の UI カルチャ）</param>
    /// <returns>解決済みの標準言語コード</returns>
    public static string ResolveTargetLanguage(string? targetLanguage, CultureInfo? systemCulture = null)
    {
        if (string.IsNullOrWhiteSpace(targetLanguage)
            || targetLanguage.Trim().Equals(LocalizationService.SystemLanguageCode, StringComparison.OrdinalIgnoreCase))
        {
            return LocalizationService.ResolveSystemLanguageCode(systemCulture);
        }

        string trimmed = targetLanguage.Trim();
        if (trimmed.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-SG", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-Hans";
        }

        if (trimmed.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-MO", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-Hant";
        }

        return trimmed;
    }

    /// <summary>
    /// 解決済み言語コードを Google 翻訳 API 用のパラメータ値へ変換します。
    /// </summary>
    public static string FormatGoogleTargetLanguage(string resolvedLang)
    {
        string normalized = ResolveTargetLanguage(resolvedLang);
        if (normalized.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
        if (normalized.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
        if (normalized.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en";
        return normalized.ToLowerInvariant();
    }

    /// <summary>
    /// 解決済み言語コードを DeepL API 用の target_lang 値へ変換します。
    /// </summary>
    public static string FormatDeepLTargetLanguage(string resolvedLang)
    {
        string normalized = ResolveTargetLanguage(resolvedLang);
        if (normalized.Equals("en", StringComparison.OrdinalIgnoreCase)) return "EN-US";
        if (normalized.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)) return "ZH-HANS";
        if (normalized.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "ZH-HANT";
        return normalized.ToUpperInvariant();
    }

    /// <summary>
    /// 解決済み言語コードを LLM（Gemini / OpenAI）プロンプト向けの言語名へ変換します。
    /// </summary>
    public static string FormatAiTargetLanguage(string resolvedLang)
    {
        string normalized = ResolveTargetLanguage(resolvedLang);
        return normalized.ToLowerInvariant() switch
        {
            "ja" => "Japanese",
            "en" => "English",
            "zh-hans" => "Simplified Chinese",
            "zh-hant" => "Traditional Chinese",
            "ko" => "Korean",
            "de" => "German",
            "fr" => "French",
            "es" => "Spanish",
            _ => normalized
        };
    }

    /// <summary>
    /// SnapTrans を有効にした直後に、選択中プロバイダーの接続と Gemini の利用可能モデルをバックグラウンドで準備します。
    /// 失敗しても翻訳処理には影響させません。
    /// </summary>
    public async Task WarmUpAsync(SnapTransSettings settings)
    {
        try
        {
            switch (settings.Provider)
            {
                case TranslationProviderType.Gemini:
                    string key = (settings.GeminiApiKey ?? string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        await StartGeminiDiscovery(key, GetGeminiModelState(key)).ConfigureAwait(false);
                    }
                    break;

                case TranslationProviderType.DeepL:
                    bool isFreeKey = (settings.DeepLApiKey ?? string.Empty).Trim().EndsWith(":fx", StringComparison.OrdinalIgnoreCase);
                    await WarmHttpConnectionAsync(isFreeKey
                        ? "https://api-free.deepl.com/v2/translate"
                        : "https://api.deepl.com/v2/translate").ConfigureAwait(false);
                    break;

                case TranslationProviderType.OpenAI:
                    await WarmHttpConnectionAsync("https://api.openai.com/v1/models").ConfigureAwait(false);
                    break;

                default:
                    await WarmHttpConnectionAsync("https://translate.googleapis.com/").ConfigureAwait(false);
                    break;
            }
        }
        catch
        {
            // 先読みは完全にベストエフォート。実際の翻訳リクエストで通常どおり再試行する。
        }
    }

    private static async Task WarmHttpConnectionAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 404 / 401 / ネットワーク断でも、ウォームアップ失敗で UI を妨げない。
        }
    }

    /// <summary>
    /// キャッシュをすべてクリアします。
    /// </summary>
    public static void ClearCache()
    {
        lock (_cacheLock)
        {
            _cacheMap.Clear();
            _cacheLru.Clear();
        }
    }

    internal static string BuildCacheKey(TranslationProviderType provider, string resolvedLang, string text)
    {
        return $"{(int)provider}|{resolvedLang.ToLowerInvariant()}|{text.Trim()}";
    }

    internal static bool TryGetCachedTranslation(string cacheKey, out string translated)
    {
        var cached = GetCachedResult(cacheKey);
        translated = cached?.Text ?? string.Empty;
        return cached != null;
    }

    private static TranslationResult? GetCachedResult(string cacheKey)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(cacheKey, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                return node.Value.Value;
            }
        }
        return null;
    }

    internal static void StoreCachedTranslation(string cacheKey, string translated, string? sourceLanguage = null)
        => StoreCachedResult(cacheKey, new TranslationResult(translated, sourceLanguage));

    private static void StoreCachedResult(string cacheKey, TranslationResult translated)
    {
        if (IsErrorResult(translated.Text))
        {
            return;
        }

        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(cacheKey, out var existing))
            {
                _cacheLru.Remove(existing);
                _cacheMap.Remove(cacheKey);
            }

            var node = _cacheLru.AddFirst((cacheKey, translated));
            _cacheMap[cacheKey] = node;

            while (_cacheLru.Count > MaxCacheEntries && _cacheLru.Last != null)
            {
                var oldest = _cacheLru.Last;
                _cacheLru.RemoveLast();
                _cacheMap.Remove(oldest.Value.Key);
            }
        }
    }

    internal static bool IsErrorResult(string result)
    {
        if (string.IsNullOrWhiteSpace(result)) return true;
        return result.StartsWith("[Google Web 翻訳エラー", StringComparison.Ordinal)
            || result.StartsWith("[DeepL 翻訳エラー", StringComparison.Ordinal)
            || result.StartsWith("[Gemini 翻訳エラー", StringComparison.Ordinal)
            || result.StartsWith("[OpenAI 翻訳エラー", StringComparison.Ordinal)
            || result.Contains("APIキーが設定されていません", StringComparison.Ordinal);
    }

    /// <summary>
    /// 指定された設定でテキストを翻訳します。
    /// </summary>
    public Task<string> TranslateAsync(string text, SnapTransSettings settings)
    {
        return TranslateAsync(text, settings, CancellationToken.None);
    }

    /// <summary>
    /// 指定された設定とキャンセルトークンでテキストを翻訳します。
    /// 同一条件の翻訳結果がキャッシュに存在する場合は即座に返却します。
    /// </summary>
    public async Task<string> TranslateAsync(string text, SnapTransSettings settings, CancellationToken cancellationToken)
        => (await TranslateDetailedAsync(text, settings, cancellationToken).ConfigureAwait(false)).Text;

    internal async Task<TranslationResult> TranslateDetailedAsync(string text, SnapTransSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(string.Empty);
        cancellationToken.ThrowIfCancellationRequested();

        string normalizedText = text.Trim();
        string targetLang = ResolveTargetLanguage(settings.TargetLanguage);
        string cacheKey = BuildCacheKey(settings.Provider, targetLang, normalizedText);

        if (GetCachedResult(cacheKey) is { } cached)
        {
            return cached with { TargetLanguage = targetLang };
        }

        TranslationResult translated = settings.Provider switch
        {
            TranslationProviderType.DeepL => await TranslateWithDeepLAsync(normalizedText, targetLang, settings.DeepLApiKey, cancellationToken).ConfigureAwait(false),
            TranslationProviderType.Gemini => await TranslateWithGeminiAsync(normalizedText, targetLang, settings.GeminiApiKey, cancellationToken).ConfigureAwait(false),
            TranslationProviderType.OpenAI => await TranslateWithOpenAiAsync(normalizedText, targetLang, settings.OpenAiApiKey, cancellationToken).ConfigureAwait(false),
            _ => await TranslateWithGoogleWebAsync(normalizedText, targetLang, cancellationToken).ConfigureAwait(false)
        };

        StoreCachedResult(cacheKey, translated);
        return translated with { TargetLanguage = targetLang };
    }

    private async Task<TranslationResult> TranslateWithGoogleWebAsync(string text, string targetLang, CancellationToken cancellationToken)
    {
        string langCode = FormatGoogleTargetLanguage(targetLang);
        string encoded = HttpUtility.UrlEncode(text);

        // エンドポイント 1: translate.googleapis.com (gtx) - 最速・短タイムアウトで詰まりを即回避
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3.5));

            string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={langCode}&dt=t&q={encoded}";
            var json = await _httpClient.GetStringAsync(url, cts.Token).ConfigureAwait(false);
            if (ParseGoogleSingleResponse(json) is { } parsed) return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        // エンドポイント 2: clients5.google.com (dict-chrome-ex) - 429 制限を回避しやすい
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3.5));

            string url2 = $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={langCode}&q={encoded}";
            var json2 = await _httpClient.GetStringAsync(url2, cts.Token).ConfigureAwait(false);
            using var doc2 = JsonDocument.Parse(json2);
            var root2 = doc2.RootElement;
            if (root2.ValueKind == JsonValueKind.Array && root2.GetArrayLength() > 0)
            {
                var sb = new StringBuilder();
                foreach (var elem in root2.EnumerateArray())
                {
                    if (elem.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(elem.GetString());
                    }
                    else if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() > 0)
                    {
                        sb.Append(elem[0].GetString());
                    }
                }
                string result = sb.ToString();
                if (!string.IsNullOrWhiteSpace(result)) return new(result);
            }
            else if (root2.ValueKind == JsonValueKind.String)
            {
                return new(root2.GetString() ?? text);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        // エンドポイント 3: translate.googleapis.com (dict-chrome-ex)
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3.5));

            string url3 = $"https://translate.googleapis.com/translate_a/single?client=dict-chrome-ex&sl=auto&tl={langCode}&dt=t&q={encoded}";
            var json3 = await _httpClient.GetStringAsync(url3, cts.Token).ConfigureAwait(false);
            if (ParseGoogleSingleResponse(json3) is { } parsed) return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        // エンドポイント 4: MyMemory 無料翻訳 API へのフォールバック
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4.5));

            string myMemoryUrl = $"https://api.mymemory.translated.net/get?q={encoded}&langpair=autodetect|{langCode}";
            var json = await _httpClient.GetStringAsync(myMemoryUrl, cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            string? translated = node?["responseData"]?["translatedText"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(translated))
            {
                return new(HttpUtility.HtmlDecode(translated));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new($"[Google Web 翻訳エラー] リクエストが混み合っています。しばらく待ってから再試行してください ({ex.Message})");
        }

        return new(text);
    }

    internal static TranslationResult? ParseGoogleSingleResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
        {
            var sentences = root[0];
            var sb = new StringBuilder();
            foreach (var sentence in sentences.EnumerateArray())
            {
                if (sentence.GetArrayLength() > 0)
                {
                    sb.Append(sentence[0].GetString());
                }
            }
            string translated = sb.ToString();
            string? sourceLanguage = root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String
                ? root[2].GetString()
                : null;
            return string.IsNullOrWhiteSpace(translated) ? null : new(translated, sourceLanguage);
        }
        return null;
    }

    private async Task<TranslationResult> TranslateWithDeepLAsync(string text, string targetLang, string apiKey, CancellationToken cancellationToken)
    {
        string key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key)) return new("DeepL APIキーが設定されていません。設定画面で登録してください。");

        try
        {
            string endpoint = key.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
                ? "https://api-free.deepl.com/v2/translate"
                : "https://api.deepl.com/v2/translate";

            string lang = FormatDeepLTargetLanguage(targetLang);

            var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("text", text),
                new KeyValuePair<string, string>("target_lang", lang)
            });

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("Authorization", $"DeepL-Auth-Key {key}");
            request.Content = content;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var response = await _httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string errBody = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return new($"[DeepL 翻訳エラー HTTP {(int)response.StatusCode}] {errBody}");
            }

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            var translation = node?["translations"]?[0];
            return new(translation?["text"]?.GetValue<string>() ?? text,
                translation?["detected_source_language"]?.GetValue<string>());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new($"[DeepL 翻訳エラー] {ex.Message}");
        }
    }

    /// <summary>
    /// models.list が返す候補から、翻訳用に安定版・新世代・低レイテンシを優先した順序を作ります。
    /// 低レイテンシの Flash-Lite を優先し、プレビューは最後、音声 / 画像系は除外します。
    /// </summary>
    internal static List<string> BuildPreferredGeminiModelList(IEnumerable<string> availableModels)
    {
        return availableModels
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Select(model => model.Trim())
            .Where(model => model.Contains("flash", StringComparison.OrdinalIgnoreCase) || model == "gemini-helium")
            .Where(model => !model.Contains("image", StringComparison.OrdinalIgnoreCase)
                && !model.Contains("audio", StringComparison.OrdinalIgnoreCase)
                && !model.Contains("tts", StringComparison.OrdinalIgnoreCase)
                && !model.Contains("live", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => IsPreviewGeminiModel(model) ? 1 : 0)
            .ThenBy(model => model.Contains("-flash-lite", StringComparison.OrdinalIgnoreCase)
                && GetGeminiModelGeneration(model).Major >= 3 ? 0 : model == "gemini-helium" ? 1 : 2)
            .ThenByDescending(GetGeminiModelGeneration)
            .ThenBy(model => model.Contains("lite", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(model => model, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsPreviewGeminiModel(string model)
    {
        return model.Contains("preview", StringComparison.OrdinalIgnoreCase)
            || model.Contains("experimental", StringComparison.OrdinalIgnoreCase)
            || model.Contains("-exp", StringComparison.OrdinalIgnoreCase);
    }

    private static Version GetGeminiModelGeneration(string model)
    {
        string[] tokens = model.Split('-', StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            if (Version.TryParse(token, out var version))
            {
                return version;
            }
        }

        return new Version(0, 0);
    }

    private static string BuildAiInstruction(string targetLangName) =>
        $"Translate the supplied text into {targetLangName}. On the first line write SOURCE: followed by the source language's BCP 47 code (or und if unsure). Starting on the second line output only the translation.";

    internal static TranslationResult ParseAiTranslation(string text)
    {
        const string prefix = "SOURCE:";
        int lineEnd = text.IndexOf('\n');
        if (lineEnd < prefix.Length || !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return new(text);

        string code = text[prefix.Length..lineEnd].Trim();
        string translation = text[(lineEnd + 1)..].Trim();
        if (translation.Length == 0 || code.Length is < 2 or > 15
            || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return new(text);

        return new(translation, code.Equals("und", StringComparison.OrdinalIgnoreCase) ? null : code);
    }

    private static object? GetFastGeminiThinkingConfig(string model)
    {
        var version = GetGeminiModelGeneration(model);
        if (version.Major == 2 && version.Minor == 5) return new { thinkingBudget = 0 };
        if (model == "gemini-helium" || version.Major == 3)
            return new { thinkingLevel = model.StartsWith("gemini-3.8-", StringComparison.Ordinal) ? "LOW" : "MINIMAL" };
        return null;
    }

    internal static string BuildGeminiRequestPayload(string model, string targetLangName, string text, bool useFastThinking = true)
    {
        var generationConfig = new Dictionary<string, object> { ["temperature"] = 0.1 };
        if (useFastThinking && GetFastGeminiThinkingConfig(model) is { } thinkingConfig)
            generationConfig["thinkingConfig"] = thinkingConfig;

        return JsonSerializer.Serialize(new
        {
            systemInstruction = new { parts = new[] { new { text = BuildAiInstruction(targetLangName) } } },
            contents = new[] { new { parts = new[] { new { text } } } },
            generationConfig
        });
    }

    private GeminiModelState GetGeminiModelState(string key)
    {
        string keyFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        lock (_geminiModelLock)
        {
            if (_geminiModelState?.KeyFingerprint != keyFingerprint)
                _geminiModelState = new GeminiModelState(keyFingerprint);
            return _geminiModelState;
        }
    }

    private Task<IReadOnlyList<string>> StartGeminiDiscovery(string key, GeminiModelState state)
    {
        lock (_geminiModelLock)
        {
            var now = DateTime.UtcNow;
            if (state.Discovery is { } discovery)
            {
                if (!discovery.IsCompleted) return discovery;
                var lifetime = discovery.IsCompletedSuccessfully && discovery.Result.Count > 0
                    ? TimeSpan.FromHours(6)
                    : TimeSpan.FromMinutes(1);
                if (now - state.DiscoveryStartedUtc < lifetime) return discovery;
            }

            state.DiscoveryStartedUtc = now;
            state.Discovery = DiscoverGeminiModelsAsync(key);
            return state.Discovery;
        }
    }

    private static HttpRequestMessage CreateGeminiRequest(HttpMethod method, string url, string key)
    {
        var request = new HttpRequestMessage(method, url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        request.Headers.Add("x-goog-api-key", key);
        return request;
    }

    private async Task<IReadOnlyList<string>> DiscoverGeminiModelsAsync(string key)
    {
        IReadOnlyList<string> candidates = Array.Empty<string>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            const string listUrl = "https://generativelanguage.googleapis.com/v1beta/models";
            using var listReq = CreateGeminiRequest(HttpMethod.Get, listUrl, key);
            using var listResp = await _geminiHttpClient.SendAsync(listReq, cts.Token).ConfigureAwait(false);
            if (listResp.IsSuccessStatusCode)
            {
                var listJson = await listResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var listDoc = JsonNode.Parse(listJson);
                var modelsArray = listDoc?["models"]?.AsArray();
                var availableModels = new List<string>();
                if (modelsArray != null)
                {
                    foreach (var m in modelsArray)
                    {
                        string? name = m?["name"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(name)) continue;
                        string mId = name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name;

                        var methods = m?["supportedGenerationMethods"]?.AsArray();
                        bool supportsGen = methods?.Any(method => method?.GetValue<string>() == "generateContent") == true;
                        if (supportsGen)
                        {
                            availableModels.Add(mId);
                        }
                    }
                }

                candidates = BuildPreferredGeminiModelList(availableModels);
            }
        }
        catch { }

        return candidates;
    }

    private async Task<TranslationResult> TranslateWithGeminiAsync(string text, string targetLang, string apiKey, CancellationToken cancellationToken)
    {
        string key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key)) return new("Gemini APIキーが設定されていません。設定画面で登録してください。");

        string targetLangName = FormatAiTargetLanguage(targetLang);
        var state = GetGeminiModelState(key);
        string lastError = "";
        var triedModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<(string? Text, bool TryNextModel)> TryModelAsync(string model, bool skipFastThinking)
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6.5));

            bool useFastThinking = !skipFastThinking && GetFastGeminiThinkingConfig(model) != null;
            while (true)
            {
                using var request = CreateGeminiRequest(HttpMethod.Post, url, key);
                string payload = BuildGeminiRequestPayload(model, targetLangName, text, useFastThinking);
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                using var response = await _geminiHttpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
                var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var candidates = JsonNode.Parse(json)?["candidates"]?.AsArray();
                    var parts = candidates?.FirstOrDefault()?["content"]?["parts"]?.AsArray();
                    string? translated = parts == null ? null : string.Concat(parts
                        .Where(part => part?["thought"]?.GetValue<bool>() != true)
                        .Select(part => part?["text"]?.GetValue<string>())).Trim();
                    if (!string.IsNullOrWhiteSpace(translated))
                    {
                        lock (_geminiModelLock)
                        {
                            if (state.SuccessfulModel != model || state.SuccessfulModelExpiresUtc <= DateTime.UtcNow)
                                state.SuccessfulModelExpiresUtc = DateTime.UtcNow.AddMinutes(5);
                            state.SuccessfulModel = model;
                            state.SuccessfulModelUsesFastThinking = useFastThinking;
                        }
                        return (translated, false);
                    }

                    lastError = $"翻訳結果を受信できませんでした ({model})";
                    return (null, false);
                }

                if (useFastThinking && response.StatusCode == HttpStatusCode.BadRequest
                    && json.Contains("thinking", StringComparison.OrdinalIgnoreCase))
                {
                    useFastThinking = false;
                    continue;
                }

                lastError = $"HTTP {(int)response.StatusCode} ({model})";
                try
                {
                    string? message = JsonNode.Parse(json)?["error"]?["message"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(message)) lastError = $"{message} ({model})";
                }
                catch (JsonException) { }

                return (null, response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500);
            }
        }

        while (triedModels.Count < MaxGeminiModelAttempts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? preferred;
            bool preferredUsesFastThinking;
            IReadOnlyList<string> discovered;
            lock (_geminiModelLock)
            {
                preferred = state.SuccessfulModelExpiresUtc > DateTime.UtcNow ? state.SuccessfulModel : null;
                preferredUsesFastThinking = state.SuccessfulModelUsesFastThinking;
                discovered = state.Discovery is { IsCompletedSuccessfully: true } completed
                    ? completed.Result
                    : Array.Empty<string>();
            }

            // Start with a known model even when the model list is still being fetched.
            var models = BuildPreferredGeminiModelList(DefaultGeminiModels.Concat(discovered));
            if (preferred != null) models.Insert(0, preferred);
            string? model = models.FirstOrDefault(candidate => !triedModels.Contains(candidate));
            if (model == null) break;
            triedModels.Add(model);

            try
            {
                var (result, tryNextModel) = await TryModelAsync(
                    model, skipFastThinking: model == preferred && !preferredUsesFastThinking).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (result != null)
                {
                    return ParseAiTranslation(result);
                }
                if (!tryNextModel) break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = $"{ex.Message} ({model})";
            }

            if (triedModels.Count < MaxGeminiModelAttempts)
                _ = StartGeminiDiscovery(key, state);
        }

        return new($"[Gemini 翻訳エラー] {lastError}");
    }

    private async Task<TranslationResult> TranslateWithOpenAiAsync(string text, string targetLang, string apiKey, CancellationToken cancellationToken)
    {
        string key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key)) return new("OpenAI APIキーが設定されていません。設定画面で登録してください。");

        try
        {
            string targetLangName = FormatAiTargetLanguage(targetLang);
            string url = "https://api.openai.com/v1/chat/completions";
            var payload = new
            {
                model = "gpt-4o-mini",
                messages = new[]
                {
                    new { role = "system", content = BuildAiInstruction(targetLangName) },
                    new { role = "user", content = text }
                },
                temperature = 0.1
            };

            var jsonPayload = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var response = await _httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string errBody = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                try
                {
                    var errNode = JsonNode.Parse(errBody);
                    string? msg = errNode?["error"]?["message"]?.GetValue<string>();
                    return new($"[OpenAI 翻訳エラー HTTP {(int)response.StatusCode}] {(msg ?? errBody)}");
                }
                catch
                {
                    return new($"[OpenAI 翻訳エラー HTTP {(int)response.StatusCode}] {errBody}");
                }
            }

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            string? translated = node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()?.Trim();
            return string.IsNullOrWhiteSpace(translated) ? new(text) : ParseAiTranslation(translated);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new($"[OpenAI 翻訳エラー] {ex.Message}");
        }
    }
}
