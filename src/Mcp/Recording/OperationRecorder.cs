using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;

namespace LingoMcp;

/// <summary>
/// Owns operation recording lifecycle: start/stop capture, asynchronous post-stop analysis,
/// status/list/get queries and JSON/ZIP download generation.
/// </summary>
public sealed class OperationRecorder : IAsyncDisposable
{
    private readonly McpSettingsStore _store;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private McpSettings _settings = new();
    private RecordingCapture? _active;
    private RecordingSessionContext? _activeSession;
    private CancellationTokenSource? _autoStopCts;

    private bool _analysisRunning;
    private RecordingSessionContext? _analysisSession;
    private AnalysisProgress? _analysisProgress;
    private Task<AnalysisOutput?>? _analysisTask;
    private CancellationTokenSource? _analysisCts;
    private int _analysisEventCount;
    private int _analysisFrameCount;

    private string? _lastSessionId;
    private string? _lastStatus;
    private string? _lastError;

    public OperationRecorder(McpSettingsStore store)
    {
        _store = store;
    }

    public void UpdateSettings(McpSettings settings)
    {
        lock (_sync)
        {
            _settings = settings.Clone();
        }
    }

    public RecorderStatusSnapshot GetStatusSnapshot()
    {
        lock (_sync)
        {
            if (_active is not null && _activeSession is not null)
            {
                long elapsed = Math.Max(0, Environment.TickCount64 - _activeSession.StartTick);
                return new RecorderStatusSnapshot
                {
                    Phase = "recording",
                    SessionId = _activeSession.Id,
                    Title = _activeSession.Title,
                    StartedAt = _activeSession.StartedAtText,
                    ElapsedMs = elapsed,
                    EventCount = _active.EventCount,
                    FrameCount = _active.FrameCount,
                    LastSessionId = _lastSessionId,
                    LastStatus = _lastStatus,
                    LastError = _lastError,
                    CanStart = false,
                    CanStop = true,
                };
            }

            if (_analysisRunning && _analysisSession is not null)
            {
                AnalysisProgress? progress = _analysisProgress;
                return new RecorderStatusSnapshot
                {
                    Phase = "analyzing",
                    SessionId = _analysisSession.Id,
                    Title = _analysisSession.Title,
                    StartedAt = _analysisSession.StartedAtText,
                    ElapsedMs = _analysisSession.DurationMs,
                    EventCount = _analysisEventCount,
                    FrameCount = _analysisFrameCount,
                    AnalysisStage = progress?.Stage,
                    AnalysisCompleted = progress?.Completed ?? 0,
                    AnalysisTotal = progress?.Total ?? 0,
                    LastSessionId = _lastSessionId,
                    LastStatus = _lastStatus,
                    LastError = _lastError,
                    CanStart = false,
                    CanStop = false,
                };
            }

            return new RecorderStatusSnapshot
            {
                Phase = "idle",
                LastSessionId = _lastSessionId,
                LastStatus = _lastStatus,
                LastError = _lastError,
                CanStart = true,
                CanStop = false,
            };
        }
    }

