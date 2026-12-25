namespace LingoControl.Core;

/// <summary>One local image buffer passed to the OCR and element detection services.</summary>
public sealed record FrameSnapshot
{
    public required byte[] Png { get; init; }

    /// <summary>Raw BGRX pixels of this snapshot (exactly Width × Height, 4 bytes per pixel).</summary>
    public required byte[] Bgra { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int FullWidth { get; init; }
    public required int FullHeight { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required long FrameSequence { get; init; }
    public required bool Fresh { get; init; }
    public required DateTime CapturedAt { get; init; }

    /// <summary>Screen capture metadata when this frame came from the live desktop.</summary>
    public ScreenshotInfo? Screenshot { get; init; }
}

/// <summary>Describes the screen area captured for a screenshot-based recognition request.</summary>
public sealed record ScreenshotInfo
{
    public required string Selection { get; init; }
    public required int ScreenIndex { get; init; }
    public required string DeviceName { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long CaptureMs { get; init; }
}

public sealed class LingoException : Exception
{
    public LingoException(string message) : base(message)
    {
    }

    public LingoException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
