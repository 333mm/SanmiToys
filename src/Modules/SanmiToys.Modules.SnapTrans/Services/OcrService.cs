using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SanmiToys.Modules.SnapTrans.Services;

public class OcrResultDetails
{
    public bool Success => !string.IsNullOrWhiteSpace(Text);
    public string Text { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
    public string Diagnostics { get; set; } = "";
}

public class OcrService
{
    public async Task<OcrResultDetails> PerformOcrDetailedAsync(
        Bitmap sourceBitmap,
        string targetLangTag = "Auto",
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var details = new OcrResultDetails();
        var diag = new StringBuilder();

        diag.AppendLine($"[OCR 診断情報]");
        diag.AppendLine($"入力画像サイズ: {sourceBitmap.Width}x{sourceBitmap.Height}, PixelFormat: {sourceBitmap.PixelFormat}");

        var availableLangs = OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList();
        diag.AppendLine($"利用可能な Windows OCR 言語パック: {(availableLangs.Count > 0 ? string.Join(", ", availableLangs) : "なし (0件)")}");

        if (availableLangs.Count == 0)
        {
            details.ErrorCode = "0x80004005 (E_FAIL)";
            details.ErrorMessage = "Windows に OCR 言語パックがインストールされていません。Windows の「設定 > 時刻と言語 > 言語」から日本語または英語の音声認識・文字認識パックを追加してください。";
            details.Diagnostics = diag.ToString();
            return details;
        }

        Bitmap? scaledBitmap = null;
        try
        {
            // 小さい文字の認識精度向上のため、適切な倍率を計算 (フォントの高さが35px〜45px以上になるよう適応的に2.0x〜4.5xに拡大)
            double scale = 2.8;
            if (sourceBitmap.Height < 40 || sourceBitmap.Width < 80)
            {
                scale = Math.Clamp(Math.Max(200.0 / Math.Max(1, sourceBitmap.Height), 300.0 / Math.Max(1, sourceBitmap.Width)), 3.5, 4.5);
            }
            else if (sourceBitmap.Height < 80 || sourceBitmap.Width < 160)
            {
                scale = 4.0;
            }
            else if (sourceBitmap.Height < 160 || sourceBitmap.Width < 320)
            {
                scale = 3.5;
            }
            else if (sourceBitmap.Height < 300 || sourceBitmap.Width < 600)
            {
                scale = 2.8;
            }
            else if (sourceBitmap.Height > 800 || sourceBitmap.Width > 1600)
            {
                scale = 1.5;
            }

            int targetW = (int)Math.Round(sourceBitmap.Width * scale);
            int targetH = (int)Math.Round(sourceBitmap.Height * scale);

            // 最大解像度保護 (クラッシュ防止)
            if (targetW > 3800 || targetH > 3800)
            {
                double capScale = Math.Min(3800.0 / targetW, 3800.0 / targetH);
                targetW = Math.Max(1, (int)Math.Round(targetW * capScale));
                targetH = Math.Max(1, (int)Math.Round(targetH * capScale));
            }

            cancellationToken.ThrowIfCancellationRequested();
            scaledBitmap = CreateEnhancedBitmap(sourceBitmap, targetW, targetH, enhanceContrast: true, applySharpen: true);
            diag.AppendLine($"適応的画像拡大・アンシャープマスク・コントラスト最適化: {sourceBitmap.Width}x{sourceBitmap.Height} -> {targetW}x{targetH} (x{scale:F1})");

            using var softwareBitmap = await ConvertToSoftwareBitmapAsync(scaledBitmap);
            cancellationToken.ThrowIfCancellationRequested();

            OcrEngine? engine = null;

            if (!string.IsNullOrEmpty(targetLangTag) && targetLangTag != "Auto")
            {
                try
                {
                    var lang = new Language(targetLangTag);
                    if (OcrEngine.IsLanguageSupported(lang))
                    {
                        engine = OcrEngine.TryCreateFromLanguage(lang);
                        diag.AppendLine($"指定言語エンジン使用: {targetLangTag}");
                    }
                }
                catch (Exception ex)
                {
                    diag.AppendLine($"指定言語エンジン作成失敗 ({targetLangTag}): {ex.Message} (0x{ex.HResult:X8})");
                }
            }

            if (engine == null)
            {
                engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine != null)
                {
                    diag.AppendLine($"ユーザー言語エンジン使用: {engine.RecognizerLanguage.LanguageTag}");
                }
            }

            if (engine != null)
            {
                try
                {
                    var result = await engine.RecognizeAsync(softwareBitmap);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result != null && !string.IsNullOrWhiteSpace(result.Text))
                    {
                        string primaryText = FormatOcrResult(result);
                        if (!string.IsNullOrWhiteSpace(primaryText))
                        {
                            details.Text = await VerifyPrimaryResultAsync(
                                primaryText, sourceBitmap, targetW, targetH, engine, diag, cancellationToken);
                            details.Diagnostics = diag.ToString();
                            return details;
                        }
                    }
                    diag.AppendLine($"第1エンジン認識文字数: 0 (フォールバック試行)");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    details.ErrorCode = $"0x{ex.HResult:X8}";
                    details.ErrorMessage = ex.Message;
                    diag.AppendLine($"第1エンジン認識例外: {ex.Message} (0x{ex.HResult:X8})");
                }
            }

