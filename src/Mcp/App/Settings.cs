using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LingoControl.Core;

namespace LingoControl.App;

/// <summary>
/// Settings shared with the Lingo configuration. Unknown fields from a legacy
/// settings.json are ignored.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Optional path to the ONNX icon detection model (empty = search Models folders).</summary>
    public string ElementModelPath { get; set; } = string.Empty;

    /// <summary>
    /// Whether icon/UI element inference should use the DirectML (GPU) backend when available.
    /// Enabled by default; the DirectML runtime still falls back to CPU automatically on failure.
    /// </summary>
    public bool UseDirectML { get; set; } = true;

    /// <summary>Element detection backend: auto, cpu or directml (legacy/advanced override).</summary>
    public string ElementDetectionBackend { get; set; } = "auto";

    public double ElementConfidenceThreshold { get; set; } = 0.25;

    public double ElementNmsIouThreshold { get; set; } = 0.45;

    public int ElementMaxDetections { get; set; } = 100;

    /// <summary>Preferred stride-aligned square input size for dynamic ONNX models.</summary>
    public int ElementInputSize { get; set; } = 640;

    public bool ElementCacheEnabled { get; set; } = true;

    /// <summary>
    /// Optional element cache directory (empty = shared data-directory lingo.db).
    /// Relative paths are resolved against the application data directory.
    /// </summary>
    public string ElementCacheDirectory { get; set; } = string.Empty;

    public int ElementCacheMaxFiles { get; set; } = ElementDetectionService.DefaultElementCacheMaxFiles;

    public bool OcrCacheEnabled { get; set; } = true;

    public int OcrCacheMaxFiles { get; set; } = OcrService.DefaultOcrCacheMaxFiles;

    /// <summary>
    /// PP-OCR model tier: small (PP-OCRv6 small, default), mobile (PP-OCRv5 mobile)
    /// or server (PP-OCRv5 server, high precision).
    /// </summary>
    public string OcrModelTier { get; set; } = OcrService.DefaultModelTier;

    /// <summary>Optional directory containing PP-OCR ONNX models (empty = search Models\ocr folders).</summary>
    public string OcrModelDirectory { get; set; } = string.Empty;

    /// <summary>Default OCR language tag; PP-OCR ch models support zh + en, empty/auto = auto detect.</summary>
    public string OcrDefaultLanguage { get; set; } = string.Empty;

    /// <summary>
    /// Idle minutes before cached ONNX Runtime model sessions are released after the last
    /// inference call. Default 60 minutes; 0 means keep model sessions cached forever.
    /// </summary>
    public int InferenceCacheIdleMinutes { get; set; } = OnnxInferenceRuntime.DefaultIdleMinutes;

    /// <summary>Optional allow-list of directories for the file action. Empty means user directories excluding protected system paths.</summary>
    public List<string> FileRoots { get; set; } = new();

    public AppSettings Clone()
    {
        return (AppSettings)MemberwiseClone();
    }
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    /// <summary>Pretty-printing options for user-facing JSON editing (tolerant of comments/trailing commas).</summary>
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
