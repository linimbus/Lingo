using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;

namespace LingoMcp;

/// <summary>
/// Post-stop analysis: derives a chronological action timeline from raw input events,
/// detects elements and OCR text on cropped key regions and assembles the structured record.
/// </summary>
internal sealed class RecordingAnalyzer
{
    private const int MaxAnalyzedRegions = 200;
    private const int MaxRegionErrors = 50;
    private const int MaxOcrLinesPerRegion = 200;
    private const int MaxElementsPerRegion = 120;

    private readonly RecordingSessionContext _session;
    private readonly CaptureResult _capture;
    private readonly AnalysisProgress _progress;
    private readonly Dictionary<string, FrameMeta> _frameById;
    private readonly List<string> _errors = new();

    public RecordingAnalyzer(RecordingSessionContext session, CaptureResult capture, AnalysisProgress progress)
    {
        _session = session;
        _capture = capture;
        _progress = progress;
        _frameById = capture.Frames.ToDictionary(frame => frame.Id, StringComparer.Ordinal);
    }

    public async Task<AnalysisOutput> AnalyzeAsync(DateTimeOffset analysisStartedAt, CancellationToken ct)
    {
        long analysisStartedTick = Environment.TickCount64;
        _progress.Stage = "deriving_timeline";
        List<ActionDraft> actions = DeriveActions();
        foreach (ActionDraft action in actions)
        {
            (action.FocusX, action.FocusY) = action.FocusPoint();
        }

        int actionsWithoutRegion = 0;
        List<RegionPlan> plans = BuildRegionPlans(actions, ref actionsWithoutRegion);

        AppSettings settings = _session.EffectiveSettings.Clone();
        // Recording analysis is one-shot; persistent cache lookups add little value and can
        // write into a different data-directory database than the recording session.
        settings.OcrCacheEnabled = false;
        settings.ElementCacheEnabled = false;

        bool ocrAvailable = false;
        string? ocrError = null;
        try
        {
            OcrService.ResolveModelFiles(settings);
            ocrAvailable = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ocrError = ex.Message;
        }

        bool elementsAvailable = false;
        string? elementsError = null;
        try
        {
            string path = ElementDetectionService.ResolveModelPath(settings.ElementModelPath);
            elementsAvailable = !string.IsNullOrWhiteSpace(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            elementsError = ex.Message;
        }

        if (plans.Count > 0)
        {
            if (!ocrAvailable)
            {
                AddError("OCR 不可用：" + (ocrError ?? "模型文件缺失"));
            }

            if (!elementsAvailable)
            {
                AddError("元素识别不可用：" + (elementsError ?? "模型文件缺失"));
            }
        }

        _progress.Total = plans.Count;
        _progress.Completed = 0;
        _progress.Stage = "analyzing_key_regions";

        var regionResults = new Dictionary<string, RegionPlanResult>(StringComparer.Ordinal);
        var regionsArray = new JsonArray();
        bool cancelled = false;
        string? language = string.IsNullOrWhiteSpace(settings.OcrDefaultLanguage)
            ? null
            : settings.OcrDefaultLanguage.Trim();

        ElementDetectionService? elementService = null;
        try
        {
            if (elementsAvailable)
            {
                try
                {
                    elementService = new ElementDetectionService();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AddError("初始化元素识别失败：" + ex.Message);
                }
            }

            for (int index = 0; index < plans.Count; index++)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                RegionPlan plan = plans[index];
                _progress.Stage = string.Format(
                    CultureInfo.InvariantCulture,
                    "analyzing_key_region {0}/{1}",
                    index + 1,
                    plans.Count);
                var result = new RegionPlanResult { Plan = plan };
                string? regionError = null;
                var regionErrors = new List<string>();

                if (!ocrAvailable)
                {
                    regionErrors.Add("OCR 模型不可用");
                }

                if (!elementsAvailable)
                {
                    regionErrors.Add("元素识别模型不可用");
                }

                FrameSnapshot? frame = LoadCrop(plan, out string? loadError);
                if (frame is null)
                {
                    regionError = loadError ?? "关键区域截图读取失败";
                    AddError(regionError);
                    regionErrors.Add(regionError);
                }
                else
                {
                    OcrResultData? ocr = null;
                    if (ocrAvailable)
                    {
                        try
                        {
                            ocr = await OcrService.RecognizeAsync("recording", frame, language, settings, ct)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            cancelled = true;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            regionError = "关键区域 OCR 失败：" + ex.Message;
                            AddError(regionError);
                            regionErrors.Add(regionError);
                        }
                    }

                    if (cancelled)
                    {
                        break;
                    }

                    ElementDetectionData? elements = null;
                    if (elementsAvailable && elementService is not null)
                    {
                        try
                        {
                            elements = await elementService.DetectAsync(
                                "recording", frame, settings, ocr, null, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            cancelled = true;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            string elementMessage = "关键区域元素识别失败：" + ex.Message;
                            regionError = regionError is null ? elementMessage : regionError + "；" + elementMessage;
                            AddError(elementMessage);
                            regionErrors.Add(elementMessage);
                        }
                    }

                    if (cancelled)
                    {
                        break;
                    }

                    BuildRegionNode(result, frame, ocr, elements, regionErrors);
                    result.Error = regionError;
                }

                if (result.Node.Count == 0)
                {
                    var failedNode = new JsonObject
                    {
                        ["id"] = plan.Id,
                        ["frameId"] = plan.Frame.Id,
                        ["screenshot"] = plan.Frame.File,
                        ["roi"] = RegionNode(plan.ScreenX, plan.ScreenY, plan.RoiW, plan.RoiH),
                        ["timeMs"] = plan.Frame.TimeMs,
                    };
                    if (regionErrors.Count > 0)
                    {
                        failedNode["error"] = string.Join("；", regionErrors);
                    }

                    result.Node = failedNode;
                }
                else if (regionErrors.Count > 0 && result.Node["error"] is null)
                {
                    result.Node["error"] = string.Join("；", regionErrors);
                }

                regionResults[plan.Id] = result;
                regionsArray.Add(result.Node);
                _progress.Completed = index + 1;
            }
        }
        finally
        {
            elementService?.Dispose();
        }

        _progress.Stage = "finalizing";
        int regionsAnalyzed = regionResults.Count;
        bool hasErrors = cancelled || _errors.Count > 0;
        string status = hasErrors ? "completed_with_errors" : "completed";
        string? recordError = cancelled
            ? "分析已取消"
            : hasErrors ? _errors.FirstOrDefault() : null;

        var timelineArray = new JsonArray();
        int seq = 0;
        foreach (ActionDraft action in actions)
        {
            timelineArray.Add(BuildActionNode(++seq, action, regionResults));
        }

        JsonObject summary = BuildSummary(actions, plans, regionsAnalyzed, actionsWithoutRegion, ocrAvailable, elementsAvailable);
        JsonObject analysis = BuildAnalysisNode(
            analysisStartedAt, analysisStartedTick, plans, regionsAnalyzed, actionsWithoutRegion,
            cancelled, ocrAvailable, ocrError, elementsAvailable, elementsError);
        JsonObject captureNode = new()
        {
            ["screenshots"] = _session.Options.CaptureScreenshots,
            ["screenshotIntervalMs"] = _session.Options.ScreenshotIntervalMs,
            ["mouseMoveIntervalMs"] = _session.Options.MouseMoveIntervalMs,
            ["captureMouseMoves"] = _session.Options.CaptureMouseMoves,
            ["captureInjected"] = _session.Options.CaptureInjected,
            ["frameCount"] = _capture.Frames.Count,
            ["frameErrors"] = _capture.FrameErrors,
        };
        if (!string.IsNullOrWhiteSpace(_capture.FrameError))
        {
            captureNode["frameError"] = _capture.FrameError;
        }

        if (!string.IsNullOrWhiteSpace(_capture.DatabaseError))
        {
            captureNode["databaseError"] = _capture.DatabaseError;
        }

        var framesArray = new JsonArray();
        foreach (FrameMeta frame in _capture.Frames)
        {
            framesArray.Add(new JsonObject
            {
                ["id"] = frame.Id,
                ["seq"] = frame.Seq,
                ["timeMs"] = frame.TimeMs,
                ["at"] = frame.At,
                ["file"] = frame.File,
                ["width"] = frame.Width,
                ["height"] = frame.Height,
                ["origin"] = new JsonObject { ["x"] = frame.OriginX, ["y"] = frame.OriginY },
                ["trigger"] = frame.Trigger,
            });
        }

        var record = new JsonObject
        {
            ["id"] = _session.Id,
            ["title"] = _session.Title,
            ["status"] = status,
            ["startedAt"] = _session.StartedAtText,
            ["stoppedAt"] = _session.StoppedAtText,
            ["durationMs"] = _session.DurationMs,
            ["stopReason"] = _session.StopReason,
            ["coordinateSpace"] = "screen-pixels",
            ["virtualScreen"] = _session.VirtualScreen.DeepClone(),
            ["screens"] = _session.Screens.DeepClone(),
            ["capture"] = captureNode,
            ["summary"] = summary.DeepClone(),
            ["analysis"] = analysis,
            ["frames"] = framesArray,
            ["keyRegions"] = regionsArray,
            ["timeline"] = timelineArray,
        };
        if (recordError is not null)
        {
            record["error"] = recordError;
        }

        return new AnalysisOutput
        {
            Record = record,
            Summary = summary,
            Status = status,
            Error = recordError,
            ActionCount = actions.Count,
        };
    }

    // ---------------------------------------------------------------------
    // Timeline derivation
    // ---------------------------------------------------------------------

    private sealed class ActionDraft
    {
        public string Action { get; set; } = string.Empty;
        public long TimeMs { get; set; }
        public long EndTimeMs { get; set; }
        public long DurationMs => Math.Max(0, EndTimeMs - TimeMs);
        public int X { get; set; }
        public int Y { get; set; }
        public int? ToX { get; set; }
        public int? ToY { get; set; }
        public string? Button { get; set; }
        public int ClickCount { get; set; } = 1;
        public int? WheelDelta { get; set; }
        public bool Horizontal { get; set; }
        public string? Text { get; set; }
        public string? Key { get; set; }
        public string[]? Modifiers { get; set; }
        public string? FrameId { get; set; }
        public FrameMeta? Frame { get; set; }
        public WindowSnapshot? Window { get; set; }
        public RegionPlan? Region { get; set; }
        public int FocusX { get; set; }
        public int FocusY { get; set; }

        public (int X, int Y) FocusPoint()
        {
            if (Action == "drag" && ToX.HasValue && ToY.HasValue)
            {
                return ((X + ToX.Value) / 2, (Y + ToY.Value) / 2);
            }

            if (Action is "type" or "key" && Window is { Width: > 0, Height: > 0 } window)
            {
                bool inside = X >= window.X && X < window.X + window.Width &&
                              Y >= window.Y && Y < window.Y + window.Height;
                if (!inside)
                {
                    return (window.X + window.Width / 2, window.Y + window.Height / 2);
                }
            }

            return (X, Y);
        }
    }

    private List<ActionDraft> DeriveActions()
    {
        var list = new List<ActionDraft>();
        ActionDraft? pendingType = null;
        ActionDraft? pendingScroll = null;
        ActionDraft? lastClick = null;
        long lastClickUpMs = long.MinValue;
        int lastClickX = 0;
        int lastClickY = 0;

        bool downActive = false;
        int downX = 0;
        int downY = 0;
        long downTime = 0;
        string? downButton = null;
        double downMaxDistance = 0;
        WindowSnapshot? downWindow = null;
        string? downFrameId = null;

        void FlushType()
        {
            if (pendingType is not null)
            {
                list.Add(pendingType);
                pendingType = null;
            }
        }

        void FlushScroll()
        {
            if (pendingScroll is not null)
            {
                list.Add(pendingScroll);
                pendingScroll = null;
            }
        }

        foreach (RecordedEvent evt in _capture.Events)
        {
            switch (evt.Kind)
            {
                case "mouse.move":
                    if (downActive)
                    {
                        double dx = evt.X - downX;
                        double dy = evt.Y - downY;
                        downMaxDistance = Math.Max(downMaxDistance, Math.Sqrt(dx * dx + dy * dy));
                    }

                    break;

                case "mouse.down":
                    FlushType();
                    FlushScroll();
                    downActive = true;
                    downX = evt.X;
                    downY = evt.Y;
                    downTime = evt.TimeMs;
                    downButton = evt.Button ?? "left";
                    downMaxDistance = 0;
                    downWindow = evt.Window;
                    downFrameId = evt.FrameId;
                    break;

                case "mouse.up":
                    FlushType();
                    FlushScroll();
                    if (!downActive ||
                        (downButton is not null && evt.Button is not null &&
                         !string.Equals(downButton, evt.Button, StringComparison.OrdinalIgnoreCase)))
                    {
                        downActive = false;
                        break;
                    }

                    {
                        double dx = evt.X - downX;
                        double dy = evt.Y - downY;
                        double distance = Math.Sqrt(dx * dx + dy * dy);
                        double maxDistance = Math.Max(downMaxDistance, distance);
                        string upButton = evt.Button ?? downButton ?? "left";
                        if (maxDistance >= 8)
                        {
                            list.Add(new ActionDraft
                            {
                                Action = "drag",
                                TimeMs = downTime,
                                EndTimeMs = evt.TimeMs,
                                X = downX,
                                Y = downY,
                                ToX = evt.X,
                                ToY = evt.Y,
                                Button = upButton,
                                FrameId = evt.FrameId ?? downFrameId,
                                Window = evt.Window ?? downWindow,
                            });
                            lastClick = null;
                        }
                        else
                        {
                            bool isDouble = lastClick is not null &&
                                            string.Equals(lastClick.Button, upButton, StringComparison.OrdinalIgnoreCase) &&
                                            evt.TimeMs - lastClickUpMs <= 500 &&
                                            Math.Abs(evt.X - lastClickX) <= 6 &&
                                            Math.Abs(evt.Y - lastClickY) <= 6;
                            if (isDouble && lastClick is not null)
                            {
                                lastClick.ClickCount++;
                                lastClick.EndTimeMs = evt.TimeMs;
                                if (evt.FrameId is not null)
                                {
                                    lastClick.FrameId = evt.FrameId;
                                }

                                if (evt.Window is not null)
                                {
                                    lastClick.Window = evt.Window;
                                }
                            }
                            else
                            {
                                var click = new ActionDraft
                                {
                                    Action = "click",
                                    TimeMs = downTime,
                                    EndTimeMs = evt.TimeMs,
                                    X = downX,
                                    Y = downY,
                                    Button = upButton,
                                    ClickCount = 1,
                                    FrameId = evt.FrameId ?? downFrameId,
                                    Window = evt.Window ?? downWindow,
                                };
                                list.Add(click);
                                lastClick = click;
                            }

                            lastClickUpMs = evt.TimeMs;
                            lastClickX = evt.X;
                            lastClickY = evt.Y;
                        }
                    }

                    downActive = false;
                    break;

                case "mouse.wheel":
                    FlushType();
                    {
                        int delta = evt.WheelDelta ?? 0;
                        if (delta == 0)
                        {
                            break;
                        }

                        bool horizontal = evt.Horizontal ?? false;
                        if (pendingScroll is not null &&
                            pendingScroll.Horizontal == horizontal &&
                            evt.TimeMs - pendingScroll.EndTimeMs <= 500 &&
                            Math.Abs(evt.X - pendingScroll.X) <= 40 &&
                            Math.Abs(evt.Y - pendingScroll.Y) <= 40)
                        {
                            pendingScroll.WheelDelta = (pendingScroll.WheelDelta ?? 0) + delta;
                            pendingScroll.EndTimeMs = evt.TimeMs;
                            if (evt.FrameId is not null)
                            {
                                pendingScroll.FrameId = evt.FrameId;
                            }

                            if (evt.Window is not null)
                            {
                                pendingScroll.Window = evt.Window;
                            }
                        }
                        else
                        {
                            FlushScroll();
                            pendingScroll = new ActionDraft
                            {
                                Action = "scroll",
                                TimeMs = evt.TimeMs,
                                EndTimeMs = evt.TimeMs,
                                X = evt.X,
                                Y = evt.Y,
                                WheelDelta = delta,
                                Horizontal = horizontal,
                                FrameId = evt.FrameId,
                                Window = evt.Window,
                            };
                            lastClick = null;
                        }
                    }

                    break;

                case "key.down":
                    if (evt.IsModifier)
                    {
                        break;
                    }

                    {
                        bool ctrlOrAlt = evt.Modifiers is not null &&
                                         (evt.Modifiers.Contains("ctrl") || evt.Modifiers.Contains("alt"));
                        bool printable = !ctrlOrAlt && !string.IsNullOrEmpty(evt.Text);
                        if (printable)
                        {
                            FlushScroll();
                            lastClick = null;
                            if (pendingType is not null &&
                                evt.TimeMs - pendingType.EndTimeMs <= 1500 &&
                                SameWindow(pendingType.Window, evt.Window))
                            {
                                pendingType.Text = (pendingType.Text ?? string.Empty) + evt.Text;
                                pendingType.EndTimeMs = evt.TimeMs;
                                if (evt.FrameId is not null)
                                {
                                    pendingType.FrameId = evt.FrameId;
                                }

                                if (pendingType.Window is null && evt.Window is not null)
                                {
                                    pendingType.Window = evt.Window;
                                }
                            }
                            else
                            {
                                FlushType();
                                pendingType = new ActionDraft
                                {
                                    Action = "type",
                                    TimeMs = evt.TimeMs,
                                    EndTimeMs = evt.TimeMs,
                                    X = evt.X,
                                    Y = evt.Y,
                                    Text = evt.Text,
                                    FrameId = evt.FrameId,
                                    Window = evt.Window,
                                };
                            }
                        }
                        else
                        {
                            FlushType();
                            FlushScroll();
                            lastClick = null;
                            list.Add(new ActionDraft
                            {
                                Action = "key",
                                TimeMs = evt.TimeMs,
                                EndTimeMs = evt.TimeMs,
                                X = evt.X,
                                Y = evt.Y,
                                Key = ComposeKey(evt.Key, evt.Modifiers),
                                Modifiers = evt.Modifiers,
                                FrameId = evt.FrameId,
                                Window = evt.Window,
                            });
                        }
                    }

                    break;
            }
        }

        FlushType();
        FlushScroll();
        return list;
    }

    private static bool SameWindow(WindowSnapshot? left, WindowSnapshot? right)
    {
        if (left is null || right is null)
        {
            return true;
        }

        return left.Hwnd == right.Hwnd;
    }

    private static string ComposeKey(string? key, string[]? modifiers)
    {
        string baseKey = string.IsNullOrWhiteSpace(key) ? "?" : key.Trim();
        if (modifiers is null || modifiers.Length == 0)
        {
            return baseKey;
        }

        var parts = new List<string>(5);
        if (modifiers.Any(m => string.Equals(m, "ctrl", StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add("Ctrl");
        }

        if (modifiers.Any(m => string.Equals(m, "shift", StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add("Shift");
        }

        if (modifiers.Any(m => string.Equals(m, "alt", StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add("Alt");
        }

        if (modifiers.Any(m => string.Equals(m, "win", StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add("Win");
        }

        parts.Add(baseKey);
        return string.Join("+", parts);
    }

    // ---------------------------------------------------------------------
    // Region planning and analysis
    // ---------------------------------------------------------------------

    private sealed class RegionPlan
    {
        public string Id { get; init; } = string.Empty;
        public string Key { get; init; } = string.Empty;
        public required FrameMeta Frame { get; init; }
        public int RoiX { get; init; }
        public int RoiY { get; init; }
        public int RoiW { get; init; }
        public int RoiH { get; init; }
        public int ScreenX => RoiX + Frame.OriginX;
        public int ScreenY => RoiY + Frame.OriginY;
    }

    private sealed class RegionPlanResult
    {
        public required RegionPlan Plan { get; init; }
        public JsonObject Node { get; set; } = new();
        public List<TargetCandidate> Elements { get; } = new();
        public List<TargetCandidate> OcrLines { get; } = new();
        public string? Error { get; set; }
    }

    private sealed class TargetCandidate
    {
        public required string Kind { get; init; }
        public string Label { get; init; } = string.Empty;
        public string Text { get; init; } = string.Empty;
        public string? Type { get; init; }
        public string? ClassName { get; init; }
        public double? Confidence { get; init; }
        public int X { get; init; }
        public int Y { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int CenterX { get; init; }
        public int CenterY { get; init; }
        public double Distance { get; set; }

        public JsonObject ToJson()
        {
            var node = new JsonObject
            {
                ["kind"] = Kind,
                ["label"] = Label,
                ["text"] = Text,
                ["x"] = X,
                ["y"] = Y,
                ["width"] = Width,
                ["height"] = Height,
                ["centerX"] = CenterX,
                ["centerY"] = CenterY,
                ["distance"] = Math.Round(Distance, 1),
            };
            if (!string.IsNullOrWhiteSpace(Type))
            {
                node["type"] = Type;
            }

            if (!string.IsNullOrWhiteSpace(ClassName))
            {
                node["className"] = ClassName;
            }

            if (Confidence.HasValue)
            {
                node["confidence"] = Math.Round(Confidence.Value, 3);
            }

            return node;
        }
    }

    private List<RegionPlan> BuildRegionPlans(List<ActionDraft> actions, ref int actionsWithoutRegion)
    {
        var plans = new List<RegionPlan>();
        var planByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ActionDraft action in actions)
        {
            FrameMeta? frame = ResolveFrame(action.FrameId, action.TimeMs);
            if (frame is null || frame.Width <= 0 || frame.Height <= 0)
            {
                actionsWithoutRegion++;
                continue;
            }

            action.Frame = frame;
            bool keyboard = action.Action is "type" or "key";
            int width = Math.Min(keyboard ? 440 : 360, frame.Width);
            int height = Math.Min(keyboard ? 240 : 220, frame.Height);
            if (width <= 0 || height <= 0)
            {
                actionsWithoutRegion++;
                continue;
            }

            int imageX = action.FocusX - frame.OriginX;
            int imageY = action.FocusY - frame.OriginY;
            int roiX = Math.Clamp(imageX - width / 2, 0, Math.Max(0, frame.Width - width));
            int roiY = Math.Clamp(imageY - height / 2, 0, Math.Max(0, frame.Height - height));
            string key = frame.Id + ":" + roiX.ToString(CultureInfo.InvariantCulture) + ":" +
                         roiY.ToString(CultureInfo.InvariantCulture) + ":" +
                         width.ToString(CultureInfo.InvariantCulture) + ":" +
                         height.ToString(CultureInfo.InvariantCulture);
            if (!planByKey.TryGetValue(key, out int planIndex))
            {
                if (plans.Count >= MaxAnalyzedRegions)
                {
                    actionsWithoutRegion++;
                    continue;
                }

                planIndex = plans.Count;
                var plan = new RegionPlan
                {
                    Id = "kr_" + (planIndex + 1).ToString(CultureInfo.InvariantCulture),
                    Key = key,
                    Frame = frame,
                    RoiX = roiX,
                    RoiY = roiY,
                    RoiW = width,
                    RoiH = height,
                };
                plans.Add(plan);
                planByKey[key] = planIndex;
            }

            action.Region = plans[planIndex];
        }

        return plans;
    }

    private FrameMeta? ResolveFrame(string? frameId, long timeMs)
    {
        if (!string.IsNullOrWhiteSpace(frameId) && _frameById.TryGetValue(frameId, out FrameMeta? exact))
        {
            return exact;
        }

        FrameMeta? nearest = null;
        long best = long.MaxValue;
        foreach (FrameMeta frame in _capture.Frames)
        {
            long diff = Math.Abs(frame.TimeMs - timeMs);
            if (diff < best)
            {
                best = diff;
                nearest = frame;
            }
        }

        return nearest;
    }

    private FrameSnapshot? LoadCrop(RegionPlan plan, out string? error)
    {
        error = null;
        string path = Path.Combine(
            _session.SessionDirectory,
            plan.Frame.File.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            error = "截图文件不存在：" + plan.Frame.File;
            return null;
        }

        try
        {
            using var source = new Bitmap(path);
            int width = source.Width;
            int height = source.Height;
            if (plan.RoiX < 0 || plan.RoiY < 0 ||
                plan.RoiX + plan.RoiW > width || plan.RoiY + plan.RoiH > height)
            {
                error = "关键区域超出截图范围。";
                return null;
            }

            using var normalized = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (Graphics graphics = Graphics.FromImage(normalized))
            {
                graphics.Clear(Color.White);
                graphics.DrawImage(
                    source,
                    new Rectangle(0, 0, width, height),
                    0,
                    0,
                    width,
                    height,
                    GraphicsUnit.Pixel);
            }

            byte[] crop = new byte[plan.RoiW * plan.RoiH * 4];
            BitmapData data = normalized.LockBits(
                new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int rowBytes = plan.RoiW * 4;
                for (int row = 0; row < plan.RoiH; row++)
                {
                    IntPtr sourceRow = IntPtr.Add(data.Scan0, (plan.RoiY + row) * data.Stride);
                    Marshal.Copy(IntPtr.Add(sourceRow, plan.RoiX * 4), crop, row * rowBytes, rowBytes);
                }
            }
            finally
            {
                normalized.UnlockBits(data);
            }

            for (int i = 3; i < crop.Length; i += 4)
            {
                crop[i] = 255;
            }

            return new FrameSnapshot
            {
                Png = Array.Empty<byte>(),
                Bgra = crop,
                Width = plan.RoiW,
                Height = plan.RoiH,
                FullWidth = width,
                FullHeight = height,
                X = plan.RoiX,
                Y = plan.RoiY,
                FrameSequence = plan.Frame.Seq,
                Fresh = true,
                CapturedAt = _session.StartedAt.AddMilliseconds(plan.Frame.TimeMs).UtcDateTime,
                Screenshot = null,
            };
        }
        catch (Exception ex)
        {
            error = "读取截图失败：" + ex.Message;
            return null;
        }
    }

    private void BuildRegionNode(
        RegionPlanResult result, FrameSnapshot frame, OcrResultData? ocr,
        ElementDetectionData? elements, List<string> regionErrors)
    {
        RegionPlan plan = result.Plan;
        var node = new JsonObject
        {
            ["id"] = plan.Id,
            ["frameId"] = plan.Frame.Id,
            ["screenshot"] = plan.Frame.File,
            ["timeMs"] = plan.Frame.TimeMs,
            ["roi"] = RegionNode(plan.ScreenX, plan.ScreenY, plan.RoiW, plan.RoiH),
        };

        if (ocr is not null)
        {
            var lines = new JsonArray();
            int lineCount = 0;
            foreach (OcrLineResult line in ocr.Lines)
            {
                string text = line.Text.Trim();
                if (text.Length == 0)
                {
                    continue;
                }

                if (lineCount >= MaxOcrLinesPerRegion)
                {
                    break;
                }

                lineCount++;
                int x = line.X + plan.Frame.OriginX;
                int y = line.Y + plan.Frame.OriginY;
                int centerX = line.CenterX + plan.Frame.OriginX;
                int centerY = line.CenterY + plan.Frame.OriginY;
                lines.Add(new JsonObject
                {
                    ["text"] = text,
                    ["x"] = x,
                    ["y"] = y,
                    ["width"] = line.Width,
                    ["height"] = line.Height,
                    ["centerX"] = centerX,
                    ["centerY"] = centerY,
                });
                result.OcrLines.Add(new TargetCandidate
                {
                    Kind = "ocr",
                    Label = text,
                    Text = text,
                    X = x,
                    Y = y,
                    Width = line.Width,
                    Height = line.Height,
                    CenterX = centerX,
                    CenterY = centerY,
                });
            }

            node["ocr"] = new JsonObject
            {
                ["text"] = ocr.Text,
                ["language"] = ocr.Language,
                ["engine"] = ocr.Engine,
                ["lineCount"] = ocr.LineCount,
                ["lines"] = lines,
            };
        }

        if (elements is not null)
        {
            var elementArray = new JsonArray();
            int count = 0;
            foreach (DetectedElement element in elements.Elements)
            {
                if (count >= MaxElementsPerRegion)
                {
                    break;
                }

                count++;
                int x = element.X + plan.Frame.OriginX;
                int y = element.Y + plan.Frame.OriginY;
                int centerX = element.CenterX + plan.Frame.OriginX;
                int centerY = element.CenterY + plan.Frame.OriginY;
                string label = string.IsNullOrWhiteSpace(element.Label)
                    ? (element.Text ?? string.Empty).Trim()
                    : element.Label.Trim();
                elementArray.Add(new JsonObject
                {
                    ["type"] = element.Type,
                    ["className"] = element.ClassName,
                    ["label"] = label,
                    ["text"] = element.Text,
                    ["confidence"] = Math.Round(element.Confidence, 3),
                    ["x"] = x,
                    ["y"] = y,
                    ["width"] = element.Width,
                    ["height"] = element.Height,
                    ["centerX"] = centerX,
                    ["centerY"] = centerY,
                });
                result.Elements.Add(new TargetCandidate
                {
                    Kind = "element",
                    Label = label,
                    Text = element.Text ?? string.Empty,
                    Type = element.Type,
                    ClassName = element.ClassName,
                    Confidence = element.Confidence,
                    X = x,
                    Y = y,
                    Width = element.Width,
                    Height = element.Height,
                    CenterX = centerX,
                    CenterY = centerY,
                });
            }

            node["elements"] = elementArray;
            node["elementCount"] = count;
        }

        if (regionErrors.Count > 0)
        {
            node["error"] = string.Join("；", regionErrors);
        }

        result.Node = node;
    }

    private static JsonObject RegionNode(int x, int y, int width, int height)
    {
        return new JsonObject
        {
            ["x"] = x,
            ["y"] = y,
            ["width"] = width,
            ["height"] = height,
        };
    }

    private JsonObject BuildActionNode(
        int seq, ActionDraft action, Dictionary<string, RegionPlanResult> regionResults)
    {
        var node = new JsonObject
        {
            ["seq"] = seq,
            ["action"] = action.Action,
            ["at"] = _session.StartedAt.AddMilliseconds(action.TimeMs).ToString("o", CultureInfo.InvariantCulture),
            ["tMs"] = action.TimeMs,
            ["durationMs"] = action.DurationMs,
            ["x"] = action.X,
            ["y"] = action.Y,
        };

        switch (action.Action)
        {
            case "click":
                node["button"] = action.Button ?? "left";
                node["count"] = action.ClickCount;
                break;
            case "drag":
                node["button"] = action.Button ?? "left";
                node["toX"] = action.ToX ?? action.X;
                node["toY"] = action.ToY ?? action.Y;
                double dx = (action.ToX ?? action.X) - action.X;
                double dy = (action.ToY ?? action.Y) - action.Y;
                node["distance"] = Math.Round(Math.Sqrt(dx * dx + dy * dy), 1);
                break;
            case "scroll":
                int delta = action.WheelDelta ?? 0;
                node["delta"] = delta;
                node["notches"] = Math.Round(delta / 120.0, 2);
                node["horizontal"] = action.Horizontal;
                break;
            case "type":
                node["text"] = action.Text ?? string.Empty;
                node["length"] = (action.Text ?? string.Empty).Length;
                break;
            case "key":
                node["key"] = action.Key ?? "?";
                if (action.Modifiers is { Length: > 0 })
                {
                    node["modifiers"] = new JsonArray(action.Modifiers
                        .Select(item => (JsonNode?)JsonValue.Create(item)).ToArray());
                }

                break;
        }

        if (action.Window is not null)
        {
            node["window"] = WindowNode(action.Window);
        }

        if (action.Frame is not null)
        {
            node["frameId"] = action.Frame.Id;
            node["screenshot"] = action.Frame.File;
        }
        else if (action.FrameId is not null)
        {
            node["frameId"] = action.FrameId;
        }

        if (action.Region is not null)
        {
            node["keyRegionId"] = action.Region.Id;
            if (regionResults.TryGetValue(action.Region.Id, out RegionPlanResult? region))
            {
                JsonObject? target = FindTarget(region, action.FocusX, action.FocusY);
                if (target is not null)
                {
                    node["target"] = target;
                }
            }
        }

        return node;
    }

    private static JsonObject? FindTarget(RegionPlanResult region, int x, int y)
    {
        TargetCandidate? best = null;
        foreach (TargetCandidate element in region.Elements)
        {
            double distance = RectangleDistance(x, y, element);
            if (distance <= 40 && (best is null || distance < best.Distance - 0.001))
            {
                element.Distance = distance;
                best = element;
            }
        }

        foreach (TargetCandidate line in region.OcrLines)
        {
            double distance = RectangleDistance(x, y, line);
            if (distance <= 60 && (best is null || distance < best.Distance - 0.001))
            {
                line.Distance = distance;
                best = line;
            }
        }

        return best?.ToJson();
    }

    private static double RectangleDistance(int x, int y, TargetCandidate candidate)
    {
        int right = candidate.X + candidate.Width;
        int bottom = candidate.Y + candidate.Height;
        int dx = x < candidate.X ? candidate.X - x : x > right ? x - right : 0;
        int dy = y < candidate.Y ? candidate.Y - y : y > bottom ? y - bottom : 0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private JsonObject BuildSummary(
        List<ActionDraft> actions, List<RegionPlan> plans, int regionsAnalyzed,
        int actionsWithoutRegion, bool ocrAvailable, bool elementsAvailable)
    {
        int clickActions = 0;
        int clickTotal = 0;
        int doubleClicks = 0;
        int rightClicks = 0;
        int drags = actions.Count(action => action.Action == "drag");
        int scrolls = actions.Count(action => action.Action == "scroll");
        int types = actions.Count(action => action.Action == "type");
        int keys = actions.Count(action => action.Action == "key");
        foreach (ActionDraft action in actions.Where(item => item.Action == "click"))
        {
            clickActions++;
            clickTotal += Math.Max(1, action.ClickCount);
            if (action.ClickCount >= 2)
            {
                doubleClicks++;
            }

            if (string.Equals(action.Button, "right", StringComparison.OrdinalIgnoreCase))
            {
                rightClicks += Math.Max(1, action.ClickCount);
            }
        }

        var windows = new Dictionary<string, WindowAggregate>(StringComparer.Ordinal);
        foreach (ActionDraft action in actions)
        {
            if (action.Window is null)
            {
                continue;
            }

            string key = action.Window.Hwnd.ToString(CultureInfo.InvariantCulture) + "|" +
                         (action.Window.ProcessName ?? string.Empty) + "|" +
                         (action.Window.Title ?? string.Empty);
            if (!windows.TryGetValue(key, out WindowAggregate? aggregate))
            {
                aggregate = new WindowAggregate(action.Window);
                windows[key] = aggregate;
            }

            aggregate.ActionCount++;
            aggregate.FirstTimeMs = Math.Min(aggregate.FirstTimeMs, action.TimeMs);
            aggregate.LastTimeMs = Math.Max(aggregate.LastTimeMs, action.EndTimeMs);
        }

        var windowsArray = new JsonArray();
        foreach (WindowAggregate aggregate in windows.Values
                     .OrderByDescending(item => item.ActionCount)
                     .ThenBy(item => item.FirstTimeMs)
                     .Take(50))
        {
            windowsArray.Add(new JsonObject
            {
                ["hwnd"] = aggregate.Window.Hwnd,
                ["title"] = aggregate.Window.Title,
                ["processName"] = aggregate.Window.ProcessName,
                ["className"] = aggregate.Window.ClassName,
                ["x"] = aggregate.Window.X,
                ["y"] = aggregate.Window.Y,
                ["width"] = aggregate.Window.Width,
                ["height"] = aggregate.Window.Height,
                ["actionCount"] = aggregate.ActionCount,
                ["firstAtMs"] = aggregate.FirstTimeMs,
                ["lastAtMs"] = aggregate.LastTimeMs,
            });
        }

        var summary = new JsonObject
        {
            ["eventCount"] = _capture.Events.Count,
            ["actionCount"] = actions.Count,
            ["clickCount"] = clickTotal,
            ["clickActionCount"] = clickActions,
            ["doubleClickCount"] = doubleClicks,
            ["rightClickCount"] = rightClicks,
            ["dragCount"] = drags,
            ["scrollCount"] = scrolls,
            ["typeCount"] = types,
            ["keyCount"] = keys,
            ["actionCounts"] = new JsonObject
            {
                ["click"] = clickActions,
                ["drag"] = drags,
                ["scroll"] = scrolls,
                ["type"] = types,
                ["key"] = keys,
            },
            ["typedText"] = string.Join(string.Empty, actions
                .Where(item => item.Action == "type")
                .Select(item => item.Text ?? string.Empty)),
            ["keys"] = new JsonArray(actions
                .Where(item => item.Action == "key" && !string.IsNullOrWhiteSpace(item.Key))
                .Select(item => item.Key!)
                .Distinct(StringComparer.Ordinal)
                .Take(100)
                .Select(item => (JsonNode?)JsonValue.Create(item))
                .ToArray()),
            ["windows"] = windowsArray,
            ["analysis"] = new JsonObject
            {
                ["ocrAvailable"] = ocrAvailable,
                ["elementsAvailable"] = elementsAvailable,
                ["regionsPlanned"] = plans.Count,
                ["regionsAnalyzed"] = regionsAnalyzed,
                ["actionsWithoutRegion"] = actionsWithoutRegion,
                ["errors"] = new JsonArray(_errors
                    .Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()),
            },
        };
        return summary;
    }

    private sealed class WindowAggregate
    {
        public WindowAggregate(WindowSnapshot window)
        {
            Window = window;
            FirstTimeMs = long.MaxValue;
            LastTimeMs = long.MinValue;
        }

        public WindowSnapshot Window { get; }
        public int ActionCount { get; set; }
        public long FirstTimeMs { get; set; }
        public long LastTimeMs { get; set; }
    }

    private JsonObject BuildAnalysisNode(
        DateTimeOffset analysisStartedAt, long analysisStartedTick, List<RegionPlan> plans,
        int regionsAnalyzed, int actionsWithoutRegion, bool cancelled,
        bool ocrAvailable, string? ocrError, bool elementsAvailable, string? elementsError)
    {
        long elapsed = Math.Max(0, Environment.TickCount64 - analysisStartedTick);
        var analysis = new JsonObject
        {
            ["startedAt"] = analysisStartedAt.ToString("o", CultureInfo.InvariantCulture),
            ["completedAt"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["durationMs"] = elapsed,
            ["ocrAvailable"] = ocrAvailable,
            ["elementsAvailable"] = elementsAvailable,
            ["regionsPlanned"] = plans.Count,
            ["regionsAnalyzed"] = regionsAnalyzed,
            ["actionsWithoutRegion"] = actionsWithoutRegion,
            ["cancelled"] = cancelled,
            ["errors"] = new JsonArray(_errors
                .Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()),
        };
        if (!string.IsNullOrWhiteSpace(ocrError))
        {
            analysis["ocrError"] = ocrError;
        }

        if (!string.IsNullOrWhiteSpace(elementsError))
        {
            analysis["elementsError"] = elementsError;
        }

        return analysis;
    }

    private static JsonObject WindowNode(WindowSnapshot window)
    {
        return new JsonObject
        {
            ["hwnd"] = window.Hwnd,
            ["title"] = window.Title,
            ["processName"] = window.ProcessName,
            ["className"] = window.ClassName,
            ["x"] = window.X,
            ["y"] = window.Y,
            ["width"] = window.Width,
            ["height"] = window.Height,
        };
    }

    private void AddError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (_errors.Contains(message, StringComparer.Ordinal))
        {
            return;
        }

        if (_errors.Count < MaxRegionErrors)
        {
            _errors.Add(message);
        }
    }
}
