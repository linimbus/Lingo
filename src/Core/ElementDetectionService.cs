using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using LingoControl.App;

namespace LingoControl.Core;

/// <summary>An actionable icon/UI element detection error (missing model, invalid output shape, …).</summary>
public sealed class ElementDetectionException : Exception
{
    public ElementDetectionException(string message) : base(message)
    {
    }
}

public sealed record ElementDetectionOptions
{
    public string? Backend { get; init; }
    public double? ConfidenceThreshold { get; init; }
    public double? NmsIouThreshold { get; init; }
    public int? MaxDetections { get; init; }
    public int? InputSize { get; init; }
}

public sealed record ElementBoxInfo
{
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Right { get; init; }
    public required int Bottom { get; init; }
    public required int CenterX { get; init; }
    public required int CenterY { get; init; }
}

public sealed record DetectedElement
{
    public required string Type { get; init; }
    public required string ClassName { get; init; }
    public required string Label { get; init; }
    public required string Text { get; init; }
    public required float Confidence { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Right { get; init; }
    public required int Bottom { get; init; }
    public required int CenterX { get; init; }
    public required int CenterY { get; init; }
    public ElementBoxInfo? TextBox { get; init; }
}

public sealed record ElementDetectionProcessing
{
    public required string Engine { get; init; }
    public required string Backend { get; init; }
    public required string RequestedBackend { get; init; }
    public required bool BackendFallback { get; init; }
    public required string ModelName { get; init; }
    public required string ModelVersion { get; init; }
    public required bool DynamicInput { get; init; }
    public required int InputWidth { get; init; }
    public required int InputHeight { get; init; }
    public required double Scale { get; init; }
    public required int PadX { get; init; }
    public required int PadY { get; init; }
    public required float ConfidenceThreshold { get; init; }
    public required float NmsIouThreshold { get; init; }
    public required int MaxDetections { get; init; }
    public required int RawCandidateCount { get; init; }
    public required int AfterNmsCount { get; init; }
    public required long PreprocessMs { get; init; }
    public required long InferenceMs { get; init; }
    public required long PostprocessMs { get; init; }
    public required long DurationMs { get; init; }
}

public sealed record ElementDetectionData
{
    public required string ConnectionId { get; init; }
    public required long FrameSequence { get; init; }
    public required bool Fresh { get; init; }
    public required string CapturedAt { get; init; }
    public required OcrRegionInfo Region { get; init; }
    public required int FullWidth { get; init; }
    public required int FullHeight { get; init; }
    public required string ModelName { get; init; }
    public required string ModelVersion { get; init; }
    public required IReadOnlyList<DetectedElement> Elements { get; init; }
    public required int ElementCount { get; init; }
    public required ElementDetectionProcessing Processing { get; init; }
    public required bool CacheHit { get; init; }

    /// <summary>Screen capture metadata when the input came from a live screenshot.</summary>
    public ScreenshotInfo? Screenshot { get; init; }
}

/// <summary>Combines raw icon detections with OCR lines to label icon/button elements.</summary>
public static class OcrElementFusion
{
    public static List<DetectedElement> Fuse(IReadOnlyList<DetectedElement> detections, OcrResultData? ocr)
    {
        var words = new List<FusionWord>();
        if (ocr is not null)
        {
            foreach (OcrLineResult line in ocr.Lines)
            {
                foreach (OcrWordResult word in line.Words)
                {
                    string text = word.Text.Trim();
                    if (text.Length > 0)
                    {
                        words.Add(new FusionWord(text, word.X, word.Y, word.Right, word.Bottom));
                    }
                }
            }
        }

        var used = new bool[words.Count];
        var fused = new List<DetectedElement>(detections.Count);
        foreach (DetectedElement detection in detections)
        {
            List<int> selectedWordIndexes = new List<int>();
            if (words.Count > 0)
            {
                int marginX = Math.Max(6, (int)Math.Round(detection.Width * 0.18));
                int marginTop = Math.Max(4, (int)Math.Round(detection.Height * 0.15));
                int marginBottom = Math.Max(12, (int)Math.Round(detection.Height * 1.10));
                int ex = detection.X - marginX;
                int ey = detection.Y - marginTop;
                int er = detection.Right + marginX;
                int eb = detection.Bottom + marginBottom;

                int bestIndex = -1;
                double bestScore = 0;
                bool bestInside = false;
                for (int i = 0; i < words.Count; i++)
                {
                    if (used[i])
                    {
                        continue;
                    }

                    FusionWord word = words[i];
                    bool inside = word.CenterX >= detection.X && word.CenterX <= detection.Right &&
                        word.CenterY >= detection.Y && word.CenterY <= detection.Bottom;
                    double ox = Math.Max(0, Math.Min(er, word.Right) - Math.Max(ex, word.X));
                    double oy = Math.Max(0, Math.Min(eb, word.Bottom) - Math.Max(ey, word.Y));
                    if (ox <= 0 || oy <= 0)
                    {
                        continue;
                    }

                    double wordArea = Math.Max(1, word.Width * word.Height);
                    double overlapRatio = (Math.Max(0, Math.Min(detection.Right, word.Right) - Math.Max(detection.X, word.X)) *
                                           Math.Max(0, Math.Min(detection.Bottom, word.Bottom) - Math.Max(detection.Y, word.Y))) / wordArea;
                    bool insideLike = inside || overlapRatio >= 0.35;
                    bool below = word.CenterX >= ex - marginX && word.CenterX <= er + marginX &&
                        word.CenterY >= detection.Bottom && word.CenterY <= eb;
                    double score;
                    if (insideLike)
                    {
                        score = 1.0 + overlapRatio;
                    }
                    else if (below)
                    {
                        double vertical = (word.CenterY - detection.Bottom) / Math.Max(1.0, marginBottom);
                        double horizontal = Math.Abs(word.CenterX - detection.CenterX) /
                            Math.Max(1.0, detection.Width + marginX * 2.0);
                        score = 0.75 - vertical * 0.35 - horizontal * 0.25;
                    }
                    else
                    {
                        continue;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIndex = i;
                        bestInside = insideLike;
                    }
                }

                if (bestIndex >= 0)
                {
                    FusionWord best = words[bestIndex];
                    selectedWordIndexes.Add(bestIndex);
                    used[bestIndex] = true;
                    if (bestInside)
                    {
                        // Button / text control: take all unused words whose centers fall inside the box.
                        for (int i = 0; i < words.Count; i++)
                        {
                            if (used[i])
                            {
                                continue;
                            }

                            FusionWord word = words[i];
                            if (word.CenterX >= detection.X && word.CenterX <= detection.Right &&
                                word.CenterY >= detection.Y && word.CenterY <= detection.Bottom)
                            {
                                selectedWordIndexes.Add(i);
                                used[i] = true;
                            }
                        }
                    }
                    else
                    {
                        // Icon with label: include nearby words on the same text baseline under the box.
                        for (int i = 0; i < words.Count; i++)
                        {
                            if (used[i])
                            {
                                continue;
                            }

                            FusionWord word = words[i];
                            bool sameRow = Math.Abs(word.CenterY - best.CenterY) <= Math.Max(4, best.Height * 0.6);
                            bool aligned = word.CenterX >= detection.X - marginX * 2 &&
                                word.CenterX <= detection.Right + marginX * 2;
                            double gap = word.X >= best.Right ? word.X - best.Right
                                : best.X >= word.Right ? best.X - word.Right : 0;
                            if (sameRow && aligned && gap <= Math.Max(12, detection.Width * 1.25 + best.Height))
                            {
                                selectedWordIndexes.Add(i);
                                used[i] = true;
                            }
                        }
                    }
                }
            }

            List<FusionWord> selectedWords = selectedWordIndexes.Select(i => words[i]).OrderBy(w => w.X).ToList();
            string label = JoinWordTexts(selectedWords);
            int textX = selectedWords.Count > 0 ? selectedWords.Min(w => w.X) : 0;
            int textY = selectedWords.Count > 0 ? selectedWords.Min(w => w.Y) : 0;
            int textRight = selectedWords.Count > 0 ? selectedWords.Max(w => w.Right) : 0;
            int textBottom = selectedWords.Count > 0 ? selectedWords.Max(w => w.Bottom) : 0;
            int textWidth = Math.Max(1, textRight - textX);
            int textHeight = Math.Max(1, textBottom - textY);
            fused.Add(detection with
            {
                Type = label.Length > 0 ? "button" : "icon",
                Label = label,
                Text = label,
                TextBox = label.Length == 0
                    ? null
                    : new ElementBoxInfo
                    {
                        X = textX,
                        Y = textY,
                        Width = textWidth,
                        Height = textHeight,
                        Right = textX + textWidth,
                        Bottom = textY + textHeight,
                        CenterX = textX + textWidth / 2,
                        CenterY = textY + textHeight / 2,
                    },
            });
        }

        return fused
            .OrderBy(e => (int)Math.Round(e.CenterY / 24.0))
            .ThenBy(e => e.X)
            .ThenBy(e => e.Y)
            .ToList();
    }

