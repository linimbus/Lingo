using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using LingoControl.Core;

namespace LingoMcp;

/// <summary>
/// Active recording pipeline: low-level hook input is queued, the worker enriches events with
/// window info, captures periodic/action screenshots, persists batches to SQLite and keeps the
/// in-memory timeline used by the post-stop analyser.
/// </summary>
internal sealed class RecordingCapture : IDisposable
{
    private const uint GA_ROOT = 2;

    private readonly RecordingSessionContext _session;
    private readonly ConcurrentQueue<HookInputEvent> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _workerDone = new(false);
    private readonly List<RecordedEvent> _events = new();
    private readonly List<FrameMeta> _frames = new();
    private readonly List<RecordedEvent> _pendingDbEvents = new();

    private InputHookMonitor? _monitor;
    private Thread? _worker;
    private HookInputEvent? _pendingMove;
    private bool _stopRequested;
    private bool _stopped;
    private bool _disposed;

    private string? _lastFrameId;
    private long _lastCaptureAttemptTick;
    private long _captureBackoffUntilTick;
    private int _frameSequence;
    private int _eventSeq;
    private long _lastMoveRecordedMs = long.MinValue;
    private long _lastDbFlushTick;
    private int _eventCount;
    private int _frameCount;
    private int _frameErrorCount;
    private string? _lastCaptureError;
    private string? _databaseError;

    public RecordingCapture(RecordingSessionContext session)
    {
        _session = session;
        _lastCaptureAttemptTick = session.StartTick - session.Options.ScreenshotIntervalMs;
        _lastDbFlushTick = session.StartTick;
    }

    public int EventCount => Volatile.Read(ref _eventCount);

    public int FrameCount => Volatile.Read(ref _frameCount);

    public int FrameErrorCount => Volatile.Read(ref _frameErrorCount);

    public string? LastCaptureError => _lastCaptureError;

