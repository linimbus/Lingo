using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LingoControl.App;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LingoControl.Core;

/// <summary>An actionable OCR error (missing model, invalid input, inference failure …).</summary>
public sealed class OcrException : Exception
{
    public OcrException(string message) : base(message)
    {
    }
}

public sealed record OcrWordResult
{
    public required string Text { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Right { get; init; }
    public required int Bottom { get; init; }
    public required int CenterX { get; init; }
    public required int CenterY { get; init; }
}

public sealed record OcrLineResult
{
    public required string Text { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Right { get; init; }
    public required int Bottom { get; init; }
    public required int CenterX { get; init; }
    public required int CenterY { get; init; }
    public required IReadOnlyList<OcrWordResult> Words { get; init; }
}

public sealed record OcrRegionInfo
{
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
}

public sealed record OcrProcessingInfo
{
    public required bool HighPrecision { get; init; }
    public required double Scale { get; init; }
    public required int TileCount { get; init; }
    public required bool FallbackUsed { get; init; }
    public required string Preprocess { get; init; }
    public required int MaxImageDimension { get; init; }
    public required long DurationMs { get; init; }

    /// <summary>Inference backend telemetry shared with element detection.</summary>
    public string Backend { get; init; } = "cpu";
    public string RequestedBackend { get; init; } = "directml";
    public bool BackendFallback { get; init; }
    public string ModelVersion { get; init; } = "PP-OCR";
    public string ModelTier { get; init; } = "small";
    public string DetModel { get; init; } = string.Empty;
    public string RecModel { get; init; } = string.Empty;
    public string ClsModel { get; init; } = string.Empty;
    public long DetDurationMs { get; init; }
    public long RecDurationMs { get; init; }
    public int DetectedLineCount { get; init; }
}

public sealed record OcrResultData
{
    public required string ConnectionId { get; init; }
    public required long FrameSequence { get; init; }
    public required bool Fresh { get; init; }
    public required string CapturedAt { get; init; }
    public required string Text { get; init; }
    public required bool HasText { get; init; }
    public required IReadOnlyList<OcrLineResult> Lines { get; init; }
    public required IReadOnlyList<OcrWordResult> Words { get; init; }
    public required int LineCount { get; init; }
    public required int WordCount { get; init; }
    public required int CharCount { get; init; }
    public required OcrRegionInfo Region { get; init; }
    public required int FullWidth { get; init; }
    public required int FullHeight { get; init; }
    public required string Language { get; init; }
    public required string Engine { get; init; }
    public required string CoordinateSpace { get; init; }
    public required OcrProcessingInfo Processing { get; init; }
    public required bool CacheHit { get; init; }

    /// <summary>Optional icon/UI element detection result fused with this OCR result.</summary>
    public ElementDetectionData? Elements { get; init; }

