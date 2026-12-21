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

/// <summary>
/// 各種翻訳プロバイダー（Google Web / DeepL / Gemini / OpenAI）を介したテキスト翻訳サービス。
/// HTTP/2 コネクション再利用、インメモリ LRU キャッシュ、および利用可能な最新低レイテンシモデルの事前解決により高速に応答します。
/// </summary>
public class TranslationService
{
    private const int MaxCacheEntries = 128;

    /// <summary>
    /// Gemini 翻訳で直接試行する実在・低レイテンシ優先のデフォルトモデル一覧。
    /// </summary>
    internal static readonly string[] DefaultGeminiModels =
    {
        "gemini-3.5-flash-lite",
        "gemini-2.5-flash-lite",
        "gemini-2.0-flash-lite",
        "gemini-2.0-flash",
        "gemini-2.5-flash"
    };

    private static readonly HttpClient _httpClient;
    private static readonly object _cacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, string Value)>> _cacheMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, string Value)> _cacheLru = new();
    private static readonly object _geminiModelLock = new();

    private static string? _cachedGeminiModel;
    private static string? _geminiModelKeyFingerprint;
    private static IReadOnlyList<string> _cachedGeminiModels = Array.Empty<string>();
    private static DateTime _geminiModelCacheExpiresUtc = DateTime.MinValue;
    private static Task<IReadOnlyList<string>>? _geminiModelDiscoveryTask;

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
                        await GetGeminiModelsAsync(key).ConfigureAwait(false);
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
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(cacheKey, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                translated = node.Value.Value;
                return true;
            }
        }
        translated = string.Empty;
        return false;
    }

    internal static void StoreCachedTranslation(string cacheKey, string translated)
    {
        if (string.IsNullOrWhiteSpace(translated) || IsErrorResult(translated))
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
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        cancellationToken.ThrowIfCancellationRequested();

        string normalizedText = text.Trim();
        string targetLang = ResolveTargetLanguage(settings.TargetLanguage);
        string cacheKey = BuildCacheKey(settings.Provider, targetLang, normalizedText);

        if (TryGetCachedTranslation(cacheKey, out var cached))
        {
            return cached;
        }

        string translated = settings.Provider switch
        {
            TranslationProviderType.DeepL => await TranslateWithDeepLAsync(normalizedText, targetLang, settings.DeepLApiKey, cancellationToken).ConfigureAwait(false),
            TranslationProviderType.Gemini => await TranslateWithGeminiAsync(normalizedText, targetLang, settings.GeminiApiKey, cancellationToken).ConfigureAwait(false),
            TranslationProviderType.OpenAI => await TranslateWithOpenAiAsync(normalizedText, targetLang, settings.OpenAiApiKey, cancellationToken).ConfigureAwait(false),
            _ => await TranslateWithGoogleWebAsync(normalizedText, targetLang, cancellationToken).ConfigureAwait(false)
        };

        if (!string.IsNullOrWhiteSpace(translated) && !IsErrorResult(translated))
        {
            StoreCachedTranslation(cacheKey, translated);
        }

        return translated;
    }

    private async Task<string> TranslateWithGoogleWebAsync(string text, string targetLang, CancellationToken cancellationToken)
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
            string? parsed = ParseGoogleSingleResponse(json);
            if (!string.IsNullOrWhiteSpace(parsed)) return parsed;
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
                if (!string.IsNullOrWhiteSpace(result)) return result;
            }
            else if (root2.ValueKind == JsonValueKind.String)
            {
                return root2.GetString() ?? text;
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
            string? parsed = ParseGoogleSingleResponse(json3);
            if (!string.IsNullOrWhiteSpace(parsed)) return parsed;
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
                return HttpUtility.HtmlDecode(translated);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"[Google Web 翻訳エラー] リクエストが混み合っています。しばらく待ってから再試行してください ({ex.Message})";
        }

        return text;
    }

    private static string? ParseGoogleSingleResponse(string json)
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
            return sb.ToString();
        }
        return null;
    }

    private async Task<string> TranslateWithDeepLAsync(string text, string targetLang, string apiKey, CancellationToken cancellationToken)
    {
        string key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key)) return "DeepL APIキーが設定されていません。設定画面で登録してください。";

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
                return $"[DeepL 翻訳エラー HTTP {(int)response.StatusCode}] {errBody}";
            }

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            return node?["translations"]?[0]?["text"]?.GetValue<string>() ?? text;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"[DeepL 翻訳エラー] {ex.Message}";
        }
    }

    internal static List<string> BuildFastGeminiModelList(string? cachedModel = null)
    {
        var result = new List<string>(DefaultGeminiModels.Length + 1);
        if (!string.IsNullOrWhiteSpace(cachedModel))
        {
            result.Add(cachedModel);
        }

        foreach (var model in DefaultGeminiModels)
        {
            if (!result.Contains(model, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(model);
            }
        }
        return result;
    }

    /// <summary>
    /// models.list が返す候補から、翻訳用に安定版・新世代・低レイテンシを優先した順序を作ります。
    /// Flash-Lite は同世代の Flash より優先し、プレビューは最後、音声 / 画像系は除外します。
    /// </summary>
    internal static List<string> BuildPreferredGeminiModelList(IEnumerable<string> availableModels)
    {
        return availableModels
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Select(model => model.Trim())
            .Where(model => model.Contains("flash", StringComparison.OrdinalIgnoreCase))
            .Where(model => !model.Contains("image", StringComparison.OrdinalIgnoreCase)
                && !model.Contains("audio", StringComparison.OrdinalIgnoreCase)
                && !model.Contains("tts", StringComparison.OrdinalIgnoreCase)
                && !model.Contains("live", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => IsPreviewGeminiModel(model) ? 1 : 0)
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

    internal static string BuildGeminiRequestPayload(string model, string targetLangName, string text, bool disableThinking = true)
    {
        string prompt = $"Translate into {targetLangName}. Output only the translation:\n\n{text}";
        bool isGemini25OrLater = model.Contains("2.5", StringComparison.OrdinalIgnoreCase);

        if (disableThinking && isGemini25OrLater)
        {
            // Gemini 2.5 系はデフォルトで思考トークンが走るため、thinkingBudget=0 で応答を劇的に高速化
            var payload = new
            {
                contents = new[]
                {
                    new { parts = new[] { new { text = prompt } } }
                },
                generationConfig = new
                {
                    temperature = 0.1,
                    thinkingConfig = new
                    {
                        thinkingBudget = 0
                    }
                }
            };
            return JsonSerializer.Serialize(payload);
        }
        else
        {
            var payload = new
            {
                contents = new[]
                {
                    new { parts = new[] { new { text = prompt } } }
                },
                generationConfig = new
                {
                    temperature = 0.1
                }
            };
            return JsonSerializer.Serialize(payload);
        }
    }

    private static Task<IReadOnlyList<string>> GetGeminiModelsAsync(string key)
    {
        string keyFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        lock (_geminiModelLock)
        {
            if (string.Equals(_geminiModelKeyFingerprint, keyFingerprint, StringComparison.Ordinal)
                && _cachedGeminiModels.Count > 0
                && DateTime.UtcNow < _geminiModelCacheExpiresUtc)
            {
                return Task.FromResult(_cachedGeminiModels);
            }

            if (string.Equals(_geminiModelKeyFingerprint, keyFingerprint, StringComparison.Ordinal)
                && _geminiModelDiscoveryTask is not null)
            {
                return _geminiModelDiscoveryTask;
            }

            _geminiModelKeyFingerprint = keyFingerprint;
            Task<IReadOnlyList<string>> discoveryTask = DiscoverAndCacheGeminiModelsAsync(key, keyFingerprint);
            _geminiModelDiscoveryTask = discoveryTask;
            _ = discoveryTask.ContinueWith(completedTask =>
            {
                lock (_geminiModelLock)
                {
                    if (ReferenceEquals(_geminiModelDiscoveryTask, completedTask))
                    {
                        _geminiModelDiscoveryTask = null;
                    }
                }
            }, TaskScheduler.Default);
            return discoveryTask;
        }
    }

    private static async Task<IReadOnlyList<string>> DiscoverAndCacheGeminiModelsAsync(string key, string keyFingerprint)
    {
        IReadOnlyList<string> candidates = Array.Empty<string>();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            const string listUrl = "https://generativelanguage.googleapis.com/v1beta/models";
            using var listReq = new HttpRequestMessage(HttpMethod.Get, listUrl);
            listReq.Headers.Add("x-goog-api-key", key);
            using var listResp = await _httpClient.SendAsync(listReq, cts.Token).ConfigureAwait(false);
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
                        if (supportsGen && mId.Contains("flash", StringComparison.OrdinalIgnoreCase))
                        {
                            availableModels.Add(mId);
                        }
                    }
                }

                candidates = BuildPreferredGeminiModelList(availableModels);
            }
        }
        catch { }

        lock (_geminiModelLock)
        {
            if (string.Equals(_geminiModelKeyFingerprint, keyFingerprint, StringComparison.Ordinal))
            {
                if (candidates.Count > 0)
                {
                    _cachedGeminiModels = candidates;
                    _cachedGeminiModel = candidates[0];
                    _geminiModelCacheExpiresUtc = DateTime.UtcNow.AddHours(6);
                }
            }
        }

        return candidates;
    }

    private async Task<string> TranslateWithGeminiAsync(string text, string targetLang, string apiKey, CancellationToken cancellationToken)
    {
        string key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key)) return "Gemini APIキーが設定されていません。設定画面で登録してください。";

        string targetLangName = FormatAiTargetLanguage(targetLang);
        Task<IReadOnlyList<string>> modelDiscoveryTask = GetGeminiModelsAsync(key);
        IReadOnlyList<string> resolvedModels = modelDiscoveryTask.IsCompletedSuccessfully
            ? modelDiscoveryTask.Result
            : Array.Empty<string>();
        var modelCandidates = resolvedModels.Count > 0
            ? resolvedModels.ToList()
            : BuildFastGeminiModelList(_cachedGeminiModel).Take(1).ToList();
        string lastError = "";
        var triedModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<string?> TryModelAsync(string model, bool disableThinking)
        {
            string jsonPayload = BuildGeminiRequestPayload(model, targetLangName, text, disableThinking);
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("x-goog-api-key", key);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6.5));

            using var response = await _httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var node = JsonNode.Parse(json);
                string? translated = node?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(translated))
                {
                    _cachedGeminiModel = model;
                    return translated;
                }
                return null;
            }

            string errBody = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            // thinkingConfig 未対応の 400 のみ thinkingConfig なしで1回だけ即時リトライ
            if (disableThinking && response.StatusCode == HttpStatusCode.BadRequest &&
                errBody.Contains("thinking", StringComparison.OrdinalIgnoreCase))
            {
                return await TryModelAsync(model, disableThinking: false).ConfigureAwait(false);
            }

            try
            {
                var errNode = JsonNode.Parse(errBody);
                string? msg = errNode?["error"]?["message"]?.GetValue<string>();
                lastError = !string.IsNullOrEmpty(msg) ? $"{msg} ({model})" : $"HTTP {(int)response.StatusCode} ({model})";
            }
            catch
            {
                lastError = $"HTTP {(int)response.StatusCode} ({model})";
            }

            return null;
        }

        // 1. 起動直後に models.list が未完了でも、既知の1候補だけは直ちに試す。
        //    利用不能モデルを複数回 6 秒以上待つ初回総当たりを避ける。
        foreach (var model in modelCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            triedModels.Add(model);
            try
            {
                string? result = await TryModelAsync(model, disableThinking: true).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = $"{ex.Message} ({model})";
            }
        }

        // 2. 利用可能モデル一覧を待ち、最新の安定 Flash / Flash-Lite を優先して続行する。
        if (resolvedModels.Count == 0)
        {
            resolvedModels = await modelDiscoveryTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var model in resolvedModels)
        {
            if (!triedModels.Add(model)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string? result = await TryModelAsync(model, disableThinking: true).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = $"{ex.Message} ({model})";
            }
        }

        return $"[Gemini 翻訳エラー] {lastError}";
    }

    private async Task<string> TranslateWithOpenAiAsync(string text, string targetLang, string apiKey, CancellationToken cancellationToken)
    {
        string key = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key)) return "OpenAI APIキーが設定されていません。設定画面で登録してください。";

        try
        {
            string targetLangName = FormatAiTargetLanguage(targetLang);
            string url = "https://api.openai.com/v1/chat/completions";
            var payload = new
            {
                model = "gpt-4o-mini",
                messages = new[]
                {
                    new { role = "system", content = $"Translate into {targetLangName}. Output only the translation." },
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
                    return $"[OpenAI 翻訳エラー HTTP {(int)response.StatusCode}] {(msg ?? errBody)}";
                }
                catch
                {
                    return $"[OpenAI 翻訳エラー HTTP {(int)response.StatusCode}] {errBody}";
                }
            }

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var node = JsonNode.Parse(json);
            return node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()?.Trim() ?? text;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"[OpenAI 翻訳エラー] {ex.Message}";
        }
    }
}
