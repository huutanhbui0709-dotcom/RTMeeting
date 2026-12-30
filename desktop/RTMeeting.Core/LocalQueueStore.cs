using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RTMeeting.Core;

/// <summary>
/// Persistent SQLite queue for crash recovery, offline upload retries, and verified SHA-256 cleanup.
/// Temp files are deleted ONLY after server confirms upload & checksum match.
/// </summary>
public sealed class LocalQueueStore : IDisposable
{
    private readonly SqliteConnection _conn;

    public LocalQueueStore(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS jobs (
                meeting_id TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                state TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                last_error TEXT,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS verified_uploads (
                meeting_id TEXT NOT NULL,
                r2_key TEXT NOT NULL,
                local_path TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                verified_at TEXT NOT NULL,
                PRIMARY KEY (meeting_id, r2_key)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void UpsertJob(MeetingJob job)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO jobs (meeting_id, payload_json, state, updated_at)
            VALUES ($id, $json, $state, $now)
            ON CONFLICT(meeting_id) DO UPDATE SET
              payload_json = excluded.payload_json,
              state = excluded.state,
              updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$id", job.MeetingId);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(job));
        cmd.Parameters.AddWithValue("$state", job.State);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<MeetingJob> ListPendingJobs()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM jobs WHERE state NOT IN ('completed', 'deleted') ORDER BY updated_at ASC;";
        using var reader = cmd.ExecuteReader();
        var list = new List<MeetingJob>();
        while (reader.Read())
        {
            var job = JsonSerializer.Deserialize<MeetingJob>(reader.GetString(0));
            if (job is not null) list.Add(job);
        }
        return list;
    }

    public void MarkJobState(string meetingId, string state, string? error = null)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            UPDATE jobs
            SET state = $state, attempts = attempts + 1, last_error = $err, updated_at = $now
            WHERE meeting_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", meetingId);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void RecordVerifiedUpload(string meetingId, string r2Key, string localPath, string sha256)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO verified_uploads (meeting_id, r2_key, local_path, sha256, verified_at)
            VALUES ($mid, $key, $path, $sha, $now);
            """;
        cmd.Parameters.AddWithValue("$mid", meetingId);
        cmd.Parameters.AddWithValue("$key", r2Key);
        cmd.Parameters.AddWithValue("$path", localPath);
        cmd.Parameters.AddWithValue("$sha", sha256);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