            // フォールバック 1: 利用可能な全認識言語で最善の結果を探す
            string bestText = "";
            double maxScore = double.NegativeInfinity;
            var availableRecognizerLanguages = OcrEngine.AvailableRecognizerLanguages.ToList();

            foreach (var lang in availableRecognizerLanguages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lang.LanguageTag == engine?.RecognizerLanguage.LanguageTag) continue;
                try
                {
                    var fallbackEngine = OcrEngine.TryCreateFromLanguage(lang);
                    if (fallbackEngine != null)
                    {
                        var result = await fallbackEngine.RecognizeAsync(softwareBitmap);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (result != null && !string.IsNullOrWhiteSpace(result.Text))
                        {
                            string candidate = FormatOcrResult(result);
                            double score = ScoreOcrCandidate(candidate);
                            if (score > maxScore)
                            {
                                maxScore = score;
                                bestText = candidate;
                            }
                            diag.AppendLine($"フォールバックエンジン ({lang.LanguageTag}) 認識成功: {candidate.Length} 文字");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (string.IsNullOrEmpty(details.ErrorCode)) details.ErrorCode = $"0x{ex.HResult:X8}";
                    diag.AppendLine($"フォールバックエンジン ({lang.LanguageTag}) 例外: {ex.Message} (0x{ex.HResult:X8})");
                }
            }

            if (!string.IsNullOrWhiteSpace(bestText))
            {
                details.Text = bestText;
                details.Diagnostics = diag.ToString();
                return details;
            }

            // フォールバック 2: 白黒反転画像での再試行 (ゲーム/ダークテーマ/黒背景白文字対策)
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var invertedBmp = CreateInvertedBitmap(scaledBitmap);
                var recognized = await TryRecognizeBitmapAsync(invertedBmp, engine, availableRecognizerLanguages, diag, "反転画像エンジン", cancellationToken);
                if (!string.IsNullOrWhiteSpace(recognized))
                {
                    details.Text = recognized;
                    details.Diagnostics = diag.ToString();
                    return details;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diag.AppendLine($"反転画像パイプライン例外: {ex.Message}");
            }

            // フォールバック 3: 大津の二値化 (Otsu Thresholding) での再試行 (低コントラスト・背景影除去)
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // 反転二値化（白背景黒文字）
                using var binarizedInvertedBmp = CreateBinarizedBitmap(scaledBitmap, invert: true);
                var recognizedInv = await TryRecognizeBitmapAsync(binarizedInvertedBmp, engine, availableRecognizerLanguages, diag, "二値化(反転)エンジン", cancellationToken);
                if (!string.IsNullOrWhiteSpace(recognizedInv))
                {
                    details.Text = recognizedInv;
                    details.Diagnostics = diag.ToString();
                    return details;
                }

                // 通常二値化
                using var binarizedNormalBmp = CreateBinarizedBitmap(scaledBitmap, invert: false);
                var recognizedNorm = await TryRecognizeBitmapAsync(binarizedNormalBmp, engine, availableRecognizerLanguages, diag, "二値化(通常)エンジン", cancellationToken);
                if (!string.IsNullOrWhiteSpace(recognizedNorm))
                {
                    details.Text = recognizedNorm;
                    details.Diagnostics = diag.ToString();
                    return details;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diag.AppendLine($"二値化パイプライン例外: {ex.Message}");
            }

            // フォールバック 4: 最近傍補間(Nearest Neighbor)拡大での再試行 (マインクラフト等のドット絵フォント対策)
            if (scale > 1.2)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var nnBmp = CreateNearestNeighborBitmap(sourceBitmap, targetW, targetH);
                    var recognizedNn = await TryRecognizeBitmapAsync(nnBmp, engine, availableRecognizerLanguages, diag, "最近傍通常エンジン", cancellationToken);
                    if (!string.IsNullOrWhiteSpace(recognizedNn))
                    {
                        details.Text = recognizedNn;
                        details.Diagnostics = diag.ToString();
                        return details;
                    }

                    // 最近傍反転
                    using var nnInvBmp = CreateInvertedBitmap(nnBmp);
                    var recognizedNnInv = await TryRecognizeBitmapAsync(nnInvBmp, engine, availableRecognizerLanguages, diag, "最近傍反転エンジン", cancellationToken);
                    if (!string.IsNullOrWhiteSpace(recognizedNnInv))
                    {
                        details.Text = recognizedNnInv;
                        details.Diagnostics = diag.ToString();
                        return details;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    diag.AppendLine($"最近傍補間パイプライン例外: {ex.Message}");
                }
            }