    /// <summary>Screen capture metadata when the input came from a live screenshot.</summary>
    public ScreenshotInfo? Screenshot { get; init; }
}

public sealed record OcrModelFiles
{
    public required string Tier { get; init; }
    public required string Version { get; init; }
    public required string Directory { get; init; }
    public required string DetModelPath { get; init; }
    public required string RecModelPath { get; init; }
    public required string ClsModelPath { get; init; }
    public string? DictionaryPath { get; init; }
    public required string Stamp { get; init; }
}

public sealed record OcrTextMatch
{
    public required string Text { get; init; }
    public required string LineText { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Right { get; init; }
    public required int Bottom { get; init; }
    public required int CenterX { get; init; }
    public required int CenterY { get; init; }
}

public static class OcrTextSearch
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>Finds text in OCR line results. Query matching runs against the reconstructed line text.</summary>
    public static (List<OcrTextMatch> Matches, bool Truncated) Find(
        OcrResultData ocr, string query, string mode, bool ignoreCase, int maxResults)
    {
        query = query.Trim();
        if (query.Length == 0)
        {
            throw new OcrException("查询文本不能为空。");
        }

        mode = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (mode is not ("contains" or "exact" or "regex"))
        {
            throw new OcrException("参数 'match_mode' 只能是 contains、exact 或 regex。");
        }

        Regex? regex = null;
        if (mode == "regex")
        {
            try
            {
                regex = new Regex(
                    query,
                    RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None),
                    RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                throw new OcrException($"正则表达式无效：{ex.Message}");
            }
        }

        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var matches = new List<OcrTextMatch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool truncated = false;

        foreach (OcrLineResult line in ocr.Lines)
        {
            string lineText = line.Text;
            if (string.IsNullOrWhiteSpace(lineText))
            {
                continue;
            }

            List<(int Start, int End, OcrWordResult Word)> spans = MapWordSpans(line);
            if (mode == "exact")
            {
                if (string.Equals(lineText.Trim(), query, comparison))
                {
                    AddMatch(lineText, lineText, line, spans, 0, lineText.Length);
                }

                continue;
            }

            if (mode == "contains")
            {
                int from = 0;
                while (from <= lineText.Length - query.Length)
                {
                    int index = lineText.IndexOf(query, from, comparison);
                    if (index < 0)
                    {
                        break;
                    }

                    if (!AddMatch(lineText.Substring(index, query.Length), lineText, line, spans, index, query.Length))
                    {
                        truncated = true;
                        return (matches, truncated);
                    }

                    from = index + Math.Max(1, query.Length);
                }

                continue;
            }

            // regex
            try
            {
                foreach (Match match in regex!.Matches(lineText))
                {
                    if (!match.Success || match.Length == 0)
                    {
                        continue;
                    }

                    if (!AddMatch(match.Value, lineText, line, spans, match.Index, match.Length))
                    {
                        truncated = true;
                        return (matches, truncated);
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                throw new OcrException("正则表达式匹配超时，请简化表达式或搜索范围。");
            }
        }

        matches.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return (matches, truncated);

        bool AddMatch(
            string matchedText, string fullLine, OcrLineResult line,
            List<(int Start, int End, OcrWordResult Word)> spans, int start, int length)
        {
            int end = start + length;
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            foreach ((int wordStart, int wordEnd, OcrWordResult word) in spans)
            {
                if (wordStart < end && wordEnd > start)
                {
                    x0 = Math.Min(x0, word.X);
                    y0 = Math.Min(y0, word.Y);
                    x1 = Math.Max(x1, word.Right);
                    y1 = Math.Max(y1, word.Bottom);
                }
            }

            if (x0 == int.MaxValue)
            {
                x0 = line.X;
                y0 = line.Y;
                x1 = line.Right;
                y1 = line.Bottom;
            }

            int width = Math.Max(1, x1 - x0);
            int height = Math.Max(1, y1 - y0);
            string key = $"{matchedText}|{x0}|{y0}|{width}|{height}";
            if (!seen.Add(key))
            {
                return true;
            }

            if (matches.Count >= maxResults)
            {
                return false;
            }

            matches.Add(new OcrTextMatch
            {
                Text = matchedText,
                LineText = fullLine,
                X = x0,
                Y = y0,
                Width = width,
                Height = height,
                Right = x0 + width,
                Bottom = y0 + height,
                CenterX = x0 + width / 2,
                CenterY = y0 + height / 2,
            });
            return true;
        }
    }

    private static List<(int Start, int End, OcrWordResult Word)> MapWordSpans(OcrLineResult line)
    {
        var spans = new List<(int Start, int End, OcrWordResult Word)>(line.Words.Count);
        int cursor = 0;
        foreach (OcrWordResult word in line.Words)
        {
            string text = word.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            int index = line.Text.IndexOf(text, Math.Min(cursor, line.Text.Length), StringComparison.Ordinal);
            if (index < 0)
            {
                index = line.Text.IndexOf(text, StringComparison.Ordinal);
            }

            if (index < 0)
            {
                continue;
            }

            spans.Add((index, index + text.Length, word));
            cursor = index + text.Length;
        }

        return spans;
    }
}

/// <summary>
/// PP-OCR text recognition running on the shared ONNX Runtime inference backend.
/// Model tiers: small = PP-OCRv6 small (default, high accuracy), mobile = PP-OCRv5 mobile
/// (fast), server = PP-OCRv5 server (highest accuracy). Uses DBNet text detection,
/// 180-degree direction classification and CTC recognition. DirectML GPU acceleration is
/// attempted first with automatic CPU fallback, and model sessions share the idle cache in
/// <see cref="OnnxInferenceRuntime"/>.
/// </summary>
public static class OcrService
{
    public const string EngineName = "PP-OCR";
    public const string DefaultModelTier = SmallModelTier;
    public const string SmallModelTier = "small";
    public const string MobileModelTier = "mobile";
    public const string ServerModelTier = "server";

    // PP-OCRv6 small (default tier).
    public const string SmallDetModelName = "PP-OCRv6_det_small.onnx";
    public const string SmallRecModelName = "PP-OCRv6_rec_small.onnx";
    public const string V6DictionaryFileName = "ppocrv6_dict.txt";

    // PP-OCRv5 mobile / server tiers.
    public const string MobileDetModelName = "ch_PP-OCRv5_det_mobile.onnx";
    public const string MobileRecModelName = "ch_PP-OCRv5_rec_mobile.onnx";
    public const string ServerDetModelName = "ch_PP-OCRv5_det_server.onnx";
    public const string ServerRecModelName = "ch_PP-OCRv5_rec_server.onnx";
    public const string V5DictionaryFileName = "ppocrv5_dict.txt";

    // Legacy PP-OCRv4 names used only as a custom-directory fallback for mobile/server.
    public const string LegacyMobileDetModelName = "ch_PP-OCRv4_det_infer.onnx";
    public const string LegacyMobileRecModelName = "ch_PP-OCRv4_rec_infer.onnx";
    public const string LegacyServerDetModelName = "ch_PP-OCRv4_det_server_infer.onnx";
    public const string LegacyServerRecModelName = "ch_PP-OCRv4_rec_server_infer.onnx";
    public const string LegacyDictionaryFileName = "ppocr_keys_v1.txt";

    public const string ClsModelName = "ch_ppocr_mobile_v2.0_cls_infer.onnx";
    public const string DictionaryFileName = V6DictionaryFileName;

    private const int OcrCacheFormatVersion = 5;
    private const int MaxCacheEntries = 64;
    private const int OcrDiskCachePruneInterval = 64;

    public const int DefaultOcrCacheMaxFiles = 1000;
    public const int MinOcrCacheMaxFiles = 1;
    public const int MaxOcrCacheMaxFiles = 1_000_000;

    // Detection tiling and DBNet parameters (RapidOCR PP-OCRv5/v6 defaults).
    private const int TileMaxWidth = 1920;
    private const int TileMaxHeight = 1200;
    private const int TileOverlapSourcePixels = 160;
    private const int DetLimitSideLen = 736;
    private const float DetThresh = 0.3f;
    private const float DetBoxThresh = 0.5f;
    private const float DetUnclipRatio = 1.6f;
    private const int DetMinSize = 3;
    private const int DetMaxCandidates = 1000;

    // Recognition parameters.
    private const int ClsImageHeight = 48;
    private const int ClsImageWidth = 192;
    private const float ClsThresh = 0.9f;
    private const int RecImageHeight = 48;
    private const int RecMinWidth = 320;
    private const int RecMaxWidth = 4096;
    private const int RecBatchSize = 6;
    private const int ClsBatchSize = 16;
    private const float RecTextScore = 0.5f;

    private static readonly string[] SupportedLanguages = { "zh-Hans-CN", "zh-CN", "en-US", "en-GB" };

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, OcrContent> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();
    private static int _ocrWritesSincePrune;
    private static int _ocrPruneMaxFiles;
    private static int _ocrPruneRunning;

    public static int NormalizeOcrCacheMaxFiles(int value)
    {
        return Math.Clamp(value, MinOcrCacheMaxFiles, MaxOcrCacheMaxFiles);
    }

    public static string NormalizeModelTier(string? tier)
    {
        string value = (tier ?? DefaultModelTier).Trim().ToLowerInvariant();
        return value switch
        {
            "mobile" or "fast" or "v5-mobile" or "v5_mobile" or "ppocrv5-mobile" or "pp-ocrv5-mobile"
                or "v5" or "ppocrv5" or "pp-ocrv5" => MobileModelTier,
            "server" or "high" or "accurate" or "v5-server" or "v5_server" or "ppocrv5-server"
                or "pp-ocrv5-server" => ServerModelTier,
            "small" or "default" or "v6" or "ppocrv6" or "pp-ocrv6" or "v6-small" or "v6_small"
                or "ppocrv6-small" or "pp-ocrv6-small" or "auto" => SmallModelTier,
            _ => SmallModelTier,
        };
    }

    /// <summary>Returns the engine version associated with a tier (for diagnostics/UI).</summary>
    public static string GetModelVersionForTier(string? tier)
    {
        return NormalizeModelTier(tier) == SmallModelTier ? "PP-OCRv6" : "PP-OCRv5";
    }

    /// <summary>OCR cache subdirectory under the configured element cache directory.</summary>
    public static string GetOcrCacheDirectory(AppSettings settings)
    {
        return Path.Combine(ElementDetectionService.ResolveElementCacheDirectory(settings), "ocr");
    }

    public static IReadOnlyList<string> GetAvailableLanguages()
    {
        return SupportedLanguages;
    }

    /// <summary>Returns the supported language tag matching the requested tag, or null for auto/unsupported.</summary>
    public static string? ResolveAvailableLanguage(string? requestedLanguage)
    {
        if (string.IsNullOrWhiteSpace(requestedLanguage) ||
            string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string requested = requestedLanguage.Trim().Replace('_', '-');
        return SupportedLanguages.FirstOrDefault(tag => string.Equals(tag, requested, StringComparison.OrdinalIgnoreCase))
            ?? SupportedLanguages.FirstOrDefault(tag => tag.StartsWith(requested + "-", StringComparison.OrdinalIgnoreCase))
            ?? SupportedLanguages.FirstOrDefault(tag =>
                tag.StartsWith(requested.Split('-')[0] + "-", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when auto/empty or a PP-OCRv5/v6 Chinese/English language tag is requested.</summary>
    public static bool IsLanguageAvailable(string? requestedLanguage)
    {
        if (string.IsNullOrWhiteSpace(requestedLanguage) ||
            string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ResolveAvailableLanguage(requestedLanguage) is not null;
    }

    /// <summary>Resolves the PP-OCR model files for the configured tier (small / mobile / server).</summary>
    public static OcrModelFiles ResolveModelFiles(AppSettings? settings)
    {
        string tier = NormalizeModelTier(
            FirstNonEmpty(Environment.GetEnvironmentVariable("LINGO_OCR_TIER"), settings?.OcrModelTier));
        List<OcrProfileSpec> candidates = GetProfileCandidates(tier);
        OcrProfileSpec primary = candidates[0];

        string configuredDir = FirstNonEmpty(
            Environment.GetEnvironmentVariable("LINGO_OCR_MODEL_DIR"), settings?.OcrModelDirectory).Trim().Trim('"');
        if (configuredDir.Length > 0)
        {
            var explicitDirs = new List<string>();
            if (Path.IsPathRooted(configuredDir))
            {
                explicitDirs.Add(configuredDir);
            }
            else
            {
                explicitDirs.Add(Path.Combine(AppContext.BaseDirectory, configuredDir));
                explicitDirs.Add(Path.Combine(AppPaths.DataDirectory, configuredDir));
                explicitDirs.Add(Path.GetFullPath(configuredDir));
            }

            foreach (string candidateDir in explicitDirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(candidateDir))
                {
                    continue;
                }

                OcrModelFiles? resolved = TryResolveModelFiles(candidateDir, candidates);
                if (resolved is not null)
                {
                    return resolved;
                }

                throw new OcrException(
                    $"OCR 模型目录缺少 {tier} 档位模型文件。目录：{candidateDir}，需要 {primary.DetName}、{primary.RecName}、{ClsModelName}。");
            }

            throw new OcrException(
                $"OCR 模型目录不存在：{configuredDir}。请检查 settings.json 的 ocrModelDirectory 或环境变量 LINGO_OCR_MODEL_DIR。");
        }

        var searchDirs = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Models", "ocr"),
            Path.Combine(AppContext.BaseDirectory, "Models"),
            Path.Combine(AppPaths.DataDirectory, "Models", "ocr"),
            Path.Combine(AppPaths.DataDirectory, "Models"),
        };
        foreach (string dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            OcrModelFiles? resolved = TryResolveModelFiles(dir, candidates);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        throw new OcrException(
            $"未找到 {primary.Version} {tier} 档位 OCR 模型（{primary.DetName}、{primary.RecName}、{ClsModelName}）。" +
            "请将模型包解压到程序目录的 Models\\ocr 文件夹、应用数据目录 Models\\ocr，" +
            "或在 settings.json 中设置 ocrModelTier / ocrModelDirectory / 环境变量 LINGO_OCR_TIER、LINGO_OCR_MODEL_DIR。");
    }

    private static OcrModelFiles? TryResolveModelFiles(
        string directory, IReadOnlyList<OcrProfileSpec> candidates)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        string cls = Path.Combine(directory, ClsModelName);
        if (!File.Exists(cls))
        {
            return null;
        }

        foreach (OcrProfileSpec spec in candidates)
        {
            string det = Path.Combine(directory, spec.DetName);
            string rec = Path.Combine(directory, spec.RecName);
            if (!File.Exists(det) || !File.Exists(rec))
            {
                continue;
            }

            string dictPath = Path.Combine(directory, spec.DictName);
            string? dictionary = File.Exists(dictPath) ? dictPath : null;
            string stamp = BuildModelStamp(spec.Tier, spec.Version, det, rec, cls, dictionary);
            return new OcrModelFiles
            {
                Tier = spec.Tier,
                Version = spec.Version,
                Directory = Path.GetFullPath(directory),
                DetModelPath = Path.GetFullPath(det),
                RecModelPath = Path.GetFullPath(rec),
                ClsModelPath = Path.GetFullPath(cls),
                DictionaryPath = dictionary is null ? null : Path.GetFullPath(dictionary),
                Stamp = stamp,
            };
        }

        return null;
    }

    private static List<OcrProfileSpec> GetProfileCandidates(string tier)
    {
        if (tier == MobileModelTier)
        {
            return new List<OcrProfileSpec>
            {
                new(MobileModelTier, "PP-OCRv5", MobileDetModelName, MobileRecModelName, V5DictionaryFileName),
                new(MobileModelTier, "PP-OCRv4", LegacyMobileDetModelName, LegacyMobileRecModelName, LegacyDictionaryFileName),
            };
        }

        if (tier == ServerModelTier)
        {
            return new List<OcrProfileSpec>
            {
                new(ServerModelTier, "PP-OCRv5", ServerDetModelName, ServerRecModelName, V5DictionaryFileName),
                new(ServerModelTier, "PP-OCRv4", LegacyServerDetModelName, LegacyServerRecModelName, LegacyDictionaryFileName),
            };
        }

        return new List<OcrProfileSpec>
        {
            new(SmallModelTier, "PP-OCRv6", SmallDetModelName, SmallRecModelName, V6DictionaryFileName),
        };
    }

    private static string BuildModelStamp(
        string tier, string version, string det, string rec, string cls, string? dictionary)
    {
        static string FileStamp(string path)
        {
            var info = new FileInfo(path);
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }

        return string.Join(
            "|", version, tier, FileStamp(det), FileStamp(rec), FileStamp(cls),
            dictionary is null ? "nodict" : FileStamp(dictionary));
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    public static Task<OcrResultData> RecognizeAsync(
        string cacheScope, FrameSnapshot frame, string? requestedLanguage, CancellationToken ct = default)
    {
        return RecognizeAsync(cacheScope, frame, requestedLanguage, settings: null, ct);
    }

    public static async Task<OcrResultData> RecognizeAsync(
        string cacheScope, FrameSnapshot frame, string? requestedLanguage, AppSettings? settings,
        CancellationToken ct = default)
    {
        AppSettings effective = settings ?? new AppSettings();
        OnnxInferenceRuntime.Configure(effective);
        OcrModelFiles models = ResolveModelFiles(effective);
        string backend = OnnxInferenceRuntime.ResolveRequestedBackend(effective);
        string language = NormalizeLanguageTag(requestedLanguage);
        string langKey = language.ToLowerInvariant();
        string cacheKey = string.Join(
            "|", cacheScope, frame.FrameSequence, frame.FullWidth, frame.FullHeight,
            frame.X, frame.Y, frame.Width, frame.Height, langKey, backend, models.Stamp);
        (OcrContent content, bool cacheHit) = await GetOrRecognizeAsync(
            cacheKey, frame, requestedLanguage, language, langKey, effective, models, backend, ct).ConfigureAwait(false);
        return BuildResult(cacheScope, frame, content, cacheHit);
    }

    /// <summary>Direct framebuffer OCR entry point used by tests and non-cached callers.</summary>
    public static Task<OcrResultData> RecognizeRawAsync(
        byte[] bgra, int width, int height, int offsetX, int offsetY, int fullWidth, int fullHeight,
        string? language = null, CancellationToken ct = default)
    {
        return RecognizeRawAsync(bgra, width, height, offsetX, offsetY, fullWidth, fullHeight, language, settings: null, ct);
    }

    /// <summary>Direct framebuffer OCR entry point with optional persistent content cache.</summary>
    public static async Task<OcrResultData> RecognizeRawAsync(
        byte[] bgra, int width, int height, int offsetX, int offsetY, int fullWidth, int fullHeight,
        string? language, AppSettings? settings, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var frame = new FrameSnapshot
        {
            Png = Array.Empty<byte>(),
            Bgra = bgra,
            Width = width,
            Height = height,
            FullWidth = fullWidth,
            FullHeight = fullHeight,
            X = offsetX,
            Y = offsetY,
            FrameSequence = 0,
            Fresh = false,
            CapturedAt = DateTime.UtcNow,
        };
        AppSettings effective = settings ?? new AppSettings();
        OnnxInferenceRuntime.Configure(effective);
        OcrModelFiles models = ResolveModelFiles(effective);
        string backend = OnnxInferenceRuntime.ResolveRequestedBackend(effective);
        string resolvedLanguage = NormalizeLanguageTag(language);
        string langKey = resolvedLanguage.ToLowerInvariant();
        (OcrContent content, bool cacheHit) = await GetOrRecognizeAsync(
            memoryKey: null, frame, language, resolvedLanguage, langKey, effective, models, backend, ct).ConfigureAwait(false);
        return BuildResult(string.Empty, frame, content, cacheHit);
    }

    private static string NormalizeLanguageTag(string? requestedLanguage)
    {
        if (string.IsNullOrWhiteSpace(requestedLanguage) ||
            string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-Hans-CN";
        }

        string requested = requestedLanguage.Trim().Replace('_', '-');
        string? match = ResolveAvailableLanguage(requested);
        if (match is not null)
        {
            return match;
        }

        // PP-OCRv5/v6 ch models can still recognize Latin/CJK text; keep the requested tag as-is.
        return requested;
    }

    private static async Task<(OcrContent Content, bool CacheHit)> GetOrRecognizeAsync(
        string? memoryKey, FrameSnapshot frame, string? requestedLanguage, string resolvedLanguage, string langKey,
        AppSettings settings, OcrModelFiles models, string backend, CancellationToken ct)
    {
        bool cacheEnabled = settings.OcrCacheEnabled;
        if (memoryKey is not null && cacheEnabled)
        {
            lock (CacheLock)
            {
                if (Cache.TryGetValue(memoryKey, out OcrContent? hit))
                {
                    return (hit, true);
                }
            }
        }

        string? cacheDirectory = null;
        string? diskKey = null;
        int maxFiles = DefaultOcrCacheMaxFiles;
        if (settings is { OcrCacheEnabled: true })
        {
            try
            {
                cacheDirectory = GetOcrCacheDirectory(settings);
                maxFiles = NormalizeOcrCacheMaxFiles(settings.OcrCacheMaxFiles);
                string pixelHash = ComputeFramePixelHash(frame.Bgra, frame.Width, frame.Height);
                string geometry = string.Join(
                    ",", frame.X, frame.Y, frame.Width, frame.Height, frame.FullWidth, frame.FullHeight);
                diskKey = HashText(string.Join(
                    "|", "ocr-v" + OcrCacheFormatVersion, "ppocr", pixelHash, geometry, langKey, backend, models.Stamp));
                if (TryReadDiskCache(cacheDirectory, diskKey, frame, out OcrContent diskHit))
                {
                    if (memoryKey is not null)
                    {
                        RememberMemory(memoryKey, diskHit);
                    }

                    return (diskHit, true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OcrException)
            {
                // Cache resolution or hashing is optional; a bad path must never break OCR.
                cacheDirectory = null;
                diskKey = null;
            }
        }

        ct.ThrowIfCancellationRequested();
        OcrContent content = await RecognizeCoreAsync(
            frame.Bgra, frame.Width, frame.Height, frame.X, frame.Y, frame.FullWidth, frame.FullHeight,
            requestedLanguage, resolvedLanguage, settings, models, backend, ct).ConfigureAwait(false);
        if (memoryKey is not null && cacheEnabled)
        {
            RememberMemory(memoryKey, content);
        }

        if (cacheDirectory is not null && diskKey is not null)
        {
            TryWriteDiskCache(cacheDirectory, diskKey, content, maxFiles);
        }

        return (content, false);
    }

    private static void RememberMemory(string key, OcrContent content)
    {
        lock (CacheLock)
        {
            if (Cache.ContainsKey(key))
            {
                return;
            }

            Cache[key] = content;
            CacheOrder.Enqueue(key);
            while (CacheOrder.Count > MaxCacheEntries)
            {
                string old = CacheOrder.Dequeue();
                Cache.Remove(old);
            }
        }
    }

    private static string ComputeFramePixelHash(byte[] bgra, int width, int height)
    {
        long expected = (long)width * height * 4;
        if (width <= 0 || height <= 0 || bgra is null || expected <= 0 || expected > bgra.Length)
        {
            throw new OcrException("OCR 原始画面数据不完整。");
        }

        return Convert.ToHexString(SHA256.HashData(bgra.AsSpan(0, (int)expected))).ToLowerInvariant();
    }

    private static string HashText(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static string GetDiskCachePath(string directory, string key)
    {
        string shard = key.Length >= 2 ? key[..2] : "00";
        return Path.Combine(directory, shard, key + ".json");
    }

    private static bool TryReadDiskCache(
        string directory, string key, FrameSnapshot frame, out OcrContent content)
    {
        content = null!;
        string path = GetDiskCachePath(directory, key);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            OcrCacheFile? entry = JsonSerializer.Deserialize<OcrCacheFile>(bytes, JsonDefaults.Compact);
            if (entry is null ||
                entry.Version != OcrCacheFormatVersion ||
                !string.Equals(entry.Key, key, StringComparison.Ordinal) ||
                entry.Text is null ||
                entry.Lines is null ||
                entry.Words is null ||
                entry.Processing is null ||
                entry.Region is null ||
                entry.FullWidth != frame.FullWidth ||
                entry.FullHeight != frame.FullHeight ||
                entry.Region.X != frame.X ||
                entry.Region.Y != frame.Y ||
                entry.Region.Width != frame.Width ||
                entry.Region.Height != frame.Height)
            {
                return false;
            }

            content = new OcrContent
            {
                Text = entry.Text,
                Lines = entry.Lines,
                Words = entry.Words,
                CharCount = entry.CharCount,
                Region = entry.Region,
                FullWidth = entry.FullWidth,
                FullHeight = entry.FullHeight,
                Language = entry.Language ?? string.Empty,
                Processing = entry.Processing,
            };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                       NotSupportedException or ArgumentException)
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // best effort
            }

            return false;
        }
    }

    private static void TryWriteDiskCache(string directory, string key, OcrContent content, int maxFiles)
    {
        string path = GetDiskCachePath(directory, key);
        string tempPath = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entry = new OcrCacheFile
            {
                Version = OcrCacheFormatVersion,
                Key = key,
                CreatedAt = DateTime.UtcNow.ToString("o"),
                Text = content.Text,
                Lines = content.Lines.ToList(),
                Words = content.Words.ToList(),
                CharCount = content.CharCount,
                Region = content.Region,
                FullWidth = content.FullWidth,
                FullHeight = content.FullHeight,
                Language = content.Language,
                Processing = content.Processing,
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entry, JsonDefaults.Compact);
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);

            bool limitChanged;
            lock (CacheLock)
            {
                limitChanged = _ocrPruneMaxFiles != maxFiles;
                if (limitChanged)
                {
                    _ocrPruneMaxFiles = maxFiles;
                }
            }

            int pruneInterval = Math.Clamp(maxFiles / 4, 1, OcrDiskCachePruneInterval);
            if (limitChanged || Interlocked.Increment(ref _ocrWritesSincePrune) >= pruneInterval)
            {
                Interlocked.Exchange(ref _ocrWritesSincePrune, 0);
                if (Interlocked.CompareExchange(ref _ocrPruneRunning, 1, 0) == 0)
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            PruneDiskCache(directory, maxFiles);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _ocrPruneRunning, 0);
                        }
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                       NotSupportedException or System.Security.SecurityException)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // best effort
            }
        }
    }

    private static void PruneDiskCache(string directory, int maxFiles)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            int fileLimit = NormalizeOcrCacheMaxFiles(maxFiles);
            var files = new List<FileInfo>();
            foreach (DirectoryInfo shard in new DirectoryInfo(directory).EnumerateDirectories())
            {
                if (shard.Name.Length != 2 || !shard.Name.All(Uri.IsHexDigit))
                {
                    continue;
                }

                try
                {
                    files.AddRange(shard.EnumerateFiles("*.json"));
                }
                catch (IOException)
                {
                    // ignore a shard being modified concurrently
                }
            }

            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            int kept = 0;
            foreach (FileInfo file in files)
            {
                if (kept < fileLimit)
                {
                    kept++;
                    continue;
                }

                try
                {
                    file.Delete();
                }
                catch
                {
                    // best effort
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // best effort cache cleanup
        }
    }

    private static OcrResultData BuildResult(string connectionId, FrameSnapshot frame, OcrContent content, bool cacheHit)
    {
        return new OcrResultData
        {
            ConnectionId = connectionId,
            FrameSequence = frame.FrameSequence,
            Fresh = frame.Fresh,
            CapturedAt = frame.CapturedAt.ToString("o"),
            Text = content.Text,
            HasText = content.Text.Length > 0,
            Lines = content.Lines,
            Words = content.Words,
            LineCount = content.Lines.Count,
            WordCount = content.Words.Count,
            CharCount = content.CharCount,
            Region = content.Region,
            FullWidth = content.FullWidth,
            FullHeight = content.FullHeight,
            Language = content.Language,
            Engine = string.IsNullOrWhiteSpace(content.Processing.ModelVersion)
                ? EngineName
                : content.Processing.ModelVersion,
            CoordinateSpace = "remote-screen-pixels",
            Processing = content.Processing,
            CacheHit = cacheHit,
            Screenshot = frame.Screenshot,
        };
    }

    private static async Task<OcrContent> RecognizeCoreAsync(
        byte[] bgra, int width, int height, int offsetX, int offsetY, int fullWidth, int fullHeight,
        string? requestedLanguage, string resolvedLanguage, AppSettings settings, OcrModelFiles models,
        string backend, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        if (width <= 0 || height <= 0)
        {
            throw new OcrException("OCR 区域尺寸无效。");
        }

        if (bgra.Length < (long)width * height * 4)
        {
            throw new OcrException("OCR 原始画面数据不完整。");
        }

        ct.ThrowIfCancellationRequested();
        using OnnxModelLease detLease = AcquireOcrModel(models.DetModelPath, backend, "det");
        using OnnxModelLease clsLease = AcquireOcrModel(models.ClsModelPath, backend, "cls");
        using OnnxModelLease recLease = AcquireOcrModel(models.RecModelPath, backend, "rec");
        IReadOnlyList<string> characters = ResolveCharacterList(recLease.Session, models.DictionaryPath);

        List<int> xStarts = BuildBalancedTileStarts(width, TileMaxWidth, TileOverlapSourcePixels);
        List<int> yStarts = BuildBalancedTileStarts(height, TileMaxHeight, TileOverlapSourcePixels);
        int tileCount = xStarts.Count * yStarts.Count;
        bool fallbackUsed = false;
        long detMs = 0;
        long recMs = 0;
        var collected = new List<RawLine>();

        foreach (int tileY in yStarts)
        {
            int tileH = Math.Min(TileMaxHeight, height - tileY);
            foreach (int tileX in xStarts)
            {
                ct.ThrowIfCancellationRequested();
                int tileW = Math.Min(TileMaxWidth, width - tileX);
                byte[] tile = CropBgra(bgra, width, tileX, tileY, tileW, tileH);
                long detStart = Stopwatch.GetTimestamp();
                List<DetBox> boxes = DetectLines(detLease, tile, tileW, tileH, ct);
                detMs += ToMs(detStart, Stopwatch.GetTimestamp());
                byte[] recognitionTile = tile;
                if (boxes.Count == 0)
                {
                    byte[] enhanced = EnhanceGrayscale(tile, tileW, tileH);
                    long fallbackDetStart = Stopwatch.GetTimestamp();
                    List<DetBox> fallbackBoxes = DetectLines(detLease, enhanced, tileW, tileH, ct);
                    detMs += ToMs(fallbackDetStart, Stopwatch.GetTimestamp());
                    if (fallbackBoxes.Count > 0)
                    {
                        boxes = fallbackBoxes;
                        recognitionTile = enhanced;
                        fallbackUsed = true;
                    }
                }

                if (boxes.Count == 0)
                {
                    continue;
                }

                boxes = FilterClippedTileBoxes(
                    boxes, tileW, tileH, tileX, tileY, width, height);
                if (boxes.Count == 0)
                {
                    continue;
                }

                long recStart = Stopwatch.GetTimestamp();
                List<RawLine> lines = RecognizeTileLines(
                    recognitionTile, tileW, tileH, boxes, offsetX + tileX, offsetY + tileY,
                    clsLease, recLease, characters, ct);
                recMs += ToMs(recStart, Stopwatch.GetTimestamp());
                collected.AddRange(lines);
            }
        }

        ct.ThrowIfCancellationRequested();
        List<RawLine> rawLines = tileCount == 1
            ? collected
            : DeduplicateLines(collected);
        rawLines = SortRawLines(rawLines);

        (List<OcrLineResult> linesResult, List<OcrWordResult> publicWords) = BuildPublicResults(rawLines);
        string text = string.Join("\n", linesResult.Select(l => l.Text));
        int charCount = text.Count(c => !char.IsWhiteSpace(c));
        long duration = ToMs(started, Stopwatch.GetTimestamp());
        return new OcrContent
        {
            Text = text,
            Lines = linesResult,
            Words = publicWords,
            CharCount = charCount,
            Region = new OcrRegionInfo { X = offsetX, Y = offsetY, Width = width, Height = height },
            FullWidth = fullWidth,
            FullHeight = fullHeight,
            Language = resolvedLanguage,
            Processing = new OcrProcessingInfo
            {
                HighPrecision = true,
                Scale = 1.0,
                TileCount = tileCount,
                FallbackUsed = fallbackUsed,
                Preprocess = "ppocr-db-det+cls+ctc-rec",
                MaxImageDimension = Math.Max(TileMaxWidth, TileMaxHeight),
                DurationMs = duration,
                Backend = detLease.Backend,
                RequestedBackend = detLease.RequestedBackend,
                BackendFallback = detLease.BackendFallback || recLease.BackendFallback || clsLease.BackendFallback,
                ModelVersion = models.Version,
                ModelTier = models.Tier,
                DetModel = Path.GetFileName(models.DetModelPath),
                RecModel = Path.GetFileName(models.RecModelPath),
                ClsModel = Path.GetFileName(models.ClsModelPath),
                DetDurationMs = detMs,
                RecDurationMs = recMs,
                DetectedLineCount = rawLines.Count,
            },
        };
    }

    private static OnnxModelLease AcquireOcrModel(string modelPath, string backend, string task)
    {
        try
        {
            return OnnxInferenceRuntime.Acquire(modelPath, backend, null, "OCR");
        }
        catch (OnnxInferenceException ex)
        {
            throw new OcrException($"OCR {task} 模型加载失败：{ex.Message}");
        }
    }

    private static long ToMs(long start, long end)
    {
        return Math.Max(0, (long)Math.Round(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds));
    }

    private static IReadOnlyList<string> ResolveCharacterList(InferenceSession recSession, string? dictionaryPath)
    {
        var chars = new List<string>();
        string? metadataText = null;
        try
        {
            if (recSession.ModelMetadata?.CustomMetadataMap is { } metadata &&
                metadata.TryGetValue("character", out string? value))
            {
                metadataText = value;
            }
        }
        catch
        {
            // Older/custom models may not embed a character table.
        }

        if (!string.IsNullOrEmpty(metadataText))
        {
            chars.AddRange(SplitDictionaryLines(metadataText));
        }

        int expectedClasses = ResolveRecClassCount(recSession);
        if (chars.Count == 0 && dictionaryPath is not null && File.Exists(dictionaryPath))
        {
            chars.AddRange(SplitDictionaryLines(File.ReadAllText(dictionaryPath, Encoding.UTF8)));
        }

        // PaddleOCR/RapidOCR CTC labels: blank, dictionary characters, trailing space.
        var labels = new List<string>(chars.Count + 2) { "blank" };
        labels.AddRange(chars);
        labels.Add(" ");
        if (expectedClasses > 0 && labels.Count != expectedClasses &&
            dictionaryPath is not null && File.Exists(dictionaryPath))
        {
            var fallback = new List<string>(SplitDictionaryLines(File.ReadAllText(dictionaryPath, Encoding.UTF8)));
            labels.Clear();
            labels.Add("blank");
            labels.AddRange(fallback);
            labels.Add(" ");
        }

        if (expectedClasses > 0 && labels.Count != expectedClasses)
        {
            throw new OcrException(
                $"PP-OCR 识别模型字符表不匹配：模型输出 {expectedClasses} 类，字符表 {labels.Count} 项。" +
                "请确认模型与同档位的字符表文件匹配（ppocrv5_dict.txt / ppocrv6_dict.txt）或使用完整 RapidOCR ONNX 识别模型。");
        }

        return labels;
    }

    private static int ResolveRecClassCount(InferenceSession session)
    {
        try
        {
            string outputName = session.OutputMetadata.Keys.First();
            int[] dims = session.OutputMetadata[outputName].Dimensions.ToArray();
            if (dims.Length >= 3 && dims[^1] > 0)
            {
                return dims[^1];
            }
        }
        catch
        {
            // Ignore; validation happens against actual output shape at decode time.
        }

        return 0;
    }

    private static List<string> SplitDictionaryLines(string text)
    {
        var lines = new List<string>();
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0 && lines.Count == 0 && text.Length == 0)
            {
                continue;
            }

            // Preserve a real space character entry if present; only drop a trailing empty line.
            lines.Add(raw);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static List<int> BuildBalancedTileStarts(int total, int maxSize, int overlap)
    {
        var starts = new List<int>();
        if (total <= maxSize)
        {
            starts.Add(0);
            return starts;
        }

        int maxStep = Math.Max(1, maxSize - overlap);
        int count = (int)Math.Ceiling((total - overlap) / (double)maxStep);
        int tileSize = (int)Math.Ceiling((total + (long)(count - 1) * overlap) / (double)count);
        int step = count <= 1 ? 0 : Math.Max(1, (total - tileSize) / Math.Max(1, count - 1));
        for (int i = 0; i < count; i++)
        {
            int start = i == count - 1 ? Math.Max(0, total - tileSize) : Math.Min(i * step, Math.Max(0, total - tileSize));
            starts.Add(start);
        }

        return starts.Distinct().ToList();
    }

    private static List<DetBox> DetectLines(
        OnnxModelLease lease, byte[] tileBgra, int sourceWidth, int sourceHeight, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        InferenceSession session = lease.Session;
        string inputName = session.InputMetadata.Keys.First();
        if (session.InputMetadata[inputName].Dimensions.Length != 4)
        {
            throw new OcrException("PP-OCR 检测模型输入必须是 4 维 [N,3,H,W]。");
        }

        int minSide = Math.Min(sourceWidth, sourceHeight);
        double ratio = minSide < DetLimitSideLen ? (double)DetLimitSideLen / Math.Max(1, minSide) : 1.0;
        int resizeH = Math.Max(32, (int)Math.Round(sourceHeight * ratio / 32.0) * 32);
        int resizeW = Math.Max(32, (int)Math.Round(sourceWidth * ratio / 32.0) * 32);
        byte[] resized = ResizeBgra(tileBgra, sourceWidth, sourceHeight, resizeW, resizeH, InterpolationMode.Bilinear);
        int plane = resizeW * resizeH;
        float[] input = new float[plane * 3];
        for (int y = 0; y < resizeH; y++)
        {
            int pixelRow = y * resizeW * 4;
            int row = y * resizeW;
            for (int x = 0; x < resizeW; x++)
            {
                int p = pixelRow + x * 4;
                int index = row + x;
                // PaddleOCR / RapidOCR models are trained with OpenCV BGR channel order.
                input[index] = resized[p] / 127.5f - 1f;              // B
                input[plane + index] = resized[p + 1] / 127.5f - 1f;  // G
                input[plane * 2 + index] = resized[p + 2] / 127.5f - 1f;  // R
            }
        }

        float[] probs;
        int outH;
        int outW;
        try
        {
            var tensor = new DenseTensor<float>(input, new[] { 1, 3, resizeH, resizeW });
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs);
            DisposableNamedOnnxValue first = results.First();
            Tensor<float> outputTensor = first.AsTensor<float>();
            int[] dims = outputTensor.Dimensions.ToArray();
            if (dims.Length == 4)
            {
                outH = dims[2];
                outW = dims[3];
            }
            else if (dims.Length == 3)
            {
                outH = dims[1];
                outW = dims[2];
            }
            else
            {
                throw new OcrException($"PP-OCR 检测输出形状无效：[{string.Join(",", dims)}]。");
            }

            if (outH <= 0 || outW <= 0 || outputTensor.Length < (long)outH * outW)
            {
                throw new OcrException($"PP-OCR 检测输出数据长度与形状不匹配：[{string.Join(",", dims)}]。");
            }

            probs = new float[outH * outW];
            if (outputTensor is DenseTensor<float> dense)
            {
                dense.Buffer.Span[..probs.Length].CopyTo(probs);
            }
            else
            {
                int i = 0;
                foreach (float value in outputTensor)
                {
                    if (i >= probs.Length)
                    {
                        break;
                    }

                    probs[i++] = value;
                }
            }
        }
        catch (Exception ex) when (ex is not OcrException and not OperationCanceledException)
        {
            throw new OcrException($"PP-OCR 检测推理失败：{ex.Message}");
        }

        return ExtractDetBoxes(probs, outW, outH, sourceWidth, sourceHeight);
    }