    public async Task<JsonObject> StartAsync(RecordingStartOptions options, CancellationToken cancellationToken = default)
    {
        options = (options ?? new RecordingStartOptions()).Normalize();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            McpSettings settings;
            lock (_sync)
            {
                if (_activeSession is not null)
                {
                    throw new RecordingException("already_recording", "已有操作记录正在进行，请先停止当前录制。");
                }

                if (_analysisRunning)
                {
                    throw new RecordingException("analysis_in_progress", "上一条操作记录仍在分析中，请等待分析完成后再开始录制。");
                }

                settings = _settings.Clone();
            }

            string dataDirectory = McpSettingsStore.EffectiveDataDirectory(settings);
            string databasePath = LingoDatabase.GetDatabasePath(dataDirectory);
            string sessionId = CreateSessionId();
            string title = string.IsNullOrWhiteSpace(options.Title)
                ? "操作记录 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : options.Title.Trim();
            if (title.Length > 200)
            {
                title = title[..200];
            }

            AppSettings effective = McpSettingsStore.BuildEffectiveSettings(settings, dataDirectory);
            DateTimeOffset startedAt = DateTimeOffset.UtcNow;
            long startTick = Environment.TickCount64;
            var context = new RecordingSessionContext
            {
                Id = sessionId,
                Title = title,
                DataDirectory = dataDirectory,
                DatabasePath = databasePath,
                SessionDirectory = RecordingStore.SessionDirectory(dataDirectory, sessionId),
                FramesDirectory = Path.Combine(RecordingStore.SessionDirectory(dataDirectory, sessionId), "frames"),
                StartedAt = startedAt,
                StartTick = startTick,
                Options = options,
                EffectiveSettings = effective,
                VirtualScreen = BuildVirtualScreenNode(),
                Screens = BuildScreensArray(),
            };

            Directory.CreateDirectory(context.FramesDirectory);
            RecordingStore.CreateSession(databasePath, sessionId, title, context.StartedAtText);
            var capture = new RecordingCapture(context);
            string? error = capture.Start();
            if (error is not null)
            {
                capture.Dispose();
                try
                {
                    RecordingStore.DeleteSession(databasePath, sessionId);
                }
                catch
                {
                    // ignore cleanup failure
                }

                try
                {
                    if (Directory.Exists(context.SessionDirectory))
                    {
                        Directory.Delete(context.SessionDirectory, recursive: true);
                    }
                }
                catch
                {
                    // ignore cleanup failure
                }

                AppDbLog.Error("recording", "操作记录启动失败：" + error);
                throw new RecordingException("hook_failed", "无法开始操作记录：" + error);            }

            lock (_sync)
            {
                _active = capture;
                _activeSession = context;
                _lastError = null;
            }

            if (options.MaxDurationSeconds > 0)
            {
                var autoCts = new CancellationTokenSource();
                lock (_sync)
                {
                    _autoStopCts = autoCts;
                }

                CancellationToken token = autoCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(options.MaxDurationSeconds), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        await StopInternalAsync("maxDuration", waitMs: 0, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        McpLog.Warn("操作记录达到最大时长自动停止失败：" + ex.Message);
                    }
                });
            }

            var payload = new JsonObject
            {
                ["ok"] = true,
                ["id"] = context.Id,
                ["title"] = context.Title,
                ["status"] = "recording",
                ["startedAt"] = context.StartedAtText,
                ["recordDirectory"] = context.SessionDirectory,
                ["capture"] = new JsonObject
                {
                    ["screenshots"] = options.CaptureScreenshots,
                    ["screenshotIntervalMs"] = options.ScreenshotIntervalMs,
                    ["mouseMoveIntervalMs"] = options.MouseMoveIntervalMs,
                    ["captureMouseMoves"] = options.CaptureMouseMoves,
                    ["captureInjected"] = options.CaptureInjected,
                    ["maxDurationSeconds"] = options.MaxDurationSeconds,
                },
            };
            McpLog.Info($"操作记录已开始：{context.Id}");
            AppDbLog.Info("recording", "操作记录开始：" + context.Id + "（" + context.Title + "）");
            return payload;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public Task<JsonObject> StopAsync(int waitMs, CancellationToken cancellationToken = default)
    {
        return StopInternalAsync("manual", Math.Clamp(waitMs, 0, 120_000), cancellationToken);
    }

    private async Task<JsonObject> StopInternalAsync(string reason, int waitMs, CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool taskStarted = false;
        try
        {
            RecordingCapture capture;
            RecordingSessionContext session;
            CancellationTokenSource? autoCts;
            AnalysisProgress progress;
            lock (_sync)
            {
                if (_active is null || _activeSession is null)
                {
                    throw new RecordingException("not_recording", "当前没有正在进行的操作记录。");
                }

                capture = _active;
                session = _activeSession;
                autoCts = _autoStopCts;
                _active = null;
                _activeSession = null;
                _autoStopCts = null;
                progress = new AnalysisProgress { Stage = "stopping" };
                _analysisRunning = true;
                _analysisSession = session;
                _analysisProgress = progress;
                _analysisCts = new CancellationTokenSource();
            }

            try
            {
                try
                {
                    autoCts?.Cancel();
                    autoCts?.Dispose();
                }
                catch
                {
                    // ignore cancellation races
                }

                CaptureResult captureResult = capture.Stop();
                capture.Dispose();
                DateTimeOffset stoppedAt = DateTimeOffset.UtcNow;
                long durationMs = Math.Max(0, (long)(stoppedAt - session.StartedAt).TotalMilliseconds);
                session.StoppedAtText = stoppedAt.ToString("o", CultureInfo.InvariantCulture);
                session.DurationMs = durationMs;
                session.StopReason = reason;
                lock (_sync)
                {
                    _analysisEventCount = captureResult.Events.Count;
                    _analysisFrameCount = captureResult.Frames.Count;
                }

                progress.Stage = "preparing";
                try
                {
                    RecordingStore.MarkSessionAnalyzing(
                        session.DatabasePath, session.Id, session.StoppedAtText!, durationMs,
                        captureResult.Events.Count, captureResult.Frames.Count, reason);
                }
                catch (Exception ex)
                {
                    McpLog.Warn("更新操作记录状态失败：" + ex.Message);
                }

                AppDbLog.Info(
                    "recording",
                    "操作记录停止：" + session.Id + "（事件 " + captureResult.Events.Count.ToString(CultureInfo.InvariantCulture) +
                    " 条、截图 " + captureResult.Frames.Count.ToString(CultureInfo.InvariantCulture) + " 帧），开始后台分析。");

                CancellationTokenSource analysisCts;
                lock (_sync)
                {
                    analysisCts = _analysisCts ?? new CancellationTokenSource();
                }

                Task<AnalysisOutput?> task = Task.Run(
                    () => RunAnalysisAsync(session, captureResult, progress, stoppedAt, analysisCts),
                    CancellationToken.None);
                taskStarted = true;
                lock (_sync)
                {
                    _analysisTask = task;
                }

                if (waitMs > 0)
                {
                    try
                    {
                        await Task.WhenAny(task, Task.Delay(waitMs, cancellationToken)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stop already succeeded; fall through and report the analysis state.
                    }
                }

                if (!task.IsCompleted)
                {
                    var analyzing = new JsonObject
                    {
                        ["ok"] = true,
                        ["id"] = session.Id,
                        ["title"] = session.Title,
                        ["status"] = "analyzing",
                        ["startedAt"] = session.StartedAtText,
                        ["stoppedAt"] = session.StoppedAtText,
                        ["durationMs"] = session.DurationMs,
                        ["stopReason"] = reason,
                        ["analysis"] = new JsonObject
                        {
                            ["stage"] = progress.Stage,
                            ["completed"] = progress.Completed,
                            ["total"] = progress.Total,
                        },
                        ["message"] = "已停止录制，正在后台分析关键区域并生成结构化操作记录。",
                    };
                    McpLog.Info($"操作记录已停止并开始分析：{session.Id}");
                    return analyzing;
                }

                AnalysisOutput? output = null;
                try
                {
                    output = await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    McpLog.Warn("等待操作记录分析失败：" + ex.Message);
                }

                if (output is not null)
                {
                    var completed = new JsonObject
                    {
                        ["ok"] = true,
                        ["id"] = session.Id,
                        ["title"] = session.Title,
                        ["status"] = output.Status,
                        ["startedAt"] = session.StartedAtText,
                        ["stoppedAt"] = session.StoppedAtText,
                        ["durationMs"] = session.DurationMs,
                        ["stopReason"] = reason,
                        ["analysis"] = output.Record["analysis"]?.DeepClone(),
                        ["summary"] = output.Summary.DeepClone(),
                        ["record"] = output.Record.DeepClone(),
                    };
                    if (output.Error is not null)
                    {
                        completed["error"] = output.Error;
                    }

                    McpLog.Info($"操作记录分析完成：{session.Id}（{output.Status}）");
                    return completed;
                }

                RecordingSessionRow? row = null;
                try
                {
                    row = RecordingStore.GetSession(session.DatabasePath, session.Id);
                }
                catch
                {
                    // ignore status lookup failures
                }

                string failure = row?.Error ?? "操作记录分析失败。";
                var failed = new JsonObject
                {
                    ["ok"] = true,
                    ["id"] = session.Id,
                    ["title"] = session.Title,
                    ["status"] = row?.Status ?? "failed",
                    ["startedAt"] = session.StartedAtText,
                    ["stoppedAt"] = session.StoppedAtText,
                    ["durationMs"] = session.DurationMs,
                    ["stopReason"] = reason,
                    ["error"] = failure,
                };
                return failed;
            }
            catch
            {
                if (!taskStarted)
                {
                    lock (_sync)
                    {
                        _analysisRunning = false;
                        _analysisSession = null;
                        _analysisProgress = null;
                        _analysisCts?.Dispose();
                        _analysisCts = null;
                    }
                }

                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<AnalysisOutput?> RunAnalysisAsync(
        RecordingSessionContext session, CaptureResult captureResult, AnalysisProgress progress,
        DateTimeOffset analysisStartedAt, CancellationTokenSource analysisCts)
    {
        try
        {
            var analyzer = new RecordingAnalyzer(session, captureResult, progress);
            AnalysisOutput output = await analyzer.AnalyzeAsync(analysisStartedAt, analysisCts.Token).ConfigureAwait(false);
            string recordJson = output.Record.ToJsonString(JsonDefaults.Compact);
            string summaryJson = output.Summary.ToJsonString(JsonDefaults.Compact);
            RecordingStore.MarkSessionCompleted(
                session.DatabasePath, session.Id, output.Status, output.ActionCount,
                summaryJson, recordJson, output.Error);

            try
            {
                JsonObject full = RecordingStore.BuildFullRecord(session.DatabasePath, recordJson);
                byte[] bytes = RecordingStore.SerializeJson(full, indented: true);
                RecordingStore.WriteAtomic(
                    RecordingStore.RecordJsonPath(session.DataDirectory, session.Id), bytes);
            }
            catch (Exception ex)
            {
                McpLog.Warn("写入操作记录导出文件失败：" + ex.Message);
            }

            lock (_sync)
            {
                _lastSessionId = session.Id;
                _lastStatus = output.Status;
                _lastError = output.Error;
            }

            AppDbLog.Info(
                "recording",
                "操作记录分析完成：" + session.Id + "（状态 " + output.Status + "，动作 " +
                output.ActionCount.ToString(CultureInfo.InvariantCulture) + " 个）" +
                (output.Error is null ? string.Empty : "，" + output.Error));
            return output;
        }
        catch (Exception ex)
        {
            bool cancelled = ex is OperationCanceledException;
            string message = cancelled ? "分析已取消" : "分析失败：" + ex.Message;
            McpLog.Error("操作记录分析失败：" + ex);
            AppDbLog.Error("recording", "操作记录分析失败：" + session.Id + "，" + message);
            try
            {
                RecordingStore.MarkSessionFailed(
                    session.DatabasePath, session.Id, cancelled ? "cancelled" : "failed", message);
            }
            catch (Exception markEx)
            {
                McpLog.Warn("更新操作记录失败状态出错：" + markEx.Message);
            }

            lock (_sync)
            {
                _lastSessionId = session.Id;
                _lastStatus = cancelled ? "cancelled" : "failed";
                _lastError = message;
            }

            return null;
        }
        finally
        {
            lock (_sync)
            {
                _analysisRunning = false;
                _analysisSession = null;
                _analysisProgress = null;
                _analysisTask = null;
                _analysisCts = null;
            }

            try
            {
                analysisCts.Dispose();
            }
            catch
            {
                // ignore disposal races
            }
        }
    }

    public JsonObject ListRecords(int limit, int offset)
    {
        var storage = SnapshotStorage();
        (int total, List<RecordingSessionRow> rows) = RecordingStore.ListSessions(storage.DatabasePath, limit, offset);
        var records = new JsonArray();
        foreach (RecordingSessionRow row in rows)
        {
            var item = new JsonObject
            {
                ["id"] = row.Id,
                ["title"] = row.Title,
                ["status"] = row.Status,
                ["startedAt"] = row.StartedAt,
                ["stoppedAt"] = row.StoppedAt,
                ["durationMs"] = row.DurationMs,
                ["eventCount"] = row.EventCount,
                ["actionCount"] = row.ActionCount,
                ["frameCount"] = row.FrameCount,
                ["stopReason"] = row.StopReason,
                ["hasRecord"] = !string.IsNullOrWhiteSpace(row.RecordJson),
            };
            if (row.Error is not null)
            {
                item["error"] = row.Error;
            }

            if (!string.IsNullOrWhiteSpace(row.SummaryJson))
            {
                try
                {
                    item["summary"] = JsonNode.Parse(row.SummaryJson);
                }
                catch
                {
                    // ignore malformed summary
                }
            }

            records.Add(item);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["total"] = total,
            ["limit"] = Math.Clamp(limit, 1, 100),
            ["offset"] = Math.Max(0, offset),
            ["records"] = records,
        };
    }

    public JsonObject GetRecord(string? id, bool includeEvents)
    {
        var storage = SnapshotStorage();
        RecordingSessionRow row = ResolveCompletedRow(storage.DatabasePath, id);
        JsonObject record = JsonNode.Parse(row.RecordJson!) as JsonObject
            ?? throw new RecordingException("invalid_record", "操作记录 JSON 已损坏。");
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["id"] = row.Id,
            ["title"] = row.Title,
            ["status"] = row.Status,
            ["startedAt"] = row.StartedAt,
            ["stoppedAt"] = row.StoppedAt,
            ["durationMs"] = row.DurationMs,
            ["record"] = record,
        };
        if (row.Error is not null)
        {
            payload["error"] = row.Error;
        }

        if (includeEvents)
        {
            var events = new JsonArray();
            foreach (string json in RecordingStore.GetEventJsonStrings(storage.DatabasePath, row.Id))
            {
                JsonNode? node = JsonNode.Parse(json);
                if (node is not null)
                {
                    events.Add(node);
                }
            }

            payload["events"] = events;
        }

        return payload;
    }

    private RecordingSessionRow ResolveCompletedRow(string databasePath, string? id)
    {
        RecordingSessionRow? row;
        if (!string.IsNullOrWhiteSpace(id))
        {
            row = RecordingStore.GetSession(databasePath, id.Trim());
            if (row is null)
            {
                throw new RecordingException("not_found", "未找到操作记录：" + id.Trim());
            }
        }
        else
        {
            row = RecordingStore.GetLatestCompletedSession(databasePath) ?? RecordingStore.GetLatestSession(databasePath);
            if (row is null)
            {
                throw new RecordingException("not_found", "还没有任何操作记录。");
            }
        }

        if (string.IsNullOrWhiteSpace(row.RecordJson))
        {
            if (row.Status is "recording" or "analyzing" or "stopping")
            {
                throw new RecordingException(
                    "not_ready", "操作记录尚未完成分析（当前状态：" + row.Status + "）。");
            }

            throw new RecordingException(
                "analysis_failed", row.Error ?? "操作记录分析失败，无法生成结构化记录。");
        }

        return row;
    }

    private (McpSettings Settings, string DataDirectory, string DatabasePath) SnapshotStorage()
    {
        McpSettings settings;
        lock (_sync)
        {
            settings = _settings.Clone();
        }

        string dataDirectory = McpSettingsStore.EffectiveDataDirectory(settings);
        return (settings, dataDirectory, LingoDatabase.GetDatabasePath(dataDirectory));
    }

    /// <summary>Stops any active recording and cancels/wait for an in-flight analysis during server shutdown.</summary>
    public async Task ShutdownAsync()
    {
        try
        {
            bool hadActive;
            lock (_sync)
            {
                hadActive = _activeSession is not null;
            }

            if (hadActive)
            {
                try
                {
                    await StopInternalAsync("serverShutdown", waitMs: 0, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    McpLog.Warn("停止操作记录失败：" + ex.Message);
                }
            }

            Task<AnalysisOutput?>? task;
            CancellationTokenSource? cts;
            lock (_sync)
            {
                task = _analysisTask;
                cts = _analysisCts;
            }

            if (task is not null && !task.IsCompleted)
            {
                await Task.WhenAny(task, Task.Delay(3000)).ConfigureAwait(false);
                if (!task.IsCompleted && cts is not null)
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch
                    {
                        // ignore cancellation race
                    }

                    await Task.WhenAny(task, Task.Delay(3000)).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            McpLog.Warn("关闭操作记录模块出错：" + ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }

    private static string CreateSessionId()
    {
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
        return "rec_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + suffix;
    }

    private static JsonObject BuildVirtualScreenNode()
    {
        try
        {
            OcrRegionInfo virtualScreen = ScreenCaptureService.GetVirtualScreenBounds();
            return new JsonObject
            {
                ["x"] = virtualScreen.X,
                ["y"] = virtualScreen.Y,
                ["width"] = virtualScreen.Width,
                ["height"] = virtualScreen.Height,
            };
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static JsonArray BuildScreensArray()
    {
        var array = new JsonArray();
        try
        {
            foreach (ScreenInfo screen in ScreenCaptureService.GetScreens())
            {
                array.Add(new JsonObject
                {
                    ["index"] = screen.Index,
                    ["deviceName"] = screen.DeviceName,
                    ["primary"] = screen.Primary,
                    ["x"] = screen.X,
                    ["y"] = screen.Y,
                    ["width"] = screen.Width,
                    ["height"] = screen.Height,
                });
            }
        }
        catch
        {
            // screen enumeration is best-effort metadata
        }

        return array;
    }
}