    private static string JoinWordTexts(IReadOnlyList<FusionWord> words)
    {
        var builder = new System.Text.StringBuilder();
        FusionWord? previous = null;
        foreach (FusionWord word in words)
        {
            string text = word.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (previous is not null)
            {
                double gap = word.X - previous.Right;
                double threshold = Math.Max(2.0, 0.22 * Math.Min(previous.Height, word.Height));
                bool prevAscii = IsAsciiWordChar(previous.Text[^1]);
                bool curAscii = IsAsciiWordChar(text[0]);
                if (gap > threshold && (prevAscii || curAscii))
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

    private sealed record FusionWord(string Text, int X, int Y, int Right, int Bottom)
    {
        public int Width => Right - X;
        public int Height => Bottom - Y;
        public int CenterX => X + Width / 2;
        public int CenterY => Y + Height / 2;
    }
}

/// <summary>
/// Lazy, disposable service around ONNX Runtime. Keeps a single InferenceSession and reuses
/// preallocated/scoped buffers, caches results per framebuffer sequence, and releases native
/// resources on Dispose.
/// </summary>
public sealed class ElementDetectionService : IDisposable
{
    private const int MaxCacheEntries = 64;
    private const int CacheFormatVersion = 1;
    private const int DiskCachePruneInterval = 64;

    public const int DefaultElementCacheMaxFiles = 1000;
    public const int MinElementCacheMaxFiles = 1;
    public const int MaxElementCacheMaxFiles = 1_000_000;

    private readonly AppLog? _log;
    private readonly object _sync = new();
    private readonly Dictionary<string, ElementContent> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _cacheOrder = new();
    private IconDetector? _detector;
    private string? _detectorKey;
    private int _writesSinceDiskPrune;
    private int _pruneMaxFiles;
    private int _pruneRunning;
    private bool _diskCacheWarningLogged;
    private bool _disposed;

    public ElementDetectionService(AppLog? log = null)
    {
        _log = log;
    }

    public static int NormalizeElementCacheMaxFiles(int value)
    {
        return Math.Clamp(value, MinElementCacheMaxFiles, MaxElementCacheMaxFiles);
    }

    /// <summary>Default content-addressed element cache directory under the application data folder.</summary>
    public static string DefaultElementCacheDirectory => Path.Combine(AppPaths.DataDirectory, "element-cache");

    /// <summary>
    /// Resolves the element cache directory: explicit settings.json elementCacheDirectory, then
    /// the LINGO_ELEMENT_CACHE_DIR environment variable, then the default data-folder cache.
    /// Relative paths are resolved against the application data directory.
    /// </summary>
    public static string ResolveElementCacheDirectory(AppSettings settings)
    {
        string configured = (settings.ElementCacheDirectory ?? string.Empty).Trim().Trim('"');
        if (configured.Length == 0)
        {
            configured = (Environment.GetEnvironmentVariable("LINGO_ELEMENT_CACHE_DIR") ?? string.Empty).Trim().Trim('"');
        }

        if (configured.Length == 0)
        {
            return DefaultElementCacheDirectory;
        }

        if (!Path.IsPathRooted(configured))
        {
            configured = Path.Combine(AppPaths.DataDirectory, configured);
        }

        return Path.GetFullPath(configured);
    }

    public static string ResolveModelPath(string? configuredPath)
    {
        string modelName = "icon_detect_v3.onnx";
        // An explicit env/config path must exist; do not silently fall back to another model.
        string? env = Environment.GetEnvironmentVariable("LINGO_ICON_MODEL");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string envPath = Path.GetFullPath(env.Trim().Trim('"'));
            if (File.Exists(envPath))
            {
                return envPath;
            }

            throw new ElementDetectionException(
                $"环境变量 LINGO_ICON_MODEL 指向的图标检测模型不存在：{envPath}。请检查路径或取消该环境变量后重试。");
        }

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string configured = configuredPath.Trim().Trim('"');
            var explicitCandidates = new List<string>();
            if (Path.IsPathRooted(configured))
            {
                explicitCandidates.Add(configured);
            }
            else
            {
                explicitCandidates.Add(Path.Combine(AppContext.BaseDirectory, configured));
                explicitCandidates.Add(Path.Combine(AppPaths.DataDirectory, configured));
                explicitCandidates.Add(Path.GetFullPath(configured));
            }

            foreach (string candidate in explicitCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            throw new ElementDetectionException(
                $"settings.json 中 elementModelPath 指向的图标检测模型不存在：{configured}。" +
                "请检查路径，或清空 elementModelPath 使用程序目录 Models\\icon_detect_v3.onnx。");
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Models", modelName),
            Path.Combine(AppContext.BaseDirectory, modelName),
            Path.Combine(AppPaths.DataDirectory, "Models", modelName),
            Path.Combine(AppPaths.DataDirectory, modelName),
        };
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new ElementDetectionException(
            $"未找到图标检测模型 {modelName}。请使用 scripts\\export_icon_model.py 将 icon_detect_v3.pt 导出为 ONNX，" +
            "然后把 icon_detect_v3.onnx（可选同名 .json 类别配置）放到程序目录的 Models 文件夹、" +
            "应用数据目录 Models 文件夹，或在 settings.json 中设置 elementModelPath / 环境变量 LINGO_ICON_MODEL。");
    }

    public async Task<ElementDetectionData> DetectAsync(
        string connectionId, FrameSnapshot frame, AppSettings settings, OcrResultData? ocr,
        ElementDetectionOptions? options, CancellationToken ct = default)
    {
        (ElementContent content, bool cacheHit) = await GetOrDetectRawAsync(
            connectionId, frame, settings, options, ct).ConfigureAwait(false);
        return BuildResult(connectionId, frame, content, ocr, cacheHit);
    }

    /// <summary>
    /// Runs OCR and raw icon/UI element detection concurrently, then fuses the OCR words into
    /// the detected boxes. Raw detections are cached independently of OCR so both tasks overlap
    /// without changing the fusion inputs or results.
    /// </summary>
    public async Task<(ElementDetectionData Elements, OcrResultData Ocr)> DetectWithOcrAsync(
        string connectionId, FrameSnapshot frame, AppSettings settings,
        Func<CancellationToken, Task<OcrResultData>> ocrFactory,
        ElementDetectionOptions? options, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        Task<OcrResultData> ocrTask = ocrFactory(ct);
        Task<(ElementContent Content, bool CacheHit)> detectTask =
            GetOrDetectRawAsync(connectionId, frame, settings, options, ct);
        Task both = Task.WhenAll(ocrTask, detectTask);
        try
        {
            await both.ConfigureAwait(false);
        }
        catch
        {
            // Observe both tasks; rethrow the original OCR/detection exception below.
        }

        OcrResultData ocr = await ocrTask.ConfigureAwait(false);
        (ElementContent content, bool cacheHit) = await detectTask.ConfigureAwait(false);
        ElementDetectionData elements = BuildResult(connectionId, frame, content, ocr, cacheHit);
        return (elements, ocr);
    }

    private async Task<(ElementContent Content, bool CacheHit)> GetOrDetectRawAsync(
        string connectionId, FrameSnapshot frame, AppSettings settings,
        ElementDetectionOptions? options, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        string modelPath = ResolveModelPath(settings.ElementModelPath);
        string requestedBackend = ResolveRequestedBackend(settings, options);
        double confidence = Math.Clamp(
            options?.ConfidenceThreshold ?? settings.ElementConfidenceThreshold, 0.01, 0.99);
        double iou = Math.Clamp(options?.NmsIouThreshold ?? settings.ElementNmsIouThreshold, 0.05, 0.95);
        int maxDetections = Math.Clamp(options?.MaxDetections ?? settings.ElementMaxDetections, 1, 300);
        int inputSize = NormalizeInputSize(options?.InputSize ?? settings.ElementInputSize);
        string modelStamp = BuildModelStamp(modelPath);
        string geometry = string.Join(
            ",", frame.X, frame.Y, frame.Width, frame.Height, frame.FullWidth, frame.FullHeight);
        string parameters = string.Join(
            "|",
            requestedBackend,
            confidence.ToString("R", CultureInfo.InvariantCulture),
            iou.ToString("R", CultureInfo.InvariantCulture),
            maxDetections,
            inputSize);

        // Fast path: the live viewer/capture layer often asks for the same frame sequence more
        // than once, so avoid hashing the pixel buffer when the frame identity already matches.
        bool cacheEnabled = settings.ElementCacheEnabled;
        string frameKey = string.Join(
            "|", "v" + CacheFormatVersion, "frame", connectionId, frame.FrameSequence,
            geometry, modelStamp, parameters);
        if (cacheEnabled && TryGetMemory(frameKey, out ElementContent? memoryHit))
        {
            return (memoryHit, true);
        }

        string? cacheDirectory = null;
        string? diskKey = null;
        if (cacheEnabled)
        {
            try
            {
                cacheDirectory = ResolveElementCacheDirectory(settings);
                string pixelHash = ComputeFramePixelHash(frame);
                string contentTypeKey = string.Join(
                    "|", "v" + CacheFormatVersion, "content", pixelHash, geometry, modelStamp, parameters);
                diskKey = HashText(contentTypeKey);

                if (TryGetMemory(diskKey, out ElementContent? contentMemoryHit))
                {
                    RememberMemory(frameKey, contentMemoryHit);
                    return (contentMemoryHit, true);
                }

                if (TryReadDiskCache(cacheDirectory, diskKey, frame, out ElementContent diskHit))
                {
                    RememberMemory(diskKey, diskHit);
                    RememberMemory(frameKey, diskHit);
                    return (diskHit, true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ElementDetectionException)
            {
                // Cache resolution or hashing is an optimization; a bad path must never break detection.
                LogDiskCacheWarning($"元素缓存目录不可用，本次跳过缓存：{ex.Message}");
                cacheDirectory = null;
                diskKey = null;
            }
        }

        IconDetector detector = GetOrCreateDetector(modelPath, requestedBackend);
        ct.ThrowIfCancellationRequested();
        IconDetectionOutput output = await Task.Run(
            () => detector.Detect(frame, (float)confidence, (float)iou, maxDetections, inputSize, ct), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var content = new ElementContent
        {
            // Store raw detections without OCR labels; fusion runs on every result build so the
            // raw detection cache stays reusable across OCR tasks and languages.
            Elements = output.Detections,
            Processing = output.Processing,
            ModelName = output.ModelName,
            ModelVersion = output.ModelVersion,
            Region = new OcrRegionInfo { X = frame.X, Y = frame.Y, Width = frame.Width, Height = frame.Height },
            FullWidth = frame.FullWidth,
            FullHeight = frame.FullHeight,
        };

        if (cacheEnabled)
        {
            RememberMemory(frameKey, content);
            if (cacheDirectory is not null && diskKey is not null)
            {
                RememberMemory(diskKey, content);
                TryWriteDiskCache(
                    cacheDirectory,
                    diskKey,
                    content,
                    NormalizeElementCacheMaxFiles(settings.ElementCacheMaxFiles));
            }
        }

        return (content, false);
    }

    private bool TryGetMemory(string key, out ElementContent content)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _cache.TryGetValue(key, out content!);
        }
    }

    private void RememberMemory(string key, ElementContent content)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cache.ContainsKey(key))
            {
                return;
            }

            _cache[key] = content;
            _cacheOrder.Enqueue(key);
            while (_cacheOrder.Count > MaxCacheEntries)
            {
                string old = _cacheOrder.Dequeue();
                _cache.Remove(old);
            }
        }
    }