    /// <summary>Installs hooks and starts the worker. Returns null on success or an error message.</summary>
    public string? Start()
    {
        Directory.CreateDirectory(_session.FramesDirectory);
        _monitor = new InputHookMonitor(OnHookEvent, _session.Options.CaptureInjected, _session.Options.CaptureMouseMoves);
        string? hookError = _monitor.Start();
        if (hookError is not null)
        {
            _monitor.Dispose();
            _monitor = null;
            return hookError;
        }

        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "LingoRecordingWorker",
        };
        _worker.Start();
        return null;
    }

    private void OnHookEvent(HookInputEvent evt)
    {
        if (_stopRequested)
        {
            return;
        }

        if (evt.Kind == "mouse.move")
        {
            Interlocked.Exchange(ref _pendingMove, evt);
        }
        else
        {
            _queue.Enqueue(evt);
        }

        try
        {
            _wake.Set();
        }
        catch
        {
            // ignore disposal races
        }
    }

    private void WorkerLoop()
    {
        try
        {
            while (true)
            {
                bool done = _stopRequested && _queue.IsEmpty && Volatile.Read(ref _pendingMove) is null;
                if (done)
                {
                    break;
                }

                int waitMs = 40;
                if (!_queue.IsEmpty || Volatile.Read(ref _pendingMove) is not null)
                {
                    waitMs = 0;
                }
                else if (_session.Options.CaptureScreenshots)
                {
                    long next = _lastCaptureAttemptTick + _session.Options.ScreenshotIntervalMs;
                    waitMs = (int)Math.Clamp(next - Environment.TickCount64, 0, 50);
                }

                if (waitMs > 0)
                {
                    _wake.WaitOne(waitMs);
                }
                else
                {
                    Thread.Yield();
                }

                HookInputEvent? move = Interlocked.Exchange(ref _pendingMove, null);
                if (move is not null)
                {
                    ProcessMove(move);
                }

                while (_queue.TryDequeue(out HookInputEvent? evt))
                {
                    ProcessEvent(evt);
                }

                long now = Environment.TickCount64;
                if (!_stopRequested &&
                    _session.Options.CaptureScreenshots &&
                    now - _lastCaptureAttemptTick >= _session.Options.ScreenshotIntervalMs)
                {
                    EnsureFrame("periodic", now);
                }

                FlushPendingDb(force: false);
            }
        }
        catch (Exception ex)
        {
            _databaseError ??= "录制工作线程异常：" + ex.Message;
            McpLog.Warn("操作记录工作线程异常：" + ex);
        }
        finally
        {
            FlushPendingDb(force: true);
            try
            {
                _workerDone.Set();
            }
            catch
            {
                // ignore
            }
        }
    }

    private void ProcessMove(HookInputEvent evt)
    {
        if (!_session.Options.CaptureMouseMoves)
        {
            return;
        }

        long timeMs = Math.Max(0, evt.TickMs - _session.StartTick);
        if (_lastMoveRecordedMs != long.MinValue &&
            timeMs - _lastMoveRecordedMs < _session.Options.MouseMoveIntervalMs)
        {
            return;
        }

        _lastMoveRecordedMs = timeMs;
        AppendEvent(evt, timeMs, _lastFrameId, window: null);
    }

    private void ProcessEvent(HookInputEvent evt)
    {
        long now = Environment.TickCount64;
        string? frameId = _lastFrameId;
        if (!_stopRequested && _session.Options.CaptureScreenshots)
        {
            string? trigger = null;
            if (evt.Kind is "mouse.up" or "mouse.wheel")
            {
                trigger = evt.Kind == "mouse.wheel" ? "scroll" : "mouse";
            }
            else if (evt.Kind == "key.down" && !evt.IsModifier)
            {
                bool shortcut = evt.Modifiers is { Length: > 0 } &&
                                (evt.Modifiers.Contains("ctrl") || evt.Modifiers.Contains("alt"));
                bool hasText = !string.IsNullOrEmpty(evt.Text);
                if (shortcut || !hasText || _lastFrameId is null || now - _lastCaptureAttemptTick >= 300)
                {
                    trigger = "keyboard";
                }
            }

            if (trigger is not null)
            {
                frameId = EnsureFrame(trigger, now);
            }
        }

        WindowSnapshot? window = evt.Kind == "mouse.move"
            ? null
            : ResolveWindow(evt.Kind.StartsWith("mouse.", StringComparison.Ordinal), evt.X, evt.Y);
        long timeMs = Math.Max(0, evt.TickMs - _session.StartTick);
        AppendEvent(evt, timeMs, frameId, window);
    }

    private void AppendEvent(HookInputEvent evt, long timeMs, string? frameId, WindowSnapshot? window)
    {
        var item = new RecordedEvent
        {
            Seq = ++_eventSeq,
            TimeMs = timeMs,
            At = _session.StartedAt.AddMilliseconds(timeMs).ToString("o", CultureInfo.InvariantCulture),
            Kind = evt.Kind,
            X = evt.X,
            Y = evt.Y,
            Button = evt.Button,
            WheelDelta = evt.WheelDelta,
            Horizontal = evt.Horizontal,
            Key = evt.Key,
            VirtualKey = evt.VirtualKey,
            ScanCode = evt.ScanCode,
            Text = evt.Text,
            Modifiers = evt.Modifiers,
            IsModifier = evt.IsModifier,
            FrameId = frameId,
            Window = window,
        };
        _events.Add(item);
        _pendingDbEvents.Add(item);
        Interlocked.Increment(ref _eventCount);
    }

    private string? EnsureFrame(string trigger, long now)
    {
        if (!_session.Options.CaptureScreenshots)
        {
            return _lastFrameId;
        }

        if (now < _captureBackoffUntilTick)
        {
            return _lastFrameId;
        }

        bool periodic = trigger == "periodic";
        long minimumGap = periodic ? _session.Options.ScreenshotIntervalMs : 100;
        if (now - _lastCaptureAttemptTick < minimumGap)
        {
            return _lastFrameId;
        }

        _lastCaptureAttemptTick = now;
        try
        {
            CapturedScreen captured = ScreenCaptureService.Capture("all");
            int seq = ++_frameSequence;
            string id = "f_" + seq.ToString("D5", CultureInfo.InvariantCulture);
            string relative = "frames/" + id + ".jpg";
            string path = Path.Combine(_session.FramesDirectory, id + ".jpg");
            RecordingStore.SaveJpeg(captured, path);
            long timeMs = Math.Max(0, now - _session.StartTick);
            var frame = new FrameMeta
            {
                Id = id,
                Seq = seq,
                TimeMs = timeMs,
                At = _session.StartedAt.AddMilliseconds(timeMs).ToString("o", CultureInfo.InvariantCulture),
                Trigger = trigger,
                File = relative,
                Width = captured.Width,
                Height = captured.Height,
                OriginX = captured.Screenshot?.X ?? 0,
                OriginY = captured.Screenshot?.Y ?? 0,
            };
            _frames.Add(frame);
            _lastFrameId = id;
            Interlocked.Increment(ref _frameCount);
            try
            {
                RecordingStore.InsertFrame(_session.DatabasePath, _session.Id, frame);
            }
            catch (Exception ex)
            {
                _databaseError = ex.Message;
            }

            return id;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _frameErrorCount);
            _lastCaptureError = ex.Message;
            _captureBackoffUntilTick = now + 1000;
            return _lastFrameId;
        }
    }

    private void FlushPendingDb(bool force)
    {
        if (_pendingDbEvents.Count == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (!force && _pendingDbEvents.Count < 100 && now - _lastDbFlushTick < 1000)
        {
            return;
        }

        List<RecordedEvent> batch = _pendingDbEvents.ToList();
        _pendingDbEvents.Clear();
        _lastDbFlushTick = now;
        try
        {
            RecordingStore.AppendEvents(_session.DatabasePath, _session.Id, batch);
        }
        catch (Exception ex)
        {
            _databaseError = ex.Message;
            McpLog.Warn("写入操作记录事件失败：" + ex.Message);
        }
    }

    private static WindowSnapshot? ResolveWindow(bool mouse, int x, int y)
    {
        try
        {
            WindowMatchInfo? info;
            if (mouse)
            {
                IntPtr handle = WindowFromPoint(new POINT { X = x, Y = y });
                if (handle != IntPtr.Zero)
                {
                    IntPtr root = GetAncestor(handle, GA_ROOT);
                    if (root != IntPtr.Zero)
                    {
                        handle = root;
                    }
                }

                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                info = InputAutomationService.FindWindow(null, null, null, handle.ToInt64());
            }
            else
            {
                info = InputAutomationService.GetForegroundWindowInfo();
            }

            if (info is null)
            {
                return null;
            }

            return new WindowSnapshot
            {
                Hwnd = info.Hwnd,
                Title = info.Title,
                ProcessName = info.ProcessName,
                ClassName = info.ClassName,
                X = info.X,
                Y = info.Y,
                Width = info.Width,
                Height = info.Height,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Stops hooks/worker and returns the captured events, frames and diagnostics.</summary>
    public CaptureResult Stop()
    {
        if (_stopped)
        {
            return BuildResult();
        }

        _stopped = true;
        _stopRequested = true;
        try
        {
            _monitor?.Dispose();
        }
        catch
        {
            // ignore hook shutdown failures
        }

        _monitor = null;
        try
        {
            _wake.Set();
        }
        catch
        {
            // ignore
        }

        try
        {
            if (_worker is not null && _worker.IsAlive && !_worker.Join(10000))
            {
                _databaseError ??= "录制工作线程停止超时。";
            }
        }
        catch
        {
            // ignore join failures
        }

        return BuildResult();
    }

    private CaptureResult BuildResult()
    {
        return new CaptureResult
        {
            Events = _events.ToList(),
            Frames = _frames.ToList(),
            FrameErrors = FrameErrorCount,
            FrameError = _lastCaptureError,
            DatabaseError = _databaseError,
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _wake.Dispose();
        _workerDone.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
}
