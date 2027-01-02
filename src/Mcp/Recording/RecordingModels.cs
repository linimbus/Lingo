using System.Text.Json.Nodes;
using LingoControl.App;

namespace LingoMcp;

/// <summary>Options accepted when starting an operation recording session.</summary>
public sealed class RecordingStartOptions
{
    public string? Title { get; set; }

    public bool CaptureScreenshots { get; set; } = true;

    public int ScreenshotIntervalMs { get; set; } = 1000;

    public bool CaptureMouseMoves { get; set; } = true;

    public int MouseMoveIntervalMs { get; set; } = 100;

    public int MaxDurationSeconds { get; set; } = 0;

    /// <summary>Also record input injected by automation (default false, only real user input is recorded).</summary>
    public bool CaptureInjected { get; set; } = false;

    public RecordingStartOptions Normalize()
    {
        return new RecordingStartOptions
        {
            Title = string.IsNullOrWhiteSpace(Title) ? null : Title.Trim(),
            CaptureScreenshots = CaptureScreenshots,
            ScreenshotIntervalMs = Math.Clamp(ScreenshotIntervalMs, 200, 60_000),
            CaptureMouseMoves = CaptureMouseMoves,
            MouseMoveIntervalMs = Math.Clamp(MouseMoveIntervalMs, 50, 5000),
            MaxDurationSeconds = Math.Clamp(MaxDurationSeconds, 0, 7200),
            CaptureInjected = CaptureInjected,
        };
    }
}

/// <summary>Domain error raised by the recording subsystem; Code is exposed through MCP tool errors.</summary>
public sealed class RecordingException : Exception
{
    public RecordingException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>Immutable snapshot of the active recording session used by capture/analyse helpers.</summary>
internal sealed record RecordingSessionContext
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string DataDirectory { get; init; }
    public required string DatabasePath { get; init; }
    public required string SessionDirectory { get; init; }
    public required string FramesDirectory { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required long StartTick { get; init; }
    public required RecordingStartOptions Options { get; init; }
    public required AppSettings EffectiveSettings { get; init; }
    public required JsonObject VirtualScreen { get; init; }
    public required JsonArray Screens { get; init; }
    public string StartedAtText => StartedAt.ToString("o");
    public string? StoppedAtText { get; set; }
    public long DurationMs { get; set; }
    public string? StopReason { get; set; }
}

/// <summary>One raw input event captured by the low-level hooks/worker and persisted per session.</summary>
internal sealed class RecordedEvent
{
    public int Seq { get; set; }
    public long TimeMs { get; set; }
    public string At { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public string? Button { get; set; }
    public int? WheelDelta { get; set; }
    public bool? Horizontal { get; set; }
    public string? Key { get; set; }
    public int? VirtualKey { get; set; }
    public int? ScanCode { get; set; }
    public string? Text { get; set; }
    public string[]? Modifiers { get; set; }
    public bool IsModifier { get; set; }
    public string? FrameId { get; set; }
    public WindowSnapshot? Window { get; set; }
}

internal sealed class WindowSnapshot
{
    public long Hwnd { get; set; }
    public string? Title { get; set; }
    public string? ProcessName { get; set; }
    public string? ClassName { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

internal sealed class FrameMeta
{
    public required string Id { get; init; }
    public required int Seq { get; init; }
    public required long TimeMs { get; init; }
    public required string At { get; init; }
    public required string Trigger { get; init; }
    public required string File { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int OriginX { get; init; }
    public required int OriginY { get; init; }
}

internal sealed class CaptureResult
{
    public required List<RecordedEvent> Events { get; init; }
    public required List<FrameMeta> Frames { get; init; }
    public int FrameErrors { get; init; }
    public string? FrameError { get; init; }
    public string? DatabaseError { get; init; }
}

internal sealed class AnalysisOutput
{
    public required JsonObject Record { get; init; }
    public required JsonObject Summary { get; init; }
    public required string Status { get; init; }
    public string? Error { get; init; }
    public int ActionCount { get; init; }
}

public sealed record RecorderStatusSnapshot
{
    public required string Phase { get; init; }
    public string? SessionId { get; init; }
    public string? Title { get; init; }
    public string? StartedAt { get; init; }
    public long ElapsedMs { get; init; }
    public int EventCount { get; init; }
    public int FrameCount { get; init; }
    public string? AnalysisStage { get; init; }
    public int AnalysisCompleted { get; init; }
    public int AnalysisTotal { get; init; }
    public string? LastSessionId { get; init; }
    public string? LastStatus { get; init; }
    public string? LastError { get; init; }
    public bool CanStart { get; init; }
    public bool CanStop { get; init; }
}

/// <summary>Thread-safe progress shared between the analyser and status pollers.</summary>
internal sealed class AnalysisProgress
{
    private volatile int _completed;
    private volatile int _total;
    private volatile string _stage = "starting";

    public int Completed
    {
        get => _completed;
        set => _completed = value;
    }

    public int Total
    {
        get => _total;
        set => _total = value;
    }

    public string Stage
    {
        get => _stage;
        set => _stage = value;
    }
}