            // フォールバック 5: 元サイズ (1.0x) または別倍率での再試行
            if (scale > 1.2)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var recognizedOrig = await TryRecognizeBitmapAsync(sourceBitmap, engine, availableRecognizerLanguages, diag, "等倍(1.0x)エンジン", cancellationToken);
                    if (!string.IsNullOrWhiteSpace(recognizedOrig))
                    {
                        details.Text = recognizedOrig;
                        details.Diagnostics = diag.ToString();
                        return details;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch { }
            }

            if (string.IsNullOrEmpty(details.ErrorCode))
            {
                details.ErrorCode = "0x80004004 (E_NOTEXT)";
                details.ErrorMessage = "選択した領域内に文字が検出されませんでした。文字のコントラストが低いか、範囲が狭すぎる可能性があります。";
            }
            details.Diagnostics = diag.ToString();
            return details;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            details.ErrorCode = $"0x{ex.HResult:X8}";
            details.ErrorMessage = ex.Message;
            diag.AppendLine($"OCR パイプライン全体例外: {ex.ToString()}");
            details.Diagnostics = diag.ToString();
            return details;
        }
        finally
        {
            scaledBitmap?.Dispose();
        }
    }

    private static async Task<string> VerifyPrimaryResultAsync(
        string primaryText, Bitmap source, int width, int height, OcrEngine engine,
        StringBuilder diagnostics, CancellationToken cancellationToken)
    {
        // Limit extra recognition to small captures or text with visible signs of OCR noise.
        bool smallCapture = source.Height < 80 || source.Width < 160;
        if (!smallCapture && !LooksNoisy(primaryText)) return primaryText;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var soft = CreateEnhancedBitmap(source, width, height, enhanceContrast: false, applySharpen: false);
            var softText = await TryRecognizeBitmapAsync(
                soft, engine, Array.Empty<Language>(), diagnostics, "補正なし画像で照合", cancellationToken);
            if (softText != null && OcrComparisonKey(softText) == OcrComparisonKey(primaryText))
                return primaryText;

            cancellationToken.ThrowIfCancellationRequested();
            using var nearest = CreateNearestNeighborBitmap(source, width, height);
            var nearestText = await TryRecognizeBitmapAsync(
                nearest, engine, Array.Empty<Language>(), diagnostics, "最近傍補間画像で照合", cancellationToken);
            return SelectVerifiedText(primaryText, softText, nearestText);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnostics.AppendLine($"OCR 結果照合エラー: {ex.Message}");
            return primaryText;
        }
    }

    internal static string SelectVerifiedText(string primary, string? soft, string? nearest)
    {
        if (string.IsNullOrWhiteSpace(soft) || string.IsNullOrWhiteSpace(nearest)) return primary;

        string softKey = OcrComparisonKey(soft);
        if (softKey == OcrComparisonKey(primary) || softKey != OcrComparisonKey(nearest)) return primary;

        // Agreement from two different resampling methods can correct a clean but wrong character.
        return ScoreOcrCandidate(soft) >= ScoreOcrCandidate(primary) - 0.35 ? soft : primary;
    }

    private static string OcrComparisonKey(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    private static bool IsNoiseCharacter(char c) => c == '\uFFFD' || c == '|' || c == '_' || char.IsControl(c);

    private static bool LooksNoisy(string text) =>
        text.Count(c => !char.IsWhiteSpace(c) && IsNoiseCharacter(c)) >= 2;

    private static double ScoreOcrCandidate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return double.NegativeInfinity;

        int characters = 0;
        int lettersOrDigits = 0;
        int noise = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            characters++;
            if (Rune.IsLetterOrDigit(rune)) lettersOrDigits++;
            if (rune.IsBmp && IsNoiseCharacter((char)rune.Value)) noise++;
        }

        // Favor text content and penalize artifacts without letting length dominate language selection.
        return Math.Log(1 + lettersOrDigits) + (lettersOrDigits - 3.0 * noise) / characters;
    }

    private static async Task<string?> TryRecognizeBitmapAsync(
        Bitmap candidateBmp,
        OcrEngine? primaryEngine,
        IReadOnlyList<Language> availableLangs,
        StringBuilder diag,
        string phaseDescription,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var swBmp = await ConvertToSoftwareBitmapAsync(candidateBmp);
        cancellationToken.ThrowIfCancellationRequested();

        // 1. プライマリ言語エンジンで試行
        if (primaryEngine != null)
        {
            try
            {
                var res = await primaryEngine.RecognizeAsync(swBmp);
                cancellationToken.ThrowIfCancellationRequested();
                if (res != null && !string.IsNullOrWhiteSpace(res.Text))
                {
                    diag.AppendLine($"{phaseDescription} ({primaryEngine.RecognizerLanguage.LanguageTag}) 認識成功: {res.Text.Length} 文字");
                    return FormatOcrResult(res);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diag.AppendLine($"{phaseDescription} ({primaryEngine.RecognizerLanguage.LanguageTag}) 例外: {ex.Message}");
            }
        }

        // 2. 利用可能なフォールバック言語で試行
        string best = "";
        double maxScore = double.NegativeInfinity;
        foreach (var lang in availableLangs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (primaryEngine != null && lang.LanguageTag == primaryEngine.RecognizerLanguage.LanguageTag)
                continue;

            try
            {
                var fbEngine = OcrEngine.TryCreateFromLanguage(lang);
                if (fbEngine != null)
                {
                    var res = await fbEngine.RecognizeAsync(swBmp);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (res != null && !string.IsNullOrWhiteSpace(res.Text))
                    {
                        string candidate = FormatOcrResult(res);
                        double score = ScoreOcrCandidate(candidate);
                        if (score > maxScore)
                        {
                            maxScore = score;
                            best = candidate;
                        }
                        diag.AppendLine($"{phaseDescription} ({lang.LanguageTag}) 認識成功: {candidate.Length} 文字");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                diag.AppendLine($"{phaseDescription} ({lang.LanguageTag}) 例外: {ex.Message}");
            }
        }

        return !string.IsNullOrWhiteSpace(best) ? best : null;
    }

    private static Bitmap CreateEnhancedBitmap(Bitmap src, int width, int height, bool enhanceContrast, bool applySharpen = true)
    {
        var dst = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;

            if (enhanceContrast)
            {
                // コントラストを 25% 引き上げ、文字の輪郭と背景を鮮明に分離
                float c = 1.25f;
                float t = (1.0f - c) / 2.0f;
                var colorMatrix = new ColorMatrix(new float[][]
                {
                    new float[] { c, 0, 0, 0, 0 },
                    new float[] { 0, c, 0, 0, 0 },
                    new float[] { 0, 0, c, 0, 0 },
                    new float[] { 0, 0, 0, 1, 0 },
                    new float[] { t, t, t, 0, 1 }
                });
                using var attributes = new ImageAttributes();
                attributes.SetColorMatrix(colorMatrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                g.DrawImage(src, new Rectangle(0, 0, width, height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attributes);
            }
            else
            {
                g.DrawImage(src, 0, 0, width, height);
            }
        }

        if (applySharpen)
        {
            try
            {
                var sharpened = ApplySharpen(dst, strength: 0.65f);
                dst.Dispose();
                return sharpened;
            }
            catch
            {
                // 例外時はシャープ化前の dst を安全に返却
                return dst;
            }
        }

        return dst;
    }

    private static Bitmap ApplySharpen(Bitmap src, float strength = 0.65f)
    {
        // 3x3 アンシャープマスキング畳み込みフィルターによる極小文字輪郭先鋭化
        int w = src.Width;
        int h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);

        BitmapData srcData = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dstData = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

        try
        {
            int bytes = Math.Abs(srcData.Stride) * h;
            byte[] rgbValues = new byte[bytes];
            byte[] resultValues = new byte[bytes];

            Marshal.Copy(srcData.Scan0, rgbValues, 0, bytes);
            Array.Copy(rgbValues, resultValues, bytes);

            int stride = srcData.Stride;
            float centerWeight = 1.0f + 4.0f * strength;
            float edgeWeight = -strength;

            for (int y = 1; y < h - 1; y++)
            {
                int rowOffset = y * stride;
                int prevRowOffset = (y - 1) * stride;
                int nextRowOffset = (y + 1) * stride;

                for (int x = 1; x < w - 1; x++)
                {
                    int idx = rowOffset + x * 4;

                    for (int c = 0; c < 3; c++) // B, G, R (Alpha は変更しない)
                    {
                        float val = rgbValues[idx + c] * centerWeight +
                                    (rgbValues[prevRowOffset + x * 4 + c] +
                                     rgbValues[nextRowOffset + x * 4 + c] +
                                     rgbValues[rowOffset + (x - 1) * 4 + c] +
                                     rgbValues[rowOffset + (x + 1) * 4 + c]) * edgeWeight;

                        resultValues[idx + c] = (byte)Math.Clamp(val, 0f, 255f);
                    }
                }
            }

            Marshal.Copy(resultValues, 0, dstData.Scan0, bytes);
        }
        finally
        {
            src.UnlockBits(srcData);
            dst.UnlockBits(dstData);
        }

        return dst;
    }

    /// <summary>
    /// 画像の色を反転（ネガ反転）します。
    /// 黒背景に白文字のゲーム画面やダークテーマUIを白背景黒文字に変換し、Windows OCRの認識率を飛躍的に向上させます。
    /// </summary>
    public static Bitmap CreateInvertedBitmap(Bitmap src)
    {
        var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dst))
        {
            var colorMatrix = new ColorMatrix(new float[][]
            {
                new float[] {-1,  0,  0,  0, 0 },
                new float[] { 0, -1,  0,  0, 0 },
                new float[] { 0,  0, -1,  0, 0 },
                new float[] { 0,  0,  0,  1, 0 },
                new float[] { 1,  1,  1,  0, 1 }
            });
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(colorMatrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
            g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attributes);
        }
        return dst;
    }

    /// <summary>
    /// 大津の二値化 (Otsu's Thresholding) アルゴリズムにより、低コントラスト画像や影付き文字を完全な白黒二値画像へ変換します。
    /// </summary>
    public static Bitmap CreateBinarizedBitmap(Bitmap src, bool invert = false)
    {
        int w = src.Width;
        int h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);

        BitmapData srcData = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dstData = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

        try
        {
            int bytes = Math.Abs(srcData.Stride) * h;
            byte[] rgbValues = new byte[bytes];
            byte[] resultValues = new byte[bytes];

            Marshal.Copy(srcData.Scan0, rgbValues, 0, bytes);

            // 1. グレースケール化とヒストグラム計算
            int[] hist = new int[256];
            int totalPixels = w * h;

            for (int y = 0; y < h; y++)
            {
                int row = y * srcData.Stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte gray = (byte)(0.299f * rgbValues[idx + 2] + 0.587f * rgbValues[idx + 1] + 0.114f * rgbValues[idx]);
                    hist[gray]++;
                }
            }

            // 2. 大津の二値化でクラス間分散を最大化する閾値を算出
            float sum = 0;
            for (int t = 0; t < 256; t++) sum += t * hist[t];

            float sumB = 0;
            int wB = 0;
            float varMax = 0;
            int threshold = 128;

            for (int t = 0; t < 256; t++)
            {
                wB += hist[t];
                if (wB == 0) continue;
                int wF = totalPixels - wB;
                if (wF == 0) break;

                sumB += t * hist[t];
                float mB = sumB / wB;
                float mF = (sum - sumB) / wF;

                float varBetween = (float)wB * (float)wF * (mB - mF) * (mB - mF);
                if (varBetween > varMax)
                {
                    varMax = varBetween;
                    threshold = t;
                }
            }

            // 3. 閾値に基づく二値化
            for (int y = 0; y < h; y++)
            {
                int row = y * srcData.Stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte gray = (byte)(0.299f * rgbValues[idx + 2] + 0.587f * rgbValues[idx + 1] + 0.114f * rgbValues[idx]);
                    byte val = gray > threshold ? (byte)255 : (byte)0;
                    if (invert) val = (byte)(255 - val);

                    resultValues[idx] = val;     // B
                    resultValues[idx + 1] = val; // G
                    resultValues[idx + 2] = val; // R
                    resultValues[idx + 3] = 255; // A
                }
            }

            Marshal.Copy(resultValues, 0, dstData.Scan0, bytes);
        }
        finally
        {
            src.UnlockBits(srcData);
            dst.UnlockBits(dstData);
        }

        return dst;
    }

    /// <summary>
    /// 最近傍補間 (Nearest Neighbor) で画像を拡大します。
    /// マインクラフト等のドット絵フォントにおいて、バイキュービック補間でエッジがボケて認識不能になる現象を完全に防止します。
    /// </summary>
    public static Bitmap CreateNearestNeighborBitmap(Bitmap src, int width, int height)
    {
        var dst = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.None;
            g.DrawImage(src, 0, 0, width, height);
        }
        return dst;
    }

    private static async Task<SoftwareBitmap> ConvertToSoftwareBitmapAsync(Bitmap bitmap)
    {
        using var memoryStream = new MemoryStream();
        bitmap.Save(memoryStream, ImageFormat.Png);
        memoryStream.Position = 0;

        var randomAccessStream = memoryStream.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(randomAccessStream);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

        return SoftwareBitmap.Convert(
            softwareBitmap,
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);
    }

    private static string FormatOcrResult(OcrResult result)
    {
        var sb = new StringBuilder();
        foreach (var line in result.Lines)
        {
            var lineSb = new StringBuilder();
            for (int i = 0; i < line.Words.Count; i++)
            {
                var word = line.Words[i];
                if (i > 0)
                {
                    var prevWord = line.Words[i - 1];
                    char prevLastChar = prevWord.Text.Length > 0 ? prevWord.Text[^1] : ' ';
                    char currFirstChar = word.Text.Length > 0 ? word.Text[0] : ' ';

                    // 前後の単語の境界文字がどちらもCJK（日本語・中国語等）ならスペースを挟まない
                    if (!IsCjkChar(prevLastChar) || !IsCjkChar(currFirstChar))
                    {
                        lineSb.Append(' ');
                    }
                }
                lineSb.Append(word.Text);
            }
            sb.AppendLine(lineSb.ToString());
        }
        return CleanOcrText(sb.ToString());
    }

    public static string CleanOcrText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var cleanedLines = new List<string>();

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // 連続する空白・タブ・全角スペースを単一スペースに正規化
            line = System.Text.RegularExpressions.Regex.Replace(line, @"[ \t\u3000]+", " ");

            // CJK文字とCJK文字の間の不要な半角スペースを排除 (例: "こ ん に ち は" -> "こんにちは")
            line = System.Text.RegularExpressions.Regex.Replace(
                line, 
                @"(?<=[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF\u3400-\u4DBF\uFF00-\uFFEF])\s+(?=[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF\u3400-\u4DBF\uFF00-\uFFEF])", 
                "");

            // CJK文字と全角約物（、。！？（）「」等）の間の不要なスペースを排除
            line = System.Text.RegularExpressions.Regex.Replace(
                line, 
                @"(?<=[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF\u3400-\u4DBF\uFF00-\uFFEF])\s+([、。！？：；（）「」『』【】・…])", 
                "$1");
            line = System.Text.RegularExpressions.Regex.Replace(
                line, 
                @"([、。！？：；（）「」『』【】・…])\s+(?=[\u3040-\u309F\u30A0-\u30FF\u4E00-\u9FFF\u3400-\u4DBF\uFF00-\uFFEF])", 
                "$1");

            cleanedLines.Add(line.Trim());
        }

        return string.Join(Environment.NewLine, cleanedLines);
    }

    private static bool IsCjkChar(char c)
    {
        return (c >= 0x3040 && c <= 0x309F) || // ひらがな
               (c >= 0x30A0 && c <= 0x30FF) || // カタカナ
               (c >= 0x4E00 && c <= 0x9FFF) || // CJK統合漢字
               (c >= 0x3400 && c <= 0x4DBF) || // CJK統合漢字拡張A
               (c >= 0x3000 && c <= 0x303F) || // CJK記号・句読点
               (c >= 0xFF00 && c <= 0xFFEF);   // 全角英数・半角カナ
    }
}
