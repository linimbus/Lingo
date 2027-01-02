using LingoControl.App;

namespace LingoMcp;

/// <summary>
/// Background scheduler that runs stored action chains at configured local times.
/// Schedule types: daily, weekly (day of week) and monthly (day of month), each at HH:mm.
/// Execution is serialized through the shared chain bridge; missed runs are not replayed.
/// </summary>
public sealed class ScheduledTaskService : IDisposable
{
    private const int RetentionDays = 30;
    private readonly McpChainBridge _bridge;
    private readonly Func<McpSettings> _settingsProvider;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _runningGate = new(1, 1);
    private readonly HashSet<string> _runningTasks = new(StringComparer.Ordinal);
    private Task _loop = Task.CompletedTask;
    private DateTime _lastCleanup = DateTime.MinValue;

    public ScheduledTaskService(McpChainBridge bridge, Func<McpSettings> settingsProvider)
    {
        _bridge = bridge;
        _settingsProvider = settingsProvider;
    }

    /// <summary>Starts the background scheduling loop (safe to call once).</summary>
    public void Start()
    {
        if (_loop.Status == TaskStatus.Running || !_loop.IsCompleted)
        {
            return;
        }

        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task<string?> RunNowAsync(string taskId)
    {
        var storage = ResolveStorage();
        if (storage.DatabasePath is null)
        {
            return "数据目录不可用，无法执行任务。";
        }

        ScheduledTaskRow? row;
        try
        {
            row = ScheduledTaskStore.Get(storage.DatabasePath, taskId);
        }
        catch (Exception ex)
        {
            return "读取任务失败：" + ex.Message;
        }

        if (row is null)
        {
            return "任务不存在：" + taskId;
        }

        if (!await TryBeginRunAsync(taskId))
        {
            return "该任务正在执行中。";
        }

        try
        {
            string? error = await ExecuteAsync(row, manual: true).ConfigureAwait(false);
            return error;
        }
        finally
        {
            await EndRunAsync(taskId);
        }
    }

    public bool IsTaskRunning(string taskId)
    {
        _runningGate.Wait();
        try
        {
            return _runningTasks.Contains(taskId);
        }
        finally
        {
            _runningGate.Release();
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                await TickAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                McpLog.Warn("定时任务调度循环异常：" + ex.Message);
            }
        }
    }

    private async Task TickAsync(CancellationToken token)
    {
        var storage = ResolveStorage();
        string? databasePath = storage.DatabasePath;
        if (databasePath is null)
        {
            return;
        }

        if ((DateTime.Now - _lastCleanup).TotalHours >= 1)
        {
            _lastCleanup = DateTime.Now;
            try
            {
                int removed = AppDbLog.CleanupExpired(databasePath, RetentionDays);
                if (removed > 0)
                {
                    McpLog.Info("已清理 " + removed + " 条超过 " + RetentionDays + " 天的历史日志。");
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn("清理历史日志失败：" + ex.Message);
            }
        }

        List<ScheduledTaskRow> rows;
        try
        {
            rows = ScheduledTaskStore.List(databasePath);
        }
        catch (Exception ex)
        {
            McpLog.Warn("读取定时任务失败：" + ex.Message);
            return;
        }

        foreach (ScheduledTaskRow row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (!row.Enabled || row.NextRunAt is null || !await TryBeginRunAsync(row.TaskId))
            {
                continue;
            }

            try
            {
                DateTime? next = ScheduledTaskStore.ComputeNextRun(
                    row.ScheduleType, row.DayOfWeek, row.DayOfMonth, row.TimeOfDay, DateTime.Now);
                DateTime? parsed = ParseLocal(row.NextRunAt);
                if (parsed is null)
                {
                    ScheduledTaskStore.MarkRun(databasePath, row.TaskId, "skipped_invalid_schedule",
                        FormatLocal(next));
                    AppDbLog.Warn("task", "定时任务 " + row.Name + " 的计划无效，已跳过。");
                    continue;
                }

                if (parsed.Value > DateTime.Now)
                {
                    continue;
                }

                // The due run is dispatched regardless of how long ago it became due (missed runs are not replayed,
                // only the most recent missed occurrence fires). Recompute the next run from now.
                await ExecuteAsync(row, manual: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                McpLog.Warn("定时任务 " + row.Name + " 调度异常：" + ex.Message);
            }
            finally
            {
                await EndRunAsync(row.TaskId);
            }
        }
    }

    private async Task<string?> ExecuteAsync(ScheduledTaskRow row, bool manual)
    {
        var storage = ResolveStorage();
        string? databasePath = storage.DatabasePath;
        if (databasePath is null)
        {
            return "数据目录不可用。";
        }

        AppDbLog.Info("task", (manual ? "手动执行" : "定时触发") + "任务「" + row.Name + "」，动作链 " + row.ChainId + "。");
        McpLog.Info("定时任务开始：" + row.Name + "（" + row.ChainId + "）");
        var started = DateTime.Now;
        string? error = null;
        try
        {
            ActionChainRow? chain = ActionChainStore.GetChain(databasePath, row.ChainId);
            if (chain is null)
            {
                error = "动作链不存在：" + row.ChainId;
            }
            else
            {
                ChainJsonResult result = await _bridge.RunAsync(chain.ChainJson, _cts.Token).ConfigureAwait(false);
                if (!result.Ok)
                {
                    error = "动作链执行失败（exit " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "）";
                }
            }
        }
        catch (OperationCanceledException)
        {
            error = "已取消";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        string duration = (DateTime.Now - started).TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        if (error is null)
        {
            AppDbLog.Info("task", "任务「" + row.Name + "」执行成功，耗时 " + duration + " 秒。");
            McpLog.Info("定时任务完成：" + row.Name);
        }
        else
        {
            AppDbLog.Error("task", "任务「" + row.Name + "」执行失败：" + error);
            McpLog.Warn("定时任务失败：" + row.Name + "：" + error);
        }

        if (!manual)
        {
            try
            {
                DateTime? next = ScheduledTaskStore.ComputeNextRun(
                    row.ScheduleType, row.DayOfWeek, row.DayOfMonth, row.TimeOfDay, DateTime.Now);
                ScheduledTaskStore.MarkRun(databasePath, row.TaskId, error is null ? "success" : "failure", FormatLocal(next));
            }
            catch (Exception ex)
            {
                McpLog.Warn("更新定时任务运行状态失败：" + ex.Message);
            }
        }

        return error;
    }

    private async Task<bool> TryBeginRunAsync(string taskId)
    {
        await _runningGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return _runningTasks.Add(taskId);
        }
        finally
        {
            _runningGate.Release();
        }
    }

    private async Task EndRunAsync(string taskId)
    {
        await _runningGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _runningTasks.Remove(taskId);
        }
        finally
        {
            _runningGate.Release();
        }
    }

    private (string? DataDirectory, string? DatabasePath) ResolveStorage()
    {
        try
        {
            string directory = McpSettingsStore.EffectiveDataDirectory(_settingsProvider());
            if (string.IsNullOrWhiteSpace(directory))
            {
                return (null, null);
            }

            return (directory, LingoDatabase.GetDatabasePath(directory));
        }
        catch
        {
            return (null, null);
        }
    }

    internal static DateTime? ParseLocal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateTime value) ? value : null;
    }

    internal static string? FormatLocal(DateTime? time)
    {
        return time is null ? null : time.Value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(20));
        }
        catch
        {
            // ignore loop teardown failures
        }

        _cts.Dispose();
        _runningGate.Dispose();
    }
}
