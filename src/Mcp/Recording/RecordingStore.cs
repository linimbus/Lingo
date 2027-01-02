using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;
using Microsoft.Data.Sqlite;

namespace LingoMcp;

internal sealed class RecordingSessionRow
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StartedAt { get; set; } = string.Empty;
    public string? StoppedAt { get; set; }
    public long DurationMs { get; set; }
    public int EventCount { get; set; }
    public int ActionCount { get; set; }
    public int FrameCount { get; set; }
    public string? StopReason { get; set; }
    public string? SummaryJson { get; set; }
    public string? RecordJson { get; set; }
    public string? Error { get; set; }
}

/// <summary>SQLite persistence and file helpers for operation recording sessions.</summary>
internal static class RecordingStore
{
    public static string RecordingsRoot(string dataDirectory)
    {
        return Path.Combine(dataDirectory, "recordings");
    }

    public static string SessionDirectory(string dataDirectory, string sessionId)
    {
        return Path.Combine(RecordingsRoot(dataDirectory), sessionId);
    }

    public static string RecordJsonPath(string dataDirectory, string sessionId)
    {
        return Path.Combine(SessionDirectory(dataDirectory, sessionId), "record.json");
    }

    public static void CreateSession(string databasePath, string id, string title, string startedAt)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO recording_sessions
                (session_id, title, status, started_at, updated_at)
            VALUES ($id, $title, 'recording', $started, $updated)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$started", startedAt);
        command.Parameters.AddWithValue("$updated", UtcNow());
        command.ExecuteNonQuery();
    }

    public static void MarkSessionAnalyzing(
        string databasePath, string id, string stoppedAt, long durationMs,
        int eventCount, int frameCount, string? stopReason)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE recording_sessions
            SET status = 'analyzing', stopped_at = $stopped, duration_ms = $duration,
                event_count = $events, frame_count = $frames, stop_reason = $reason,
                error = NULL, updated_at = $updated
            WHERE session_id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$stopped", stoppedAt);
        command.Parameters.AddWithValue("$duration", durationMs);
        command.Parameters.AddWithValue("$events", eventCount);
        command.Parameters.AddWithValue("$frames", frameCount);
        command.Parameters.AddWithValue("$reason", (object?)stopReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", UtcNow());
        command.ExecuteNonQuery();
    }

    public static void MarkSessionCompleted(
        string databasePath, string id, string status, int actionCount,
        string summaryJson, string recordJson, string? error)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE recording_sessions
            SET status = $status, action_count = $actions, summary_json = $summary,
                record_json = $record, error = $error, updated_at = $updated
            WHERE session_id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$actions", actionCount);
        command.Parameters.AddWithValue("$summary", summaryJson);
        command.Parameters.AddWithValue("$record", recordJson);
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", UtcNow());
        command.ExecuteNonQuery();
    }

    public static void MarkSessionFailed(string databasePath, string id, string status, string error)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE recording_sessions
            SET status = $status, error = $error, updated_at = $updated
            WHERE session_id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$error", error);
        command.Parameters.AddWithValue("$updated", UtcNow());
        command.ExecuteNonQuery();
    }

    public static void DeleteSession(string databasePath, string id)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteTransaction transaction = connection.BeginTransaction();
        foreach (string table in new[] { "recording_events", "recording_frames" })
        {
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table} WHERE session_id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM recording_sessions WHERE session_id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public static void InsertFrame(string databasePath, string sessionId, FrameMeta frame)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO recording_frames
                (session_id, frame_id, seq, time_ms, captured_at, trigger, file_name, width, height, origin_x, origin_y)
            VALUES ($sid, $fid, $seq, $timeMs, $at, $trigger, $file, $width, $height, $originX, $originY)
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        command.Parameters.AddWithValue("$fid", frame.Id);
        command.Parameters.AddWithValue("$seq", frame.Seq);
        command.Parameters.AddWithValue("$timeMs", frame.TimeMs);
        command.Parameters.AddWithValue("$at", frame.At);
        command.Parameters.AddWithValue("$trigger", frame.Trigger);
        command.Parameters.AddWithValue("$file", frame.File);
        command.Parameters.AddWithValue("$width", frame.Width);
        command.Parameters.AddWithValue("$height", frame.Height);
        command.Parameters.AddWithValue("$originX", frame.OriginX);
        command.Parameters.AddWithValue("$originY", frame.OriginY);
        command.ExecuteNonQuery();
    }

    public static void AppendEvents(string databasePath, string sessionId, IReadOnlyList<RecordedEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO recording_events (session_id, seq, data_json)
            VALUES ($sid, $seq, $json)
            """;
        SqliteParameter sid = command.Parameters.Add("$sid", SqliteType.Text);
        SqliteParameter seq = command.Parameters.Add("$seq", SqliteType.Integer);
        SqliteParameter json = command.Parameters.Add("$json", SqliteType.Text);
        sid.Value = sessionId;
        foreach (RecordedEvent item in events)
        {
            seq.Value = item.Seq;
            json.Value = JsonSerializer.Serialize(item, JsonDefaults.Compact);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public static RecordingSessionRow? GetSession(string databasePath, string id)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = SessionSelectSql + " WHERE session_id = $id LIMIT 1";
        command.Parameters.AddWithValue("$id", id);
        return ReadSession(command);
    }

    public static RecordingSessionRow? GetLatestSession(string databasePath)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = SessionSelectSql + " ORDER BY started_at DESC LIMIT 1";
        return ReadSession(command);
    }

    public static RecordingSessionRow? GetLatestCompletedSession(string databasePath)
    {
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = SessionSelectSql + " WHERE record_json IS NOT NULL ORDER BY started_at DESC LIMIT 1";
        return ReadSession(command);
    }

    public static (int Total, List<RecordingSessionRow> Rows) ListSessions(
        string databasePath, int limit, int offset)
    {
        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(0, offset);
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        int total;
        using (SqliteCommand countCommand = connection.CreateCommand())
        {
            countCommand.CommandText = "SELECT COUNT(*) FROM recording_sessions";
            total = Convert.ToInt32(countCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var rows = new List<RecordingSessionRow>();
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT session_id, title, status, started_at, stopped_at, duration_ms,
                       event_count, action_count, frame_count, stop_reason, summary_json, NULL, error
                FROM recording_sessions
                ORDER BY started_at DESC
                LIMIT $limit OFFSET $offset
                """;
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(ReadSessionRow(reader));
            }
        }

        return (total, rows);
    }

    public static List<string> GetEventJsonStrings(string databasePath, string sessionId)
    {
        var result = new List<string>();
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT data_json FROM recording_events WHERE session_id = $sid ORDER BY seq ASC";
        command.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public static List<FrameMeta> GetFrames(string databasePath, string sessionId)
    {
        var frames = new List<FrameMeta>();
        using SqliteConnection connection = LingoDatabase.Open(databasePath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT frame_id, seq, time_ms, captured_at, trigger, file_name, width, height, origin_x, origin_y
            FROM recording_frames
            WHERE session_id = $sid
            ORDER BY seq ASC
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            frames.Add(new FrameMeta
            {
                Id = reader.GetString(0),
                Seq = reader.GetInt32(1),
                TimeMs = reader.GetInt64(2),
                At = reader.GetString(3),
                Trigger = reader.GetString(4),
                File = reader.GetString(5),
                Width = reader.GetInt32(6),
                Height = reader.GetInt32(7),
                OriginX = reader.GetInt32(8),
                OriginY = reader.GetInt32(9),
            });
        }

        return frames;
    }

    public static JsonObject BuildFullRecord(string databasePath, string recordJson)
    {
        JsonObject record = JsonNode.Parse(recordJson) as JsonObject
            ?? throw new RecordingException("invalid_record", "记录 JSON 已损坏。");
        List<string> eventStrings = GetEventJsonStrings(databasePath, record["id"]?.GetValue<string>() ?? string.Empty);
        var events = new JsonArray();
        foreach (string item in eventStrings)
        {
            JsonNode? node = JsonNode.Parse(item);
            if (node is not null)
            {
                events.Add(node);
            }
        }

        record["events"] = events;
        return record;
    }

    public static byte[] SerializeJson(JsonNode node, bool indented)
    {
        return Encoding.UTF8.GetBytes(node.ToJsonString(indented ? JsonDefaults.Options : JsonDefaults.Compact));
    }

    public static void WriteAtomic(string path, byte[] bytes)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    public static void SaveJpeg(CapturedScreen captured, string path, long quality = 82L)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        int width = captured.Width;
        int height = captured.Height;
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = width * 4;
            for (int row = 0; row < height; row++)
            {
                Marshal.Copy(captured.Bgra, row * rowBytes, IntPtr.Add(data.Scan0, row * data.Stride), rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        ImageCodecInfo? codec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(item => item.FormatID == ImageFormat.Jpeg.Guid);
        if (codec is null)
        {
            bitmap.Save(path, ImageFormat.Jpeg);
            return;
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        bitmap.Save(path, codec, parameters);
    }

    private const string SessionSelectSql = """
        SELECT session_id, title, status, started_at, stopped_at, duration_ms,
               event_count, action_count, frame_count, stop_reason, summary_json, record_json, error
        FROM recording_sessions
        """;

    private static RecordingSessionRow? ReadSession(SqliteCommand command)
    {
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? ReadSessionRow(reader) : null;
    }

    private static RecordingSessionRow ReadSessionRow(SqliteDataReader reader)
    {
        return new RecordingSessionRow
        {
            Id = reader.GetString(0),
            Title = reader.GetString(1),
            Status = reader.GetString(2),
            StartedAt = reader.GetString(3),
            StoppedAt = reader.IsDBNull(4) ? null : reader.GetString(4),
            DurationMs = reader.GetInt64(5),
            EventCount = reader.GetInt32(6),
            ActionCount = reader.GetInt32(7),
            FrameCount = reader.GetInt32(8),
            StopReason = reader.IsDBNull(9) ? null : reader.GetString(9),
            SummaryJson = reader.IsDBNull(10) ? null : reader.GetString(10),
            RecordJson = reader.IsDBNull(11) ? null : reader.GetString(11),
            Error = reader.IsDBNull(12) ? null : reader.GetString(12),
        };
    }

    private static string UtcNow()
    {
        return DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
    }
}