    private static List<DetBox> ExtractDetBoxes(
        float[] probs, int outW, int outH, int sourceWidth, int sourceHeight)
    {
        int total = outW * outH;
        bool[] threshold = new bool[total];
        for (int i = 0; i < total; i++)
        {
            threshold[i] = probs[i] > DetThresh;
        }

        // 2x2 dilation approximates cv2.dilate([[1,1],[1,1]]).
        bool[] mask = new bool[total];
        for (int y = 0; y < outH; y++)
        {
            int row = y * outW;
            for (int x = 0; x < outW; x++)
            {
                int i = row + x;
                if (!threshold[i])
                {
                    continue;
                }

                mask[i] = true;
                if (x + 1 < outW) mask[i + 1] = true;
                if (y + 1 < outH) mask[i + outW] = true;
                if (x + 1 < outW && y + 1 < outH) mask[i + outW + 1] = true;
            }
        }

        var boxes = new List<DetBox>();
        int[] stack = new int[total];
        for (int start = 0; start < total; start++)
        {
            if (!mask[start])
            {
                continue;
            }

            int top = 0;
            stack[top++] = start;
            mask[start] = false;
            int minX = outW, maxX = -1, minY = outH, maxY = -1;
            long pixelCount = 0;
            double probSum = 0;
            while (top > 0)
            {
                int index = stack[--top];
                int x = index % outW;
                int y = index / outW;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                pixelCount++;
                probSum += probs[index];
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= outH)
                    {
                        continue;
                    }

                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            continue;
                        }

                        int nx = x + dx;
                        if (nx < 0 || nx >= outW)
                        {
                            continue;
                        }

                        int next = ny * outW + nx;
                        if (mask[next])
                        {
                            mask[next] = false;
                            stack[top++] = next;
                        }
                    }
                }
            }