    private static string BuildModelStamp(string modelPath)
    {
        long modelLength = 0;
        long modelTicks = 0;
        try
        {
            var model = new FileInfo(modelPath);
            if (model.Exists)
            {
                modelLength = model.Length;
                modelTicks = model.LastWriteTimeUtc.Ticks;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Detection itself will report a readable model error if the file is gone.
        }

        string sidecar = Path.ChangeExtension(modelPath, ".json");
        string sidecarStamp = "none";
        try
        {
            if (File.Exists(sidecar))
            {
                var info = new FileInfo(sidecar);
                sidecarStamp = $"{info.LastWriteTimeUtc.Ticks}:{info.Length}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sidecarStamp = "unreadable";
        }

        return string.Join(
            "|", Path.GetFullPath(modelPath), modelTicks, modelLength, sidecarStamp);
    }

    private static string ComputeFramePixelHash(FrameSnapshot frame)
    {
        long expected = (long)frame.Width * frame.Height * 4;
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Bgra is null ||
            expected <= 0 || expected > frame.Bgra.Length)
        {
            throw new ElementDetectionException("检测输入画面无效，无法计算缓存指纹。");
        }

        return Convert.ToHexString(SHA256.HashData(frame.Bgra.AsSpan(0, (int)expected))).ToLowerInvariant();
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

    private bool TryReadDiskCache(
        string directory, string key, FrameSnapshot frame, out ElementContent content)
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
            ElementCacheFile? entry = JsonSerializer.Deserialize<ElementCacheFile>(bytes, JsonDefaults.Compact);
            if (entry is null ||
                entry.Version != CacheFormatVersion ||
                !string.Equals(entry.Key, key, StringComparison.Ordinal) ||
                entry.Elements is null ||
                entry.Elements.Any(e => e is null) ||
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

            content = new ElementContent
            {
                Elements = entry.Elements,
                Processing = entry.Processing,
                ModelName = entry.ModelName ?? string.Empty,
                ModelVersion = entry.ModelVersion ?? string.Empty,
                Region = entry.Region,
                FullWidth = entry.FullWidth,
                FullHeight = entry.FullHeight,
            };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                       NotSupportedException or ArgumentException)
        {
            LogDiskCacheWarning($"读取元素缓存失败（忽略该缓存项）：{ex.Message}");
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

    private void TryWriteDiskCache(
        string directory, string key, ElementContent content, int maxFiles)
    {
        string path = GetDiskCachePath(directory, key);
        string tempPath = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entry = new ElementCacheFile
            {
                Version = CacheFormatVersion,
                Key = key,
                CreatedAt = DateTime.UtcNow.ToString("o"),
                ModelName = content.ModelName,
                ModelVersion = content.ModelVersion,
                Region = content.Region,
                FullWidth = content.FullWidth,
                FullHeight = content.FullHeight,
                Elements = content.Elements,
                Processing = content.Processing,
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entry, JsonDefaults.Compact);
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);

            bool limitChanged;
            lock (_sync)
            {
                limitChanged = _pruneMaxFiles != maxFiles;
                if (limitChanged)
                {
                    _pruneMaxFiles = maxFiles;
                }
            }

            int pruneInterval = Math.Clamp(maxFiles / 4, 1, DiskCachePruneInterval);
            if (limitChanged || Interlocked.Increment(ref _writesSinceDiskPrune) >= pruneInterval)
            {
                Interlocked.Exchange(ref _writesSinceDiskPrune, 0);
                if (Interlocked.CompareExchange(ref _pruneRunning, 1, 0) == 0)
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            PruneDiskCache(directory, maxFiles);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _pruneRunning, 0);
                        }
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                       NotSupportedException or System.Security.SecurityException)
        {
            LogDiskCacheWarning($"写入元素缓存失败（不影响检测结果）：{ex.Message}");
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

    private void PruneDiskCache(string directory, int maxFiles)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            int fileLimit = NormalizeElementCacheMaxFiles(maxFiles);
            var files = new List<FileInfo>();
            foreach (DirectoryInfo shard in new DirectoryInfo(directory).EnumerateDirectories())
            {
                // Element cache lives in two-hex shard folders; the OCR cache is in a separate
                // "ocr" folder under the same configured root and must be pruned independently.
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
            LogDiskCacheWarning($"清理元素缓存失败（忽略）：{ex.Message}");
        }
    }

    private void LogDiskCacheWarning(string message)
    {
        if (_log is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_diskCacheWarningLogged)
            {
                return;
            }

            _diskCacheWarningLogged = true;
        }

        _log.Warn("Elements", message);
    }

