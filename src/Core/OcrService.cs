using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LingoControl.App;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

namespace LingoControl.Core;

/// <summary>An actionable OCR error (missing language pack, Windows OCR failure, invalid query …).</summary>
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
/// Local high-precision OCR backed by Windows.Media.Ocr.  It works directly on the Lingo
/// framebuffer (never on a window screenshot), upscales 2× with high-quality bicubic sampling,
/// tiles very large desktops with overlap and de-duplicates words across tile seams.  If the
/// colour pass finds no text it retries with grayscale/contrast/auto-invert preprocessing.
/// </summary>
public static class OcrService
{
    private const double HighPrecisionScale = 2.0;
    // Huge desktop screenshots (4K/5K/8K) already have large glyphs; using 2x there
    // multiplies memory/time by four without improving recognition. Scale adaptively so
    // ordinary desktops keep 2x high precision while 4K+ stay within a sane memory budget.
    private const long AdaptiveScalePixelThreshold = 8_000_000;
    private const long HugeScalePixelThreshold = 20_000_000;
    private const double LargeScreenScale = 1.25;
    // Windows OCR accepts up to OcrEngine.MaxImageDimension (10000 on current Windows 11), but
    // very large upscaled bitmaps (e.g. 8000x5760 for a 5K desktop) can exhaust the committed
    // memory budget on machines with other applications open. Cap each prepared tile at about
    // 16 megapixels (64 MB BGRA): 1080p/1440p stay single tiles, thin strips keep wide tiles,
    // and 4K/5K screens use a small number of overlapping tiles with bounded memory.
    private const int MaxTileSourceDimension = 4000;
    private const long MaxPreparedTilePixels = 16_000_000;
    private const int TileOverlapSourcePixels = 240;
    private const int MaxCacheEntries = 64;
    private const int OcrCacheFormatVersion = 3;
    private const int OcrDiskCachePruneInterval = 64;

    public const int DefaultOcrCacheMaxFiles = 1000;
    public const int MinOcrCacheMaxFiles = 1;
    public const int MaxOcrCacheMaxFiles = 1_000_000;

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

    /// <summary>OCR cache subdirectory under the configured element cache directory.</summary>
    public static string GetOcrCacheDirectory(AppSettings settings)
    {
        return Path.Combine(ElementDetectionService.ResolveElementCacheDirectory(settings), "ocr");
    }