            if (pixelCount == 0)
            {
                continue;
            }

            int boxW = maxX - minX + 1;
            int boxH = maxY - minY + 1;
            if (boxW < DetMinSize || boxH < DetMinSize)
            {
                continue;
            }

            double score = probSum / pixelCount;
            if (score < DetBoxThresh)
            {
                continue;
            }

            double area = boxW * boxH;
            double perimeter = 2.0 * (boxW + boxH);
            double distance = area * DetUnclipRatio / Math.Max(1.0, perimeter);
            double expandX = distance;
            double expandY = distance;
            double x0 = Math.Max(0, minX - expandX);
            double y0 = Math.Max(0, minY - expandY);
            double x1 = Math.Min(outW, maxX + 1 + expandX);
            double y1 = Math.Min(outH, maxY + 1 + expandY);
            if (x1 - x0 < DetMinSize + 2 || y1 - y0 < DetMinSize + 2)
            {
                continue;
            }

            double sx = sourceWidth / (double)outW;
            double sy = sourceHeight / (double)outH;
            boxes.Add(new DetBox(
                Math.Clamp(x0 * sx, 0, sourceWidth),
                Math.Clamp(y0 * sy, 0, sourceHeight),
                Math.Clamp(x1 * sx, 0, sourceWidth),
                Math.Clamp(y1 * sy, 0, sourceHeight),
                score));
            if (boxes.Count >= DetMaxCandidates)
            {
                break;
            }
        }

        return boxes;
    }

    private static List<DetBox> FilterClippedTileBoxes(
        List<DetBox> boxes, int tileW, int tileH, int tileLocalX, int tileLocalY,
        int regionWidth, int regionHeight)
    {
        const double edgeMargin = 8.0;
        var result = new List<DetBox>(boxes.Count);
        foreach (DetBox box in boxes)
        {
            bool touchesInteriorEdge =
                (tileLocalX > 0 && box.X0 <= edgeMargin) ||
                (tileLocalX + tileW < regionWidth && box.X1 >= tileW - edgeMargin) ||
                (tileLocalY > 0 && box.Y0 <= edgeMargin) ||
                (tileLocalY + tileH < regionHeight && box.Y1 >= tileH - edgeMargin);
            if (touchesInteriorEdge)
            {
                double w = box.X1 - box.X0;
                double h = box.Y1 - box.Y0;
                bool spansWholeTile = w >= tileW * 0.92 || h >= tileH * 0.92;
                if (!spansWholeTile)
                {
                    continue;
                }
            }

            result.Add(box);
        }

        return result;
    }

    private static List<RawLine> RecognizeTileLines(
        byte[] tileBgra, int tileW, int tileH, List<DetBox> boxes, int tileGlobalX, int tileGlobalY,
        OnnxModelLease clsLease, OnnxModelLease recLease, IReadOnlyList<string> characters,
        CancellationToken ct)
    {
        var crops = new List<CropItem>(boxes.Count);
        foreach (DetBox box in boxes)
        {
            ct.ThrowIfCancellationRequested();
            int x0 = Math.Clamp((int)Math.Floor(box.X0), 0, Math.Max(0, tileW - 1));
            int y0 = Math.Clamp((int)Math.Floor(box.Y0), 0, Math.Max(0, tileH - 1));
            int x1 = Math.Clamp((int)Math.Ceiling(box.X1), Math.Min(tileW, x0 + 1), tileW);
            int y1 = Math.Clamp((int)Math.Ceiling(box.Y1), Math.Min(tileH, y0 + 1), tileH);
            int w = x1 - x0;
            int h = y1 - y0;
            if (w < 4 || h < 4)
            {
                continue;
            }

            byte[] crop = CropBgra(tileBgra, tileW, x0, y0, w, h);
            crops.Add(new CropItem(crop, w, h, x0 + tileGlobalX, y0 + tileGlobalY, x1 + tileGlobalX, y1 + tileGlobalY));
        }

        if (crops.Count == 0)
        {
            return new List<RawLine>();
        }

        bool[] rotateHints = ClassifyCrops180Hints(clsLease, crops, ct);
        List<(string Text, float Score)> recognized = RecognizeCrops(recLease, crops, characters, ct);

        // The lightweight 0/180 classifier can be confused by colored badges or unusual
        // backgrounds. Never blindly flip based on it: re-run uncertain / empty lines in the
        // rotated orientation and keep whichever orientation the recognizer scores higher.
        var retryIndexes = new List<int>();
        for (int i = 0; i < crops.Count; i++)
        {
            bool empty = string.IsNullOrWhiteSpace(recognized[i].Text);
            if (empty || recognized[i].Score < 0.75f || (rotateHints[i] && recognized[i].Score < 0.90f))
            {
                retryIndexes.Add(i);
            }
        }

        if (retryIndexes.Count > 0)
        {
            List<CropItem> rotated = retryIndexes.Select(i => crops[i].RotatedCopy180()).ToList();
            List<(string Text, float Score)> rotatedResults = RecognizeCrops(recLease, rotated, characters, ct);
            for (int j = 0; j < retryIndexes.Count; j++)
            {
                int index = retryIndexes[j];
                bool rotatedHasText = !string.IsNullOrWhiteSpace(rotatedResults[j].Text);
                if (rotatedHasText &&
                    (string.IsNullOrWhiteSpace(recognized[index].Text) ||
                     rotatedResults[j].Score > recognized[index].Score))
                {
                    recognized[index] = rotatedResults[j];
                }
            }
        }

        var lines = new List<RawLine>(crops.Count);
        for (int i = 0; i < crops.Count; i++)
        {
            string text = NormalizeRecognizedLineText(recognized[i].Text);
            if (text.Length == 0 || recognized[i].Score < RecTextScore)
            {
                continue;
            }

            CropItem crop = crops[i];
            double left = Math.Clamp(crop.GlobalX0, 0, int.MaxValue);
            double top = Math.Clamp(crop.GlobalY0, 0, int.MaxValue);
            double right = Math.Clamp(crop.GlobalX1, left + 1, int.MaxValue);
            double bottom = Math.Clamp(crop.GlobalY1, top + 1, int.MaxValue);
            List<RawWord> words = BuildWordsFromLineText(text, left, top, right, bottom);
            if (words.Count == 0)
            {
                continue;
            }

            lines.Add(new RawLine(words, text, left, top, right, bottom, recognized[i].Score));
        }

        return lines;
    }

    private static bool[] ClassifyCrops180Hints(OnnxModelLease lease, List<CropItem> crops, CancellationToken ct)
    {
        var hints = new bool[crops.Count];
        InferenceSession session = lease.Session;
        string inputName = session.InputMetadata.Keys.First();
        for (int start = 0; start < crops.Count; start += ClsBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(ClsBatchSize, crops.Count - start);
            int plane = ClsImageHeight * ClsImageWidth;
            float[] input = new float[count * 3 * plane];
            for (int n = 0; n < count; n++)
            {
                CropItem crop = crops[start + n];
                int resizedW = Math.Min(ClsImageWidth, Math.Max(1, (int)Math.Ceiling(ClsImageHeight * (double)crop.Width / crop.Height)));
                byte[] resized = ResizeBgra(crop.Bgra, crop.Width, crop.Height, resizedW, ClsImageHeight, InterpolationMode.Bilinear);
                FillNormalizedRgb(input, n * 3 * plane, ClsImageWidth, ClsImageHeight, resized, resizedW, ClsImageHeight);
            }

            float[] probs;
            int outputCount;
            try
            {
                var tensor = new DenseTensor<float>(input, new[] { count, 3, ClsImageHeight, ClsImageWidth });
                var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs);
                Tensor<float> outputTensor = results.First().AsTensor<float>();
                int[] dims = outputTensor.Dimensions.ToArray();
                if (dims.Length < 2 || dims[^1] < 2)
                {
                    throw new OcrException($"PP-OCR 方向分类模型输出形状无效：[{string.Join(",", dims)}]。");
                }

                outputCount = count;
                probs = new float[outputCount * 2];
                if (outputTensor is DenseTensor<float> dense)
                {
                    dense.Buffer.Span[..probs.Length].CopyTo(probs);
                }
                else
                {
                    int i = 0;
                    foreach (float value in outputTensor)
                    {
                        if (i >= probs.Length)
                        {
                            break;
                        }

                        probs[i++] = value;
                    }
                }
            }
            catch (Exception ex) when (ex is not OcrException and not OperationCanceledException)
            {
                throw new OcrException($"PP-OCR 方向分类推理失败：{ex.Message}");
            }

            for (int n = 0; n < count; n++)
            {
                float prob0 = probs[n * 2];
                float prob1 = probs[n * 2 + 1];
                hints[start + n] = prob1 > prob0 && prob1 > ClsThresh;
            }
        }

        return hints;
    }

    private static List<(string Text, float Score)> RecognizeCrops(
        OnnxModelLease lease, List<CropItem> crops, IReadOnlyList<string> characters, CancellationToken ct)
    {
        InferenceSession session = lease.Session;
        string inputName = session.InputMetadata.Keys.First();
        int classCount = characters.Count;
        var results = new List<(string Text, float Score)>(crops.Count);
        for (int start = 0; start < crops.Count; start += RecBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(RecBatchSize, crops.Count - start);
            double maxRatio = RecMinWidth / (double)RecImageHeight;
            for (int n = 0; n < count; n++)
            {
                CropItem crop = crops[start + n];
                maxRatio = Math.Max(maxRatio, crop.Width / (double)Math.Max(1, crop.Height));
            }

            int batchWidth = Math.Min(RecMaxWidth, Math.Max(RecMinWidth, (int)Math.Ceiling(RecImageHeight * maxRatio)));
            int plane = RecImageHeight * batchWidth;
            float[] input = new float[count * 3 * plane];
            for (int n = 0; n < count; n++)
            {
                CropItem crop = crops[start + n];
                int resizedW = Math.Min(batchWidth, Math.Max(1, (int)Math.Ceiling(RecImageHeight * (double)crop.Width / crop.Height)));
                byte[] resized = ResizeBgra(crop.Bgra, crop.Width, crop.Height, resizedW, RecImageHeight, InterpolationMode.Bilinear);
                FillNormalizedRgb(input, n * 3 * plane, batchWidth, RecImageHeight, resized, resizedW, RecImageHeight);
            }

            float[] outputData;
            int timeSteps;
            int outputClasses;
            try
            {
                var tensor = new DenseTensor<float>(input, new[] { count, 3, RecImageHeight, batchWidth });
                var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) };
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> runResults = session.Run(inputs);
                Tensor<float> outputTensor = runResults.First().AsTensor<float>();
                int[] dims = outputTensor.Dimensions.ToArray();
                if (dims.Length != 3 || dims[0] != count)
                {
                    throw new OcrException($"PP-OCR 识别输出形状无效：[{string.Join(",", dims)}]。");
                }

                timeSteps = dims[1];
                outputClasses = dims[2];
                if (outputClasses < classCount)
                {
                    throw new OcrException(
                        $"PP-OCR 识别输出类别数 {outputClasses} 小于字符表 {classCount}。");
                }

                outputData = new float[count * timeSteps * outputClasses];
                if (outputTensor is DenseTensor<float> dense)
                {
                    dense.Buffer.Span[..outputData.Length].CopyTo(outputData);
                }
                else
                {
                    int i = 0;
                    foreach (float value in outputTensor)
                    {
                        if (i >= outputData.Length)
                        {
                            break;
                        }

                        outputData[i++] = value;
                    }
                }
            }
            catch (Exception ex) when (ex is not OcrException and not OperationCanceledException)
            {
                throw new OcrException($"PP-OCR 识别推理失败：{ex.Message}");
            }

            for (int n = 0; n < count; n++)
            {
                var builder = new StringBuilder();
                int previous = 0;
                float confidenceSum = 0;
                int charCount = 0;
                int rowOffset = n * timeSteps * outputClasses;
                for (int t = 0; t < timeSteps; t++)
                {
                    int offset = rowOffset + t * outputClasses;
                    int bestIndex = 0;
                    float bestProb = outputData[offset];
                    for (int c = 1; c < outputClasses; c++)
                    {
                        float value = outputData[offset + c];
                        if (value > bestProb)
                        {
                            bestProb = value;
                            bestIndex = c;
                        }
                    }

                    if (bestIndex != 0 && bestIndex != previous)
                    {
                        if (bestIndex < classCount)
                        {
                            builder.Append(characters[bestIndex]);
                            confidenceSum += bestProb;
                            charCount++;
                        }
                    }

                    previous = bestIndex;
                }

                float score = charCount > 0 ? confidenceSum / charCount : 0f;
                results.Add((builder.ToString(), score));
            }
        }

        return results;
    }

    private static void FillNormalizedRgb(
        float[] destination, int offset, int targetWidth, int targetHeight,
        byte[] resizedBgra, int resizedWidth, int resizedHeight)
    {
        int plane = targetWidth * targetHeight;
        int rBase = offset;
        int gBase = offset + plane;
        int bBase = offset + plane * 2;
        for (int y = 0; y < resizedHeight; y++)
        {
            int pixelRow = y * resizedWidth * 4;
            int row = y * targetWidth;
            for (int x = 0; x < resizedWidth; x++)
            {
                int p = pixelRow + x * 4;
                int index = row + x;
                // PP-OCR models expect BGR channel order (matching OpenCV/PaddleOCR).
                destination[bBase + index] = resizedBgra[p] / 127.5f - 1f;
                destination[gBase + index] = resizedBgra[p + 1] / 127.5f - 1f;
                destination[rBase + index] = resizedBgra[p + 2] / 127.5f - 1f;
            }
        }
    }

    private static List<RawWord> BuildWordsFromLineText(
        string text, double left, double top, double right, double bottom)
    {
        var tokens = new List<(int Start, int End, string Text)>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            int start = i;
            if (IsCjk(c))
            {
                i++;
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && !IsCjk(text[i]))
                {
                    i++;
                }
            }

            tokens.Add((start, i, text[start..i]));
        }

        if (tokens.Count == 0)
        {
            return new List<RawWord>();
        }

        double totalWeight = 0;
        double[] weights = new double[text.Length];
        for (int j = 0; j < text.Length; j++)
        {
            double weight = CharacterWeight(text[j]);
            weights[j] = weight;
            totalWeight += weight;
        }

        if (totalWeight <= 0)
        {
            totalWeight = 1;
        }

        double boxWidth = Math.Max(1, right - left);
        double boxHeight = Math.Max(1, bottom - top);
        var words = new List<RawWord>(tokens.Count);
        double cumulative = 0;
        int cursor = 0;
        foreach ((int tokenStart, int tokenEnd, string tokenText) in tokens)
        {
            while (cursor < tokenStart)
            {
                cumulative += weights[cursor++];
            }

            double startWeight = cumulative;
            while (cursor < tokenEnd)
            {
                cumulative += weights[cursor++];
            }

            double x0 = left + boxWidth * (startWeight / totalWeight);
            double x1 = left + boxWidth * (cumulative / totalWeight);
            double width = Math.Max(1.0, x1 - x0);
            words.Add(new RawWord(tokenText, x0, top, width, boxHeight));
        }

        return words;
    }

    private static double CharacterWeight(char c)
    {
        if (char.IsWhiteSpace(c))
        {
            return 0.35;
        }

        if (IsCjk(c))
        {
            return 1.0;
        }

        if (c is 'i' or 'l' or 'I' or '1' or '!' or '.' or ',' or ':' or ';' or '\'' or '|')
        {
            return 0.32;
        }

        if (c is 'm' or 'w' or 'M' or 'W' or '@')
        {
            return 0.85;
        }

        if (c is >= 'A' and <= 'Z')
        {
            return 0.66;
        }

        return 0.56;
    }

    private static byte[] CropBgra(byte[] source, int sourceWidth, int x, int y, int width, int height)
    {
        int rowBytes = width * 4;
        byte[] tile = new byte[rowBytes * height];
        int sourceStride = sourceWidth * 4;
        for (int row = 0; row < height; row++)
        {
            Buffer.BlockCopy(source, ((y + row) * sourceStride) + x * 4, tile, row * rowBytes, rowBytes);
        }

        return tile;
    }

    private static byte[] ResizeBgra(
        byte[] bgra, int width, int height, int outWidth, int outHeight, InterpolationMode mode)
    {
        if (width == outWidth && height == outHeight)
        {
            return (byte[])bgra.Clone();
        }

        using var source = CreateBitmap(bgra, width, height);
        using var target = new Bitmap(outWidth, outHeight, PixelFormat.Format32bppRgb);
        using (Graphics graphics = Graphics.FromImage(target))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = mode;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.DrawImage(source, new Rectangle(0, 0, outWidth, outHeight),
                new Rectangle(0, 0, width, height), GraphicsUnit.Pixel);
        }

        return ReadBitmap(target);
    }

    private static Bitmap CreateBitmap(byte[] bgra, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = width * 4;
            if (data.Stride == rowBytes)
            {
                Marshal.Copy(bgra, 0, data.Scan0, rowBytes * height);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    Marshal.Copy(bgra, row * rowBytes, IntPtr.Add(data.Scan0, row * data.Stride), rowBytes);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bitmap;
    }

    private static byte[] ReadBitmap(Bitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        int rowBytes = width * 4;
        byte[] bytes = new byte[rowBytes * height];
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            if (data.Stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), bytes, row * rowBytes, rowBytes);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bytes;
    }

    private static byte[] EnhanceGrayscale(byte[] bgra, int width, int height)
    {
        int pixelCount = width * height;
        byte[] luminance = new byte[pixelCount];
        int[] histogram = new int[256];
        long sum = 0;
        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            int b = bgra[p];
            int g = bgra[p + 1];
            int r = bgra[p + 2];
            int l = (r * 299 + g * 587 + b * 114) / 1000;
            luminance[i] = (byte)l;
            histogram[l]++;
            sum += l;
        }

        long lowCount = pixelCount * 5 / 1000;
        long highCount = pixelCount - lowCount;
        int low = 0, high = 255;
        bool foundLow = false;
        long cumulative = 0;
        for (int value = 0; value < 256; value++)
        {
            cumulative += histogram[value];
            if (!foundLow && cumulative >= Math.Max(1, lowCount))
            {
                low = value;
                foundLow = true;
            }

            if (cumulative >= Math.Max(1, highCount))
            {
                high = value;
                break;
            }
        }

        if (high - low < 24)
        {
            low = 0;
            high = 255;
        }

        bool invert = (sum / pixelCount) < 118;
        double factor = 255.0 / Math.Max(1, high - low);
        byte[] output = new byte[bgra.Length];
        for (int i = 0, p = 0; i < pixelCount; i++, p += 4)
        {
            int value = (int)Math.Round((luminance[i] - low) * factor);
            value = Math.Clamp(value, 0, 255);
            if (invert)
            {
                value = 255 - value;
            }

            output[p] = (byte)value;
            output[p + 1] = (byte)value;
            output[p + 2] = (byte)value;
            output[p + 3] = 255;
        }

        return output;
    }

    private static List<RawLine> DeduplicateLines(List<RawLine> lines)
    {
        var result = new List<RawLine>();
        foreach (RawLine line in lines
                     .OrderByDescending(l => l.Text.Length)
                     .ThenByDescending(l => l.Score)
                     .ThenBy(l => l.Top)
                     .ThenBy(l => l.Left))
        {
            bool duplicate = false;
            foreach (RawLine other in result)
            {
                double ix = Math.Min(line.Right, other.Right) - Math.Max(line.Left, other.Left);
                double iy = Math.Min(line.Bottom, other.Bottom) - Math.Max(line.Top, other.Top);
                if (ix <= 0 || iy <= 0)
                {
                    continue;
                }

                double intersection = ix * iy;
                double lineArea = Math.Max(1, line.Width * line.Height);
                double otherArea = Math.Max(1, other.Width * other.Height);
                double minArea = Math.Min(lineArea, otherArea);
                double maxArea = Math.Max(lineArea, otherArea);
                if (intersection / minArea >= 0.45 || intersection / maxArea >= 0.65)
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                result.Add(line);
            }
        }

        return result;
    }

    private static List<RawLine> SortRawLines(List<RawLine> lines)
    {
        var groups = new List<List<RawLine>>();
        foreach (RawLine line in lines.OrderBy(l => l.CenterY).ThenBy(l => l.Left))
        {
            List<RawLine>? best = null;
            double bestScore = double.MaxValue;
            foreach (List<RawLine> group in groups)
            {
                double groupTop = group.Min(l => l.Top);
                double groupBottom = group.Max(l => l.Bottom);
                double groupHeight = Math.Max(1, groupBottom - groupTop);
                double groupCenter = (groupTop + groupBottom) / 2;
                double overlap = Math.Min(line.Bottom, groupBottom) - Math.Max(line.Top, groupTop);
                double overlapRatio = overlap / Math.Max(1, Math.Min(line.Height, groupHeight));
                double centerDiff = Math.Abs(line.CenterY - groupCenter);
                bool sameLine = overlapRatio >= 0.5 ||
                    centerDiff <= 0.55 * Math.Max(line.Height, groupHeight);
                if (sameLine && centerDiff < bestScore)
                {
                    bestScore = centerDiff;
                    best = group;
                }
            }

            if (best is null)
            {
                groups.Add(new List<RawLine> { line });
            }
            else
            {
                best.Add(line);
            }
        }

        var sorted = new List<RawLine>(lines.Count);
        foreach (List<RawLine> group in groups
                     .OrderBy(g => g.Min(l => l.CenterY))
                     .ThenBy(g => g.Min(l => l.Left)))
        {
            sorted.AddRange(group.OrderBy(l => l.Left).ThenBy(l => l.Top));
        }

        return sorted;
    }

    private static (List<OcrLineResult> Lines, List<OcrWordResult> Words) BuildPublicResults(List<RawLine> rawLines)
    {
        var lines = new List<OcrLineResult>();
        var allWords = new List<OcrWordResult>();
        foreach (RawLine rawLine in rawLines)
        {
            var words = new List<OcrWordResult>();
            foreach (RawWord rawWord in rawLine.Words.OrderBy(w => w.Left))
            {
                int x = (int)Math.Floor(rawWord.Left);
                int y = (int)Math.Floor(rawWord.Top);
                int right = (int)Math.Ceiling(rawWord.Right);
                int bottom = (int)Math.Ceiling(rawWord.Bottom);
                int width = Math.Max(1, right - x);
                int height = Math.Max(1, bottom - y);
                words.Add(new OcrWordResult
                {
                    Text = rawWord.Text,
                    X = x,
                    Y = y,
                    Width = width,
                    Height = height,
                    Right = x + width,
                    Bottom = y + height,
                    CenterX = x + width / 2,
                    CenterY = y + height / 2,
                });
            }

            if (words.Count == 0)
            {
                continue;
            }

            int lx = words.Min(w => w.X);
            int ly = words.Min(w => w.Y);
            int lr = words.Max(w => w.Right);
            int lb = words.Max(w => w.Bottom);
            int lw = Math.Max(1, lr - lx);
            int lh = Math.Max(1, lb - ly);
            string lineText = NormalizeRecognizedLineText(
                string.IsNullOrWhiteSpace(rawLine.Text) ? JoinWords(rawLine.Words) : rawLine.Text);
            lines.Add(new OcrLineResult
            {
                Text = lineText,
                X = lx,
                Y = ly,
                Width = lw,
                Height = lh,
                Right = lx + lw,
                Bottom = ly + lh,
                CenterX = lx + lw / 2,
                CenterY = ly + lh / 2,
                Words = words,
            });
            allWords.AddRange(words);
        }

        allWords.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return (lines, allWords);
    }

    private static string NormalizeRecognizedLineText(string text)
    {
        string normalized = string.Join(' ', text
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length <= 1)
        {
            return normalized;
        }

        var builder = new StringBuilder(normalized.Length);
        for (int i = 0; i < normalized.Length; i++)
        {
            char current = normalized[i];
            if (current == ' ' && i > 0 && i + 1 < normalized.Length)
            {
                char previous = normalized[i - 1];
                char next = normalized[i + 1];
                bool previousCjk = IsCjk(previous);
                bool nextCjk = IsCjk(next);
                if (previousCjk && nextCjk)
                {
                    continue;
                }

                // Keep a space between Latin text and CJK, but remove extra spaces before Chinese punctuation.
                if (previousCjk && IsCjkPunctuation(next))
                {
                    continue;
                }
            }

            builder.Append(current);
        }

        return builder.ToString();
    }

    private static bool IsCjk(char c)
    {
        return c is >= '\u3400' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\u3040' and <= '\u30FF'
            or >= '\uAC00' and <= '\uD7AF';
    }

    private static bool IsCjkPunctuation(char c)
    {
        return c is >= '\u3000' and <= '\u303F'
            or >= '\uFF00' and <= '\uFFEF';
    }

    private static string JoinWords(IReadOnlyList<RawWord> rawWords)
    {
        var builder = new StringBuilder();
        RawWord? previous = null;
        foreach (RawWord word in rawWords.OrderBy(w => w.Left))
        {
            string text = word.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (previous is not null)
            {
                double gap = word.Left - previous.Right;
                double threshold = Math.Max(2.0, 0.22 * Math.Min(previous.Height, word.Height));
                bool previousAscii = IsAsciiWordChar(previous.Text[^1]);
                bool currentAscii = IsAsciiWordChar(text[0]);
                if (gap > threshold && (previousAscii || currentAscii))
                {
                    builder.Append(' ');
                }
                else if (gap > Math.Max(previous.Height, word.Height) * 0.9)
                {
                    builder.Append(' ');
                }
            }

            builder.Append(text);
            previous = word;
        }

        return builder.ToString();
    }

    private static bool IsAsciiWordChar(char c)
    {
        return c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
    }

    private sealed class OcrContent
    {
        public required string Text { get; init; }
        public required IReadOnlyList<OcrLineResult> Lines { get; init; }
        public required IReadOnlyList<OcrWordResult> Words { get; init; }
        public required int CharCount { get; init; }
        public required OcrRegionInfo Region { get; init; }
        public required int FullWidth { get; init; }
        public required int FullHeight { get; init; }
        public required string Language { get; init; }
        public required OcrProcessingInfo Processing { get; init; }
    }

    private sealed class OcrCacheFile
    {
        public int Version { get; set; }
        public string Key { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public List<OcrLineResult>? Lines { get; set; }
        public List<OcrWordResult>? Words { get; set; }
        public int CharCount { get; set; }
        public OcrRegionInfo? Region { get; set; }
        public int FullWidth { get; set; }
        public int FullHeight { get; set; }
        public string Language { get; set; } = string.Empty;
        public OcrProcessingInfo? Processing { get; set; }
    }

    private sealed record OcrProfileSpec(string Tier, string Version, string DetName, string RecName, string DictName);

    private sealed record DetBox(double X0, double Y0, double X1, double Y1, double Score);

    private sealed class CropItem
    {
        public CropItem(byte[] bgra, int width, int height, int globalX0, int globalY0, int globalX1, int globalY1)
        {
            Bgra = bgra;
            Width = width;
            Height = height;
            GlobalX0 = globalX0;
            GlobalY0 = globalY0;
            GlobalX1 = globalX1;
            GlobalY1 = globalY1;
        }

        public byte[] Bgra { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int GlobalX0 { get; }
        public int GlobalY0 { get; }
        public int GlobalX1 { get; }
        public int GlobalY1 { get; }

        public CropItem RotatedCopy180()
        {
            int rowBytes = Width * 4;
            byte[] rotated = new byte[Bgra.Length];
            for (int y = 0; y < Height; y++)
            {
                int sourceRow = (Height - 1 - y) * rowBytes;
                int targetRow = y * rowBytes;
                for (int x = 0; x < Width; x++)
                {
                    int src = sourceRow + (Width - 1 - x) * 4;
                    int dst = targetRow + x * 4;
                    rotated[dst] = Bgra[src];
                    rotated[dst + 1] = Bgra[src + 1];
                    rotated[dst + 2] = Bgra[src + 2];
                    rotated[dst + 3] = Bgra[src + 3];
                }
            }

            return new CropItem(rotated, Width, Height, GlobalX0, GlobalY0, GlobalX1, GlobalY1);
        }
    }

    private sealed record RawWord(string Text, double Left, double Top, double Width, double Height)
    {
        public double Right => Left + Width;
        public double Bottom => Top + Height;
        public double CenterX => Left + Width / 2;
        public double CenterY => Top + Height / 2;
    }

    private sealed class RawLine
    {
        public RawLine(
            List<RawWord> words, string text, double left, double top, double right, double bottom, double score)
        {
            Words = words;
            Text = text;
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
            Score = score;
        }

        public List<RawWord> Words { get; }
        public string Text { get; }
        public double Left { get; }
        public double Top { get; }
        public double Right { get; }
        public double Bottom { get; }
        public double Score { get; }
        public double Width => Math.Max(1, Right - Left);
        public double Height => Math.Max(1, Bottom - Top);
        public double CenterY => (Top + Bottom) / 2;
    }
}