    private IconDetector GetOrCreateDetector(string modelPath, string requestedBackend)
    {
        string key = modelPath + "|" + File.GetLastWriteTimeUtc(modelPath).Ticks + "|" + requestedBackend;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_detector is not null && string.Equals(_detectorKey, key, StringComparison.Ordinal))
            {
                return _detector;
            }

            _detector?.Dispose();
            _detector = null;
            _detectorKey = null;
            _detector = new IconDetector(modelPath, requestedBackend, _log);
            _detectorKey = key;
            return _detector;
        }
    }

    private static ElementDetectionData BuildResult(
        string connectionId, FrameSnapshot frame, ElementContent content, OcrResultData? ocr, bool cacheHit)
    {
        List<DetectedElement> fused = OcrElementFusion.Fuse(content.Elements, ocr);
        return new ElementDetectionData
        {
            ConnectionId = connectionId,
            FrameSequence = frame.FrameSequence,
            Fresh = frame.Fresh,
            CapturedAt = frame.CapturedAt.ToString("o"),
            Region = content.Region,
            FullWidth = content.FullWidth,
            FullHeight = content.FullHeight,
            ModelName = content.ModelName,
            ModelVersion = content.ModelVersion,
            Elements = fused,
            ElementCount = fused.Count,
            Processing = content.Processing,
            CacheHit = cacheHit,
            Screenshot = frame.Screenshot,
        };
    }

    private static string ResolveRequestedBackend(AppSettings settings, ElementDetectionOptions? options)
    {
        if (!string.IsNullOrWhiteSpace(options?.Backend))
        {
            return NormalizeBackend(options.Backend);
        }

        if (!settings.UseDirectML)
        {
            return "cpu";
        }

        string configured = NormalizeBackend(settings.ElementDetectionBackend);
        if (string.Equals(configured, "cpu", StringComparison.Ordinal))
        {
            return "cpu";
        }

        // UseDirectML is enabled (default): prefer DirectML for both auto and directml.
        return "directml";
    }

    private static string NormalizeBackend(string? backend)
    {
        string value = (backend ?? "auto").Trim().ToLowerInvariant();
        return value is "cpu" or "directml" ? value : "auto";
    }

    /// <summary>True when the loaded onnxruntime native library exports the DirectML provider entry point.</summary>
    public static bool IsDirectMlAvailable()
    {
        try
        {
            IntPtr handle;
            if (!NativeLibrary.TryLoad(
                    "onnxruntime.dll", typeof(ElementDetectionService).Assembly,
                    DllImportSearchPath.AssemblyDirectory, out handle))
            {
                if (!NativeLibrary.TryLoad("onnxruntime", out handle))
                {
                    return false;
                }
            }

            try
            {
                return NativeLibrary.TryGetExport(handle, "OrtSessionOptionsAppendExecutionProvider_DML", out _);
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }
        catch
        {
            return false;
        }
    }

    public static int NormalizeInputSize(int value)
    {
        int aligned = (int)Math.Round(value / 32.0) * 32;
        return Math.Clamp(aligned, 320, 1280);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _detector?.Dispose();
            _detector = null;
            _cache.Clear();
            _cacheOrder.Clear();
        }
    }

    private sealed class ElementContent
    {
        public required List<DetectedElement> Elements { get; init; }
        public required ElementDetectionProcessing Processing { get; init; }
        public required string ModelName { get; init; }
        public required string ModelVersion { get; init; }
        public required OcrRegionInfo Region { get; init; }
        public required int FullWidth { get; init; }
        public required int FullHeight { get; init; }
    }

    private sealed class ElementCacheFile
    {
        public int Version { get; set; }
        public string Key { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = string.Empty;
        public string ModelName { get; set; } = string.Empty;
        public string ModelVersion { get; set; } = string.Empty;
        public OcrRegionInfo? Region { get; set; }
        public int FullWidth { get; set; }
        public int FullHeight { get; set; }
        public List<DetectedElement>? Elements { get; set; }
        public ElementDetectionProcessing? Processing { get; set; }
    }
}