    public static IReadOnlyList<string> GetAvailableLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Returns the installed language tag matching the requested tag, or null for auto/missing.</summary>
    public static string? ResolveAvailableLanguage(string? requestedLanguage)
    {
        if (string.IsNullOrWhiteSpace(requestedLanguage) ||
            string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        IReadOnlyList<string> available = GetAvailableLanguages();
        string requested = requestedLanguage.Trim().Replace('_', '-');
        return available.FirstOrDefault(tag => string.Equals(tag, requested, StringComparison.OrdinalIgnoreCase))
            ?? available.FirstOrDefault(tag => tag.StartsWith(requested + "-", StringComparison.OrdinalIgnoreCase))
            ?? available.FirstOrDefault(tag =>
                tag.StartsWith(requested.Split('-')[0] + "-", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when auto/empty or the language (or a regional prefix match) is installed.</summary>
    public static bool IsLanguageAvailable(string? requestedLanguage)
    {
        if (string.IsNullOrWhiteSpace(requestedLanguage) ||
            string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ResolveAvailableLanguage(requestedLanguage) is not null;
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
        string langKey = NormalizeLanguageKey(requestedLanguage);
        string cacheKey = string.Join(
            "|", cacheScope, frame.FrameSequence, frame.FullWidth, frame.FullHeight,
            frame.X, frame.Y, frame.Width, frame.Height, langKey);
        (OcrContent content, bool cacheHit) = await GetOrRecognizeAsync(
            cacheKey, frame, requestedLanguage, langKey, settings, ct).ConfigureAwait(false);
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
        string langKey = NormalizeLanguageKey(language);
        (OcrContent content, bool cacheHit) = await GetOrRecognizeAsync(
            memoryKey: null, frame, language, langKey, settings, ct).ConfigureAwait(false);
        return BuildResult(string.Empty, frame, content, cacheHit);
    }

    private static string NormalizeLanguageKey(string? requestedLanguage)
    {
        return string.IsNullOrWhiteSpace(requestedLanguage) ||
               string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? "auto"
            : requestedLanguage.Trim().Replace('_', '-').ToLowerInvariant();
    }

    private static async Task<(OcrContent Content, bool CacheHit)> GetOrRecognizeAsync(
        string? memoryKey, FrameSnapshot frame, string? requestedLanguage, string langKey,
        AppSettings? settings, CancellationToken ct)
    {
        bool cacheEnabled = settings is null || settings.OcrCacheEnabled;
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
                    "|", "ocr-v" + OcrCacheFormatVersion, "content", pixelHash, geometry, langKey));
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
            requestedLanguage, ct).ConfigureAwait(false);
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
            Engine = "Windows.Media.Ocr",
            CoordinateSpace = "remote-screen-pixels",
            Processing = content.Processing,
            CacheHit = cacheHit,
            Screenshot = frame.Screenshot,
        };
    }

    private static async Task<OcrContent> RecognizeCoreAsync(
        byte[] bgra, int width, int height, int offsetX, int offsetY, int fullWidth, int fullHeight,
        string? requestedLanguage, CancellationToken ct)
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
        (OcrEngine engine, string languageTag) = CreateEngine(requestedLanguage);
        int maxImageDimension = (int)OcrEngine.MaxImageDimension;
        long pixelCount = (long)width * height;
        double scale = pixelCount > HugeScalePixelThreshold
            ? 1.0
            : pixelCount > AdaptiveScalePixelThreshold
                ? LargeScreenScale
                : HighPrecisionScale;
        string scaleLabel = Math.Abs(scale - HighPrecisionScale) < 0.001
            ? "2x"
            : scale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";
        int maxTileSource = Math.Min(
            MaxTileSourceDimension,
            Math.Max(64, (int)Math.Floor(maxImageDimension / scale)));
        int tileHeight = Math.Min(height, maxTileSource);
        long sourcePixelBudget = Math.Max(
            64L * 64L,
            (long)Math.Floor(MaxPreparedTilePixels / (scale * scale)));
        int maxWidthByArea = Math.Max(64, (int)(sourcePixelBudget / Math.Max(1, tileHeight)));
        int tileWidth = Math.Min(width, Math.Min(maxTileSource, maxWidthByArea));
        List<int> xStarts = BuildTileStarts(width, tileWidth, TileOverlapSourcePixels);
        List<int> yStarts = BuildTileStarts(height, tileHeight, TileOverlapSourcePixels);
        int tileCount = xStarts.Count * yStarts.Count;
        bool fallbackUsed = false;
        string preprocess = $"bicubic-{scaleLabel}-color";
        var collected = new List<RawWord>();
        List<RawLine>? singleTileLines = null;

        foreach (int tileY in yStarts)
        {
            int tileH = Math.Min(tileHeight, height - tileY);
            foreach (int tileX in xStarts)
            {
                ct.ThrowIfCancellationRequested();
                int tileW = Math.Min(tileWidth, width - tileX);
                byte[] tile = CropBgra(bgra, width, tileX, tileY, tileW, tileH);
                byte[] prepared = ScaleBicubic(tile, tileW, tileH, scale, out int preparedW, out int preparedH);
                TileOcrResult tileResult = await RecognizePreparedAsync(
                    engine, prepared, preparedW, preparedH, scale, offsetX + tileX, offsetY + tileY,
                    tileW, tileH, tileX, tileY, width, height, offsetX, offsetY, ct).ConfigureAwait(false);

                if (tileResult.Words.Count == 0)
                {
                    byte[] enhanced = EnhanceGrayscale(prepared, preparedW, preparedH);
                    TileOcrResult fallbackResult = await RecognizePreparedAsync(
                        engine, enhanced, preparedW, preparedH, scale, offsetX + tileX, offsetY + tileY,
                        tileW, tileH, tileX, tileY, width, height, offsetX, offsetY, ct).ConfigureAwait(false);
                    if (fallbackResult.Words.Count > 0)
                    {
                        tileResult = fallbackResult;
                        fallbackUsed = true;
                        preprocess = $"bicubic-{scaleLabel}-grayscale-contrast-autoinvert";
                    }
                }

                collected.AddRange(tileResult.Words);
                if (tileCount == 1)
                {
                    singleTileLines = tileResult.Lines;
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        List<RawLine> rawLines;
        if (tileCount == 1)
        {
            rawLines = singleTileLines is { Count: > 0 } ? singleTileLines : BuildLinesFromTile(collected);
        }
        else
        {
            List<RawWord> deduped = DeduplicateWords(collected);
            rawLines = GroupWordsIntoLines(deduped);
            collected = deduped;
        }

        (List<OcrLineResult> lines, List<OcrWordResult> publicWords) = BuildPublicResults(rawLines);
        string text = string.Join("\n", lines.Select(l => l.Text));
        int charCount = text.Count(c => !char.IsWhiteSpace(c));
        long duration = Math.Max(0, (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        return new OcrContent
        {
            Text = text,
            Lines = lines,
            Words = publicWords,
            CharCount = charCount,
            Region = new OcrRegionInfo { X = offsetX, Y = offsetY, Width = width, Height = height },
            FullWidth = fullWidth,
            FullHeight = fullHeight,
            Language = languageTag,
            Processing = new OcrProcessingInfo
            {
                HighPrecision = true,
                Scale = scale,
                TileCount = tileCount,
                FallbackUsed = fallbackUsed,
                Preprocess = preprocess,
                MaxImageDimension = maxImageDimension,
                DurationMs = duration,
            },
        };
    }

    private static readonly object EngineCacheLock = new();
    private static readonly Dictionary<string, (OcrEngine Engine, string LanguageTag)> EngineCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static (OcrEngine Engine, string LanguageTag) CreateEngine(string? requestedLanguage)
    {
        string cacheKey = string.IsNullOrWhiteSpace(requestedLanguage) ||
            string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                ? "auto"
                : requestedLanguage.Trim().Replace('_', '-').ToLowerInvariant();
        lock (EngineCacheLock)
        {
            if (EngineCache.TryGetValue(cacheKey, out (OcrEngine Engine, string LanguageTag) cached))
            {
                return cached;
            }

            (OcrEngine Engine, string LanguageTag) created = CreateEngineCore(requestedLanguage);
            EngineCache[cacheKey] = created;
            return created;
        }
    }

    private static (OcrEngine Engine, string LanguageTag) CreateEngineCore(string? requestedLanguage)
    {
        IReadOnlyList<Language> available = OcrEngine.AvailableRecognizerLanguages;
        if (available.Count == 0)
        {
            throw new OcrException(
                "Windows 未安装任何 OCR 语言包，无法识别文字。请在 Windows 设置 > 时间和语言 > 语言和区域 中添加语言并安装“光学字符识别”功能。");
        }

        Language? selected = null;
        if (!string.IsNullOrWhiteSpace(requestedLanguage) &&
            !string.Equals(requestedLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            string requested = requestedLanguage.Trim().Replace('_', '-');
            selected = available.FirstOrDefault(tag => string.Equals(tag.LanguageTag, requested, StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(tag => tag.LanguageTag.StartsWith(requested + "-", StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(tag =>
                    tag.LanguageTag.StartsWith(requested.Split('-')[0] + "-", StringComparison.OrdinalIgnoreCase));
            if (selected is null)
            {
                string installed = string.Join("、", available.Select(l => l.LanguageTag));
                throw new OcrException(
                    $"未安装 OCR 语言 '{requestedLanguage.Trim()}'。当前系统可用 OCR 语言：{installed}。" +
                    "请到 Windows 设置 > 时间和语言 > 语言和区域 添加对应语言并安装“光学字符识别”功能，" +
                    "或省略 language 使用系统默认语言。");
            }
        }

        OcrEngine? engine = selected is not null
            ? OcrEngine.TryCreateFromLanguage(selected)
            : OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            foreach (Language lang in available)
            {
                engine = OcrEngine.TryCreateFromLanguage(lang);
                if (engine is not null)
                {
                    selected = lang;
                    break;
                }
            }
        }

        if (engine is null)
        {
            throw new OcrException("Windows OCR 引擎初始化失败；请确认已安装 OCR 语言包。");
        }

        return (engine, engine.RecognizerLanguage.LanguageTag);
    }

    private static async Task<TileOcrResult> RecognizePreparedAsync(
        OcrEngine engine, byte[] prepared, int preparedWidth, int preparedHeight, double scale,
        int tileGlobalX, int tileGlobalY, int tileWidth, int tileHeight, int tileLocalX, int tileLocalY,
        int regionWidth, int regionHeight, int regionOffsetX, int regionOffsetY, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var words = new List<RawWord>();
        var lines = new List<RawLine>();
        try
        {
            var buffer = CryptographicBuffer.CreateFromByteArray(prepared);
            using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                buffer, BitmapPixelFormat.Bgra8, preparedWidth, preparedHeight, BitmapAlphaMode.Ignore);
            OcrResult result = await engine.RecognizeAsync(bitmap);
            ct.ThrowIfCancellationRequested();
            double regionMaxX = regionOffsetX + regionWidth;
            double regionMaxY = regionOffsetY + regionHeight;
            foreach (OcrLine line in result.Lines)
            {
                if (line.Words.Count == 0)
                {
                    continue;
                }

                // A line touching an interior tile edge was clipped by the tile boundary; it can
                // be vertically shifted or truncated, so drop it and let the overlapping tile
                // that contains the whole line supply it instead.
                double lineMinX = double.MaxValue, lineMinY = double.MaxValue;
                double lineMaxX = double.MinValue, lineMaxY = double.MinValue;
                foreach (OcrWord lineWord in line.Words)
                {
                    Windows.Foundation.Rect bounds = lineWord.BoundingRect;
                    lineMinX = Math.Min(lineMinX, bounds.X);
                    lineMinY = Math.Min(lineMinY, bounds.Y);
                    lineMaxX = Math.Max(lineMaxX, bounds.X + bounds.Width);
                    lineMaxY = Math.Max(lineMaxY, bounds.Y + bounds.Height);
                }

                if (IsClippedInteriorLine(
                    lineMinX, lineMinY, lineMaxX, lineMaxY, preparedWidth, preparedHeight, scale,
                    tileWidth, tileHeight, tileLocalX, tileLocalY, regionWidth, regionHeight))
                {
                    continue;
                }

                var lineWords = new List<RawWord>();
                foreach (OcrWord word in line.Words)
                {
                    string text = word.Text.Trim();
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    Windows.Foundation.Rect bounds = word.BoundingRect;
                    double x0 = Math.Clamp(tileGlobalX + bounds.X / scale, regionOffsetX, regionMaxX);
                    double y0 = Math.Clamp(tileGlobalY + bounds.Y / scale, regionOffsetY, regionMaxY);
                    double x1 = Math.Clamp(tileGlobalX + (bounds.X + bounds.Width) / scale, regionOffsetX, regionMaxX);
                    double y1 = Math.Clamp(tileGlobalY + (bounds.Y + bounds.Height) / scale, regionOffsetY, regionMaxY);
                    if (x1 <= x0)
                    {
                        x1 = Math.Min(regionMaxX, x0 + 1);
                    }

                    if (y1 <= y0)
                    {
                        y1 = Math.Min(regionMaxY, y0 + 1);
                    }

                    var rawWord = new RawWord(text, x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
                    lineWords.Add(rawWord);
                    words.Add(rawWord);
                }

                if (lineWords.Count > 0)
                {
                    string lineText = string.IsNullOrWhiteSpace(line.Text)
                        ? JoinWords(lineWords)
                        : NormalizeRecognizedLineText(line.Text);
                    lines.Add(new RawLine(lineWords, lineText));
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new OcrException($"Windows OCR 识别失败：{ex.Message}");
        }

        return new TileOcrResult(words, lines);
    }

    private static bool IsClippedInteriorLine(
        double minX, double minY, double maxX, double maxY, int preparedWidth, int preparedHeight,
        double scale, int tileWidth, int tileHeight, int tileLocalX, int tileLocalY,
        int regionWidth, int regionHeight)
    {
        double margin = 8.0 * scale;
        bool touches = (tileLocalX > 0 && minX <= margin) ||
            (tileLocalX + tileWidth < regionWidth && maxX >= preparedWidth - margin) ||
            (tileLocalY > 0 && minY <= margin) ||
            (tileLocalY + tileHeight < regionHeight && maxY >= preparedHeight - margin);
        if (!touches)
        {
            return false;
        }

        // Very long lines can span an entire tile and will never fit in one tile; keep those
        // and rely on overlap de-duplication rather than dropping the whole line.
        bool spansWholeTile = (maxX - minX) >= preparedWidth * 0.92 ||
            (maxY - minY) >= preparedHeight * 0.92;
        return !spansWholeTile;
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

    private static byte[] ScaleBicubic(byte[] bgra, int width, int height, double scale, out int outWidth, out int outHeight)
    {
        outWidth = Math.Max(1, (int)Math.Round(width * scale));
        outHeight = Math.Max(1, (int)Math.Round(height * scale));
        using var source = CreateBitmap(bgra, width, height);
        using var target = new Bitmap(outWidth, outHeight, PixelFormat.Format32bppRgb);
        using (Graphics graphics = Graphics.FromImage(target))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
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

    private static List<int> BuildTileStarts(int total, int tileSize, int overlap)
    {
        var starts = new List<int>();
        if (total <= tileSize)
        {
            starts.Add(0);
            return starts;
        }

        int step = Math.Max(1, tileSize - overlap);
        int start = 0;
        while (true)
        {
            if (start + tileSize >= total)
            {
                int last = total - tileSize;
                if (starts.Count == 0 || starts[^1] != last)
                {
                    starts.Add(last);
                }

                break;
            }

            starts.Add(start);
            start += step;
        }

        return starts;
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

    private static List<RawLine> BuildLinesFromTile(List<RawWord> words)
    {
        // Single-tile OCR order is already reading order; group by vertical bands so separate
        // columns on different baselines stay distinct.
        return GroupWordsIntoLines(words);
    }

    private static List<RawWord> DeduplicateWords(List<RawWord> words)
    {
        // Longer words are accepted first so a complete word from one tile wins over fragments
        // of the same word produced by another tile near a seam. Two words occupying the same
        // place are treated as the same recognized text even if one was split differently.
        var result = new List<RawWord>();
        foreach (RawWord word in words.OrderByDescending(w => w.Text.Length).ThenBy(w => w.Top).ThenBy(w => w.Left))
        {
            bool duplicate = false;
            foreach (RawWord other in result)
            {
                if (word.Right <= other.Left || word.Left >= other.Right ||
                    word.Bottom <= other.Top || word.Top >= other.Bottom)
                {
                    continue;
                }

                double ix = Math.Min(word.Right, other.Right) - Math.Max(word.Left, other.Left);
                double iy = Math.Min(word.Bottom, other.Bottom) - Math.Max(word.Top, other.Top);
                double intersection = ix * iy;
                double wordArea = word.Width * word.Height;
                double otherArea = other.Width * other.Height;
                double minArea = Math.Min(wordArea, otherArea);
                double maxArea = Math.Max(wordArea, otherArea);
                if (minArea > 0 && intersection / minArea >= 0.45)
                {
                    duplicate = true;
                    break;
                }

                if (maxArea > 0 && intersection / maxArea >= 0.65)
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                result.Add(word);
            }
        }

        return result;
    }

    private static List<RawLine> GroupWordsIntoLines(List<RawWord> words)
    {
        var groups = new List<LineGroup>();
        foreach (RawWord word in words.OrderBy(w => w.CenterY).ThenBy(w => w.Left))
        {
            LineGroup? best = null;
            double bestScore = double.MaxValue;
            foreach (LineGroup group in groups)
            {
                double overlap = Math.Min(word.Bottom, group.MaxBottom) - Math.Max(word.Top, group.MinTop);
                double overlapRatio = overlap / Math.Max(1, Math.Min(word.Height, group.AverageHeight));
                double centerDiff = Math.Abs(word.CenterY - group.AverageCenterY);
                bool sameLine = overlapRatio >= 0.5 ||
                    centerDiff <= 0.55 * Math.Max(word.Height, group.AverageHeight);
                if (sameLine && centerDiff < bestScore)
                {
                    bestScore = centerDiff;
                    best = group;
                }
            }

            if (best is null)
            {
                groups.Add(new LineGroup(word));
            }
            else
            {
                best.Add(word);
            }
        }

        var lines = new List<RawLine>();
        foreach (LineGroup group in groups.OrderBy(g => g.MinTop).ThenBy(g => g.Words.Min(w => w.Left)))
        {
            List<RawWord> ordered = group.Words.OrderBy(w => w.Left).ToList();
            lines.Add(new RawLine(ordered));
        }

        return lines;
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
            lines.Add(new OcrLineResult
            {
                Text = NormalizeRecognizedLineText(
                    string.IsNullOrWhiteSpace(rawLine.Text) ? JoinWords(rawLine.Words) : rawLine.Text),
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

    private sealed record RawWord(string Text, double Left, double Top, double Width, double Height)
    {
        public double Right => Left + Width;
        public double Bottom => Top + Height;
        public double CenterX => Left + Width / 2;
        public double CenterY => Top + Height / 2;
    }

    private sealed record TileOcrResult(List<RawWord> Words, List<RawLine> Lines);

    private sealed class RawLine
    {
        public RawLine(List<RawWord> words, string? text = null)
        {
            Words = words;
            Text = text ?? string.Empty;
        }

        public List<RawWord> Words { get; }

        public string Text { get; }
    }

    private sealed class LineGroup
    {
        public LineGroup(RawWord word)
        {
            Words.Add(word);
            MinTop = word.Top;
            MaxBottom = word.Bottom;
            AverageHeight = word.Height;
            AverageCenterY = word.CenterY;
        }

        public List<RawWord> Words { get; } = new();
        public double MinTop { get; private set; }
        public double MaxBottom { get; private set; }
        public double AverageHeight { get; private set; }
        public double AverageCenterY { get; private set; }

        public void Add(RawWord word)
        {
            Words.Add(word);
            MinTop = Math.Min(MinTop, word.Top);
            MaxBottom = Math.Max(MaxBottom, word.Bottom);
            AverageHeight = Words.Average(w => w.Height);
            AverageCenterY = Words.Average(w => w.CenterY);
        }
    }
}