/// <summary>One ONNX Runtime InferenceSession plus YOLO preprocessing/postprocessing.</summary>
public sealed class IconDetector : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string[] _outputNames;
    private readonly ModelConfig _config;
    private readonly bool _dynamicHeight;
    private readonly bool _dynamicWidth;
    private readonly int _fixedInputWidth;
    private readonly int _fixedInputHeight;
    private readonly object _runLock = new();
    private readonly string _modelName;
    private readonly string _modelVersion;
    private Bitmap? _targetBitmap;
    private int _targetBitmapWidth;
    private int _targetBitmapHeight;
    private float[]? _inputBuffer;
    private byte[]? _pixelBuffer;
    private bool _disposed;

    public string Backend { get; }
    public string RequestedBackend { get; }
    public bool BackendFallback { get; }

    public IconDetector(string modelPath, string requestedBackend, AppLog? log = null)
    {
        if (!File.Exists(modelPath))
        {
            throw new ElementDetectionException($"图标检测模型不存在：{modelPath}");
        }

        RequestedBackend = requestedBackend;
        _modelName = Path.GetFileName(modelPath);
        string sidecarPath = Path.ChangeExtension(modelPath, ".json");
        _config = ModelConfig.Load(sidecarPath, modelPath);
        _modelVersion = string.IsNullOrWhiteSpace(_config.Version)
            ? ComputeModelHash(modelPath)
            : _config.Version;

        InferenceSession? session = null;
        string actualBackend = "cpu";
        bool fallback = false;
        try
        {
            if (requestedBackend is "auto" or "directml")
            {
                if (!ElementDetectionService.IsDirectMlAvailable())
                {
                    fallback = requestedBackend == "directml";
                    log?.Warn("Elements", "当前 ONNX Runtime 为 CPU 版，未包含 DirectML 执行提供程序，回退 CPU。");
                }
                else
                {
                    try
                    {
                        using var dmlOptions = CreateSessionOptions();
                        dmlOptions.AppendExecutionProvider_DML(0);
                        session = new InferenceSession(modelPath, dmlOptions);
                        actualBackend = "directml";
                    }
                    catch (Exception ex)
                    {
                        fallback = true;
                        log?.Warn("Elements", $"DirectML 初始化失败，回退 CPU：{ex.Message}");
                    }
                }
            }

            if (session is null)
            {
                using var cpuOptions = CreateSessionOptions();
                session = new InferenceSession(modelPath, cpuOptions);
                actualBackend = "cpu";
            }
        }
        catch (Exception ex) when (ex is not ElementDetectionException)
        {
            throw new ElementDetectionException($"加载 ONNX 模型失败（{Path.GetFileName(modelPath)}）：{ex.Message}");
        }

        _session = session;
        Backend = actualBackend;
        BackendFallback = fallback;

        if (_session.InputMetadata.Count == 0 || _session.OutputMetadata.Count == 0)
        {
            _session.Dispose();
            throw new ElementDetectionException("ONNX 模型缺少输入或输出节点。");
        }

        _inputName = _session.InputMetadata.Keys.First();
        _outputNames = _session.OutputMetadata.Keys.ToArray();
        NodeMetadata inputMeta = _session.InputMetadata[_inputName];
        int[] dims = inputMeta.Dimensions.ToArray();
        if (dims.Length != 4)
        {
            _session.Dispose();
            throw new ElementDetectionException($"图标检测模型输入必须是 4 维 [N,3,H,W]，实际为 [{string.Join(",", dims)}]。");
        }

        if (dims[1] > 0 && dims[1] != 3)
        {
            _session.Dispose();
            throw new ElementDetectionException($"图标检测模型输入通道必须为 3（RGB），实际为 {dims[1]}。");
        }

        _dynamicHeight = dims[2] <= 0;
        _dynamicWidth = dims[3] <= 0;
        _fixedInputHeight = dims[2] > 0 ? dims[2] : 0;
        _fixedInputWidth = dims[3] > 0 ? dims[3] : 0;
        if (!_dynamicHeight && !_dynamicWidth && (_fixedInputHeight <= 0 || _fixedInputWidth <= 0))
        {
            _session.Dispose();
            throw new ElementDetectionException("无法读取 ONNX 模型固定输入尺寸。");
        }
    }

    public IconDetectionOutput Detect(
        FrameSnapshot frame, float confidenceThreshold, float nmsIouThreshold, int maxDetections,
        int requestedInputSize, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_runLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            long totalStart = Stopwatch.GetTimestamp();
            long preStart = totalStart;
            int size = ElementDetectionService.NormalizeInputSize(requestedInputSize);
            (int inputW, int inputH) = ResolveInputShape(size);
            float[] input = Preprocess(frame, inputW, inputH, out double scale, out int padX, out int padY);
            long preEnd = Stopwatch.GetTimestamp();
            ct.ThrowIfCancellationRequested();
            long infStart = preEnd;
            List<RawDetection> raw = RunRawAndParse(
                input, inputW, inputH, confidenceThreshold, out int rawCount, ct);
            long infEnd = Stopwatch.GetTimestamp();
            ct.ThrowIfCancellationRequested();
            long postStart = infEnd;
            List<RawDetection> kept = ApplyNms(raw, nmsIouThreshold, maxDetections);
            List<DetectedElement> elements = MapToElements(kept, frame, scale, padX, padY);
            long postEnd = Stopwatch.GetTimestamp();
            return new IconDetectionOutput
            {
                Detections = elements,
                ModelName = _modelName,
                ModelVersion = _modelVersion,
                Processing = new ElementDetectionProcessing
                {
                    Engine = "Microsoft.ML.OnnxRuntime",
                    Backend = Backend,
                    RequestedBackend = RequestedBackend,
                    BackendFallback = BackendFallback,
                    ModelName = _modelName,
                    ModelVersion = _modelVersion,
                    DynamicInput = _dynamicHeight || _dynamicWidth,
                    InputWidth = inputW,
                    InputHeight = inputH,
                    Scale = scale,
                    PadX = padX,
                    PadY = padY,
                    ConfidenceThreshold = confidenceThreshold,
                    NmsIouThreshold = nmsIouThreshold,
                    MaxDetections = maxDetections,
                    RawCandidateCount = rawCount,
                    AfterNmsCount = kept.Count,
                    PreprocessMs = ToMs(preStart, preEnd),
                    InferenceMs = ToMs(infStart, infEnd),
                    PostprocessMs = ToMs(postStart, postEnd),
                    DurationMs = ToMs(totalStart, postEnd),
                },
            };
        }
    }

    private SessionOptions CreateSessionOptions()
    {
        // Keep CPU memory bounded: the default arena/memory-pattern can reserve well over
        // 2 GB for a YOLOv9-E 960x960 inference, which fails on machines with other apps
        // and only ~2 GB of remaining commit budget (especially during 4K/5K analysis).
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableCpuMemArena = false,
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
    }



    private (int Width, int Height) ResolveInputShape(int requestedSize)
    {
        int width = _dynamicWidth ? requestedSize : _fixedInputWidth;
        int height = _dynamicHeight ? requestedSize : _fixedInputHeight;
        return (width, height);
    }

    private static long ToMs(long startTimestamp, long endTimestamp)
    {
        return (long)Math.Round(Stopwatch.GetElapsedTime(startTimestamp, endTimestamp).TotalMilliseconds);
    }

    private List<RawDetection> RunRawAndParse(
        float[] input, int inputWidth, int inputHeight, float confidence, out int rawCount,
        CancellationToken ct)
    {
        rawCount = 0;
        try
        {
            var tensor = new DenseTensor<float>(input, new[] { 1, 3, inputHeight, inputWidth });
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) };
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session.Run(inputs);
            // Parse while the native output buffers are still alive to avoid copying every
            // output tensor into a managed float[] before decoding.
            List<RawTensor> outputs = ExtractOutputs(results);
            ct.ThrowIfCancellationRequested();
            return ParseOutput(outputs, inputWidth, inputHeight, confidence, out rawCount);
        }
        catch (Exception ex) when (ex is not ElementDetectionException and not OperationCanceledException)
        {
            throw new ElementDetectionException($"ONNX 推理失败：{ex.Message}");
        }
    }

    private List<RawTensor> ExtractOutputs(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
    {
        var byName = new Dictionary<string, DisposableNamedOnnxValue>(StringComparer.Ordinal);
        foreach (DisposableNamedOnnxValue item in results)
        {
            byName[item.Name] = item;
        }

        var outputs = new List<RawTensor>(_outputNames.Length);
        foreach (string name in _outputNames)
        {
            if (!byName.TryGetValue(name, out DisposableNamedOnnxValue? output))
            {
                output = results.First(v => string.Equals(v.Name, name, StringComparison.Ordinal));
            }

            Tensor<float> outputTensor = output.AsTensor<float>();
            ReadOnlyMemory<float> data;
            if (outputTensor is DenseTensor<float> dense)
            {
                data = dense.Buffer;
            }
            else
            {
                var array = new float[outputTensor.Length];
                int i = 0;
                foreach (float value in outputTensor)
                {
                    array[i++] = value;
                }

                data = array;
            }

            outputs.Add(new RawTensor(data, outputTensor.Dimensions.ToArray()));
        }

        return outputs;
    }

    private float[] Preprocess(FrameSnapshot frame, int inputWidth, int inputHeight, out double scale, out int padX, out int padY)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Bgra.Length < (long)frame.Width * frame.Height * 4)
        {
            throw new ElementDetectionException("检测输入画面无效。");
        }

        scale = Math.Min((double)inputWidth / frame.Width, (double)inputHeight / frame.Height);
        int newWidth = Math.Max(1, (int)Math.Round(frame.Width * scale));
        int newHeight = Math.Max(1, (int)Math.Round(frame.Height * scale));
        padX = Math.Max(0, (inputWidth - newWidth) / 2);
        padY = Math.Max(0, (inputHeight - newHeight) / 2);

        using var source = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
        BitmapData sourceData = source.LockBits(
            new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = frame.Width * 4;
            if (sourceData.Stride == rowBytes)
            {
                Marshal.Copy(frame.Bgra, 0, sourceData.Scan0, rowBytes * frame.Height);
            }
            else
            {
                for (int y = 0; y < frame.Height; y++)
                {
                    Marshal.Copy(frame.Bgra, y * rowBytes, IntPtr.Add(sourceData.Scan0, y * sourceData.Stride), rowBytes);
                }
            }
        }
        finally
        {
            source.UnlockBits(sourceData);
        }

        if (_targetBitmap is null || _targetBitmapWidth != inputWidth || _targetBitmapHeight != inputHeight)
        {
            _targetBitmap?.Dispose();
            _targetBitmap = new Bitmap(inputWidth, inputHeight, PixelFormat.Format32bppRgb);
            _targetBitmapWidth = inputWidth;
            _targetBitmapHeight = inputHeight;
        }

        using (Graphics graphics = Graphics.FromImage(_targetBitmap))
        {
            graphics.Clear(Color.FromArgb(114, 114, 114));
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.DrawImage(
                source, new Rectangle(padX, padY, newWidth, newHeight),
                new Rectangle(0, 0, frame.Width, frame.Height), GraphicsUnit.Pixel);
        }

        int plane = inputWidth * inputHeight;
        int pixelLength = plane * 4;
        if (_inputBuffer is null || _inputBuffer.Length != plane * 3)
        {
            _inputBuffer = new float[plane * 3];
        }

        if (_pixelBuffer is null || _pixelBuffer.Length != pixelLength)
        {
            _pixelBuffer = new byte[pixelLength];
        }

        float[] buffer = _inputBuffer;
        byte[] pixels = _pixelBuffer;
        BitmapData targetData = _targetBitmap.LockBits(
            new Rectangle(0, 0, inputWidth, inputHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = inputWidth * 4;
            if (targetData.Stride == rowBytes)
            {
                Marshal.Copy(targetData.Scan0, pixels, 0, pixelLength);
            }
            else
            {
                for (int y = 0; y < inputHeight; y++)
                {
                    Marshal.Copy(
                        IntPtr.Add(targetData.Scan0, y * targetData.Stride),
                        pixels,
                        y * rowBytes,
                        rowBytes);
                }
            }
        }
        finally
        {
            _targetBitmap.UnlockBits(targetData);
        }

        for (int y = 0; y < inputHeight; y++)
        {
            int rowOffset = y * inputWidth;
            int pixelOffset = y * inputWidth * 4;
            for (int x = 0; x < inputWidth; x++)
            {
                int p = pixelOffset + x * 4;
                int index = rowOffset + x;
                buffer[index] = pixels[p + 2] / 255f;          // R
                buffer[plane + index] = pixels[p + 1] / 255f;  // G
                buffer[plane * 2 + index] = pixels[p] / 255f;  // B
            }
        }

        if (buffer.Length != plane * 3)
        {
            throw new ElementDetectionException("检测预处理缓冲区尺寸异常。");
        }

        return buffer;
    }

    private List<RawDetection> ParseOutput(
        List<RawTensor> outputs, int inputWidth, int inputHeight, float confidence, out int rawCount)
    {
        if (outputs.Count == 0)
        {
            rawCount = 0;
            return new List<RawDetection>();
        }

        bool multiOutput = string.Equals(_config.OutputFormat, "yolov9_multi", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(_config.OutputFormat, "auto", StringComparison.OrdinalIgnoreCase) &&
             outputs.Count >= 2 && outputs.Count == _config.Strides.Length * 2);
        if (multiOutput)
        {
            return ParseYoloV9Multi(outputs, confidence, out rawCount);
        }

        ReadOnlyMemory<float> dataMemory = outputs[0].Data;
        ReadOnlySpan<float> data = dataMemory.Span;
        int[] dims = outputs[0].Dimensions;
        bool end2end = _config.NmsIncluded || string.Equals(_config.OutputFormat, "end2end", StringComparison.OrdinalIgnoreCase);
        var raw = new List<RawDetection>();
        rawCount = 0;

        if (dataMemory.Length == 0)
        {
            return raw;
        }

        if (end2end)
        {
            int cols = dims.Length >= 2 ? dims[^1] : 6;
            if (cols < 6 || data.Length % cols != 0)
            {
                throw new ElementDetectionException($"无法解析端到端检测输出形状 [{string.Join(",", dims)}]。");
            }

            int rows = data.Length / cols;
            for (int r = 0; r < rows; r++)
            {
                int o = r * cols;
                float score = data[o + 4];
                if (score < confidence)
                {
                    continue;
                }

                rawCount++;
                int classId = (int)Math.Round(data[o + 5]);
                float x1 = data[o], y1 = data[o + 1], x2 = data[o + 2], y2 = data[o + 3];
                if (x2 < x1) { (x1, x2) = (x2, x1); }
                if (y2 < y1) { (y1, y2) = (y2, y1); }
                raw.Add(new RawDetection { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Score = score, ClassId = classId });
            }

            return raw;
        }

        int channelCount;
        int anchorCount;
        bool channelsFirst;
        if (dims.Length == 3)
        {
            int a = dims[1];
            int b = dims[2];
            int expected = _config.ClassNames.Count > 0
                ? _config.ClassNames.Count + 4 + (_config.HasObjectness ? 1 : 0)
                : -1;
            if (expected > 0 && a == expected)
            {
                channelsFirst = true;
            }
            else if (expected > 0 && b == expected)
            {
                channelsFirst = false;
            }
            else if (a >= 4 && (b >= 100 || b > a))
            {
                channelsFirst = true;
            }
            else
            {
                channelsFirst = false;
            }

            channelCount = channelsFirst ? a : b;
            anchorCount = channelsFirst ? b : a;
        }
        else if (dims.Length == 2)
        {
            if (dims[0] <= 1000 && dims[1] >= 1000)
            {
                channelsFirst = true;
                channelCount = dims[0];
                anchorCount = dims[1];
            }
            else
            {
                channelsFirst = false;
                channelCount = dims[1];
                anchorCount = dims[0];
            }
        }
        else
        {
            throw new ElementDetectionException($"不支持的检测输出形状 [{string.Join(",", dims)}]。");
        }

        if (channelCount < 4 || anchorCount <= 0 || data.Length < channelCount * anchorCount)
        {
            throw new ElementDetectionException($"检测输出数据长度与形状不匹配：[{string.Join(",", dims)}]。");
        }

        bool hasObjectness = _config.HasObjectness ||
            (_config.ClassNames.Count > 0 && channelCount == _config.ClassNames.Count + 5 &&
             channelCount != _config.ClassNames.Count + 4);
        int classCount = _config.ClassNames.Count > 0
            ? _config.ClassNames.Count
            : Math.Max(1, channelCount - 4 - (hasObjectness ? 1 : 0));
        int classStart = hasObjectness ? 5 : 4;

        float ReadAttribute(int attribute, int anchor)
        {
            ReadOnlySpan<float> values = dataMemory.Span;
            return channelsFirst
                ? values[attribute * anchorCount + anchor]
                : values[anchor * channelCount + attribute];
        }

        for (int anchor = 0; anchor < anchorCount; anchor++)
        {
            float obj = hasObjectness ? ReadAttribute(4, anchor) : 1f;
            float bestScore = 0;
            int bestClass = -1;
            for (int c = 0; c < classCount; c++)
            {
                float s = obj * ReadAttribute(classStart + c, anchor);
                if (s > bestScore)
                {
                    bestScore = s;
                    bestClass = c;
                }
            }

            if (bestClass < 0 || bestScore < confidence)
            {
                continue;
            }

            rawCount++;
            float bx = ReadAttribute(0, anchor);
            float by = ReadAttribute(1, anchor);
            float bw = ReadAttribute(2, anchor);
            float bh = ReadAttribute(3, anchor);
            string boxFormat = (_config.BoxFormat ?? "xywh_pixels").ToLowerInvariant();
            if (boxFormat == "xywh_normalized")
            {
                bx *= inputWidth;
                by *= inputHeight;
                bw *= inputWidth;
                bh *= inputHeight;
                boxFormat = "xywh_pixels";
            }

            float x1, y1, x2, y2;
            if (boxFormat == "xyxy_pixels")
            {
                x1 = bx; y1 = by; x2 = bw; y2 = bh;
            }
            else if (boxFormat == "xyxy_normalized")
            {
                x1 = bx * inputWidth; y1 = by * inputHeight;
                x2 = bw * inputWidth; y2 = bh * inputHeight;
            }
            else // xywh_pixels
            {
                x1 = bx - bw / 2f;
                y1 = by - bh / 2f;
                x2 = bx + bw / 2f;
                y2 = by + bh / 2f;
            }

            raw.Add(new RawDetection { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Score = bestScore, ClassId = bestClass });
        }

        return raw;
    }

    private List<RawDetection> ParseYoloV9Multi(List<RawTensor> outputs, float confidence, out int rawCount)
    {
        int pairs = Math.Min(_config.Strides.Length, outputs.Count / 2);
        if (pairs <= 0)
        {
            throw new ElementDetectionException("YOLOv9 多输出模型至少需要 logits + distance 两个输出。");
        }

        var raw = new List<RawDetection>();
        rawCount = 0;
        for (int level = 0; level < pairs; level++)
        {
            RawTensor logits = outputs[level * 2];
            RawTensor distances = outputs[level * 2 + 1];
            int stride = Math.Max(1, _config.Strides[level]);
            if (logits.Dimensions.Length != 4 || distances.Dimensions.Length != 4)
            {
                throw new ElementDetectionException(
                    $"YOLOv9 多输出形状无效：logits=[{string.Join(",", logits.Dimensions)}]，" +
                    $"distance=[{string.Join(",", distances.Dimensions)}]。");
            }

            int channels = logits.Dimensions[1];
            int height = logits.Dimensions[2];
            int width = logits.Dimensions[3];
            int plane = height * width;
            ReadOnlySpan<float> logitsData = logits.Data.Span;
            ReadOnlySpan<float> distancesData = distances.Data.Span;
            if (channels <= 0 || plane <= 0 ||
                logitsData.Length < channels * plane ||
                distancesData.Length < 4 * plane)
            {
                throw new ElementDetectionException(
                    $"YOLOv9 多输出数据长度与形状不匹配：logits=[{string.Join(",", logits.Dimensions)}]，" +
                    $"distance=[{string.Join(",", distances.Dimensions)}]。");
            }

            for (int y = 0; y < height; y++)
            {
                float anchorY = (y + 0.5f) * stride;
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    int bestClass = 0;
                    float bestLogit = float.NegativeInfinity;
                    for (int c = 0; c < channels; c++)
                    {
                        float logit = logitsData[c * plane + index];
                        if (logit > bestLogit)
                        {
                            bestLogit = logit;
                            bestClass = c;
                        }
                    }

                    float score = 1f / (1f + MathF.Exp(-bestLogit));
                    if (score < confidence)
                    {
                        continue;
                    }

                    rawCount++;
                    float anchorX = (x + 0.5f) * stride;
                    float left = distancesData[index] * stride;
                    float top = distancesData[plane + index] * stride;
                    float right = distancesData[2 * plane + index] * stride;
                    float bottom = distancesData[3 * plane + index] * stride;
                    raw.Add(new RawDetection
                    {
                        X1 = anchorX - left,
                        Y1 = anchorY - top,
                        X2 = anchorX + right,
                        Y2 = anchorY + bottom,
                        Score = score,
                        ClassId = bestClass,
                    });
                }
            }
        }

        return raw;
    }

    private static List<RawDetection> ApplyNms(List<RawDetection> boxes, float iouThreshold, int maxDetections)
    {
        boxes.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<RawDetection>();
        foreach (RawDetection candidate in boxes)
        {
            if (kept.Count >= maxDetections)
            {
                break;
            }

            bool suppressed = false;
            foreach (RawDetection existing in kept)
            {
                if (existing.ClassId != candidate.ClassId)
                {
                    continue;
                }

                if (ComputeIoU(candidate, existing) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }

            if (!suppressed)
            {
                kept.Add(candidate);
            }
        }

        return kept;
    }

    private static double ComputeIoU(RawDetection a, RawDetection b)
    {
        double ix = Math.Max(0, Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1));
        double iy = Math.Max(0, Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1));
        double inter = ix * iy;
        double areaA = Math.Max(0, a.X2 - a.X1) * Math.Max(0, a.Y2 - a.Y1);
        double areaB = Math.Max(0, b.X2 - b.X1) * Math.Max(0, b.Y2 - b.Y1);
        double union = areaA + areaB - inter;
        return union <= 0 ? 0 : inter / union;
    }

    private List<DetectedElement> MapToElements(
        List<RawDetection> detections, FrameSnapshot frame, double scale, int padX, int padY)
    {
        var result = new List<DetectedElement>(detections.Count);
        int maxX = frame.X + frame.Width;
        int maxY = frame.Y + frame.Height;
        foreach (RawDetection d in detections)
        {
            double gx1 = (d.X1 - padX) / scale + frame.X;
            double gy1 = (d.Y1 - padY) / scale + frame.Y;
            double gx2 = (d.X2 - padX) / scale + frame.X;
            double gy2 = (d.Y2 - padY) / scale + frame.Y;
            int left = Math.Clamp((int)Math.Floor(gx1), frame.X, Math.Max(frame.X, maxX - 1));
            int top = Math.Clamp((int)Math.Floor(gy1), frame.Y, Math.Max(frame.Y, maxY - 1));
            int right = Math.Clamp((int)Math.Ceiling(gx2), Math.Min(maxX, left + 1), maxX);
            int bottom = Math.Clamp((int)Math.Ceiling(gy2), Math.Min(maxY, top + 1), maxY);
            int width = Math.Max(1, right - left);
            int height = Math.Max(1, bottom - top);
            string className = d.ClassId >= 0 && d.ClassId < _config.ClassNames.Count
                ? _config.ClassNames[d.ClassId]
                : $"class_{d.ClassId}";
            result.Add(new DetectedElement
            {
                Type = "icon",
                ClassName = className,
                Label = string.Empty,
                Text = string.Empty,
                Confidence = d.Score,
                X = left,
                Y = top,
                Width = width,
                Height = height,
                Right = left + width,
                Bottom = top + height,
                CenterX = left + width / 2,
                CenterY = top + height / 2,
            });
        }

        return result;
    }

    private static string ComputeModelHash(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant()[..12];
        }
        catch
        {
            return File.GetLastWriteTimeUtc(path).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        }
    }

    public void Dispose()
    {
        lock (_runLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _targetBitmap?.Dispose();
            _targetBitmap = null;
            _inputBuffer = null;
            _pixelBuffer = null;
            _session.Dispose();
        }
    }

    private sealed record RawTensor(ReadOnlyMemory<float> Data, int[] Dimensions);

    private sealed class RawDetection
    {
        public float X1 { get; init; }
        public float Y1 { get; init; }
        public float X2 { get; init; }
        public float Y2 { get; init; }
        public float Score { get; init; }
        public int ClassId { get; init; }
    }

    private sealed class ModelConfig
    {
        public List<string> ClassNames { get; private set; } = new();
        public bool HasObjectness { get; private set; }
        public string OutputFormat { get; private set; } = "auto";
        public string BoxFormat { get; private set; } = "xywh_pixels";
        public bool NmsIncluded { get; private set; }
        public int InputSize { get; private set; } = 640;
        public int[] Strides { get; private set; } = { 8, 16, 32 };
        public string? Version { get; private set; }

        public static ModelConfig Load(string sidecarPath, string modelPath)
        {
            var config = new ModelConfig();
            if (File.Exists(sidecarPath))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sidecarPath));
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("classNames", out JsonElement names) ||
                        root.TryGetProperty("names", out names))
                    {
                        config.ClassNames = ParseClassNames(names);
                    }

                    if (root.TryGetProperty("hasObjectness", out JsonElement obj) && obj.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        config.HasObjectness = obj.GetBoolean();
                    }

                    if (root.TryGetProperty("outputFormat", out JsonElement fmt) && fmt.ValueKind == JsonValueKind.String)
                    {
                        config.OutputFormat = fmt.GetString() ?? "auto";
                    }

                    if (root.TryGetProperty("boxFormat", out JsonElement boxFmt) && boxFmt.ValueKind == JsonValueKind.String)
                    {
                        config.BoxFormat = boxFmt.GetString() ?? "xywh_pixels";
                    }

                    if (root.TryGetProperty("nmsIncluded", out JsonElement nms) && nms.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        config.NmsIncluded = nms.GetBoolean();
                    }

                    if (root.TryGetProperty("inputSize", out JsonElement size) && size.TryGetInt32(out int parsedSize))
                    {
                        config.InputSize = parsedSize;
                    }

                    if (root.TryGetProperty("strides", out JsonElement strides) && strides.ValueKind == JsonValueKind.Array)
                    {
                        var parsed = new List<int>();
                        foreach (JsonElement item in strides.EnumerateArray())
                        {
                            if (item.TryGetInt32(out int s) && s > 0)
                            {
                                parsed.Add(s);
                            }
                        }

                        if (parsed.Count > 0)
                        {
                            config.Strides = parsed.ToArray();
                        }
                    }
                    else if (root.TryGetProperty("stride", out JsonElement stride) && stride.TryGetInt32(out int parsedStride))
                    {
                        config.Strides = new[] { Math.Max(1, parsedStride) };
                    }

                    if (root.TryGetProperty("version", out JsonElement version) && version.ValueKind == JsonValueKind.String)
                    {
                        config.Version = version.GetString();
                    }
                }
                catch (Exception ex)
                {
                    throw new ElementDetectionException($"无法读取模型配置 {Path.GetFileName(sidecarPath)}：{ex.Message}");
                }
            }

            if (config.ClassNames.Count == 0 && File.Exists(modelPath))
            {
                config.ClassNames = new List<string>();
            }

            return config;
        }

        private static List<string> ParseClassNames(JsonElement element)
        {
            var names = new List<string>();
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    names.Add(item.ToString());
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                var indexed = new SortedDictionary<int, string>();
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (int.TryParse(prop.Name, out int index))
                    {
                        indexed[index] = prop.Value.ToString();
                    }
                }

                names.AddRange(indexed.Values);
            }

            return names;
        }
    }
}

public sealed class IconDetectionOutput
{
    public required List<DetectedElement> Detections { get; init; }
    public required string ModelName { get; init; }
    public required string ModelVersion { get; init; }
    public required ElementDetectionProcessing Processing { get; init; }
}
