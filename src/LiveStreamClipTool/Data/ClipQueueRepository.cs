// Copyright (c) 2026 cnoctave.top
// SPDX-License-Identifier: GPL-3.0-or-later
// This file is part of LiveStreamClipTool; see LICENSE for the full license text.

using System.Text.Json;

namespace LiveStreamClipTool.Data;

public sealed record QueueTask(
    long Id, string TaskType, long? RecordingId, long? ClipId, string Payload);

/// <summary>合并切片任务的参数：待合并切片 id、主播、序号与输出路径。</summary>
public sealed class MergePayload
{
    public List<long> ClipIds { get; set; } = new();
    public long StreamerId { get; set; }
    public string StreamerNickname { get; set; } = "";
    public int Sequence { get; set; }
    public string OutputPath { get; set; } = "";
    /// <summary>选中项里时间最晚的切片时间；合并结果排在它之后一位。</summary>
    public DateTime AnchorClipTime { get; set; }

    public string Serialize() => JsonSerializer.Serialize(this);

    public static MergePayload? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<MergePayload>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// 自动切片与语音转文字共用的串行任务队列。
/// task_type=slice 时只带 recording_id，task_type=transcribe 时只带 clip_id。
/// </summary>
public sealed class ClipQueueRepository
{
    private readonly Database _db;

    public ClipQueueRepository(Database db) => _db = db;

    /// <summary>同一段录播只入队一次；失败过的任务再次入队时重置为 pending。</summary>
    public void EnqueueSlice(long recordingId)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        var now = RepoUtil.Fmt(DateTime.Now);
        cmd.CommandText = """
            INSERT OR IGNORE INTO clip_queue
                (task_type, recording_id, status, attempts, last_error, created_at, updated_at)
            VALUES ('slice', @rid, 'pending', 0, '', @now, @now);

            UPDATE clip_queue
            SET status = 'pending', last_error = '', updated_at = @now
            WHERE task_type = 'slice' AND recording_id = @rid AND status = 'error';
            """;
        cmd.Parameters.AddWithValue("@rid", recordingId);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.ExecuteNonQuery();
    }

    /// <summary>同一片切只保留一个识别任务；已存在时不重复入队。</summary>
    public bool EnqueueTranscribe(long clipId)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        var now = RepoUtil.Fmt(DateTime.Now);
        cmd.CommandText = """
            INSERT OR IGNORE INTO clip_queue
                (task_type, clip_id, status, attempts, last_error, created_at, updated_at)
            VALUES ('transcribe', @cid, 'pending', 0, '', @now, @now);
            """;
        cmd.Parameters.AddWithValue("@cid", clipId);
        cmd.Parameters.AddWithValue("@now", now);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>合并切片任务插到队列首位：用小于现有所有任务 id 的 id 入队。</summary>
    public void EnqueueMerge(MergePayload payload)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        var now = RepoUtil.Fmt(DateTime.Now);
        cmd.CommandText = """
            INSERT INTO clip_queue
                (id, task_type, payload, status, attempts, last_error, created_at, updated_at)
            VALUES ((SELECT COALESCE(MIN(id), 0) - 1 FROM clip_queue),
                    'merge', @payload, 'pending', 0, '', @now, @now);
            """;
        cmd.Parameters.AddWithValue("@payload", payload.Serialize());
        cmd.Parameters.AddWithValue("@now", now);
        cmd.ExecuteNonQuery();
    }

    public QueueTask? GetNextPending()
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_type, recording_id, clip_id, COALESCE(payload, '') FROM clip_queue
            WHERE status = 'pending' ORDER BY id ASC LIMIT 1;
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }
        return new QueueTask(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.GetString(4));
    }

    public (long Id, string Status, string LastError)? FindByClip(long clipId)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, status, last_error FROM clip_queue
            WHERE task_type = 'transcribe' AND clip_id = @cid
            ORDER BY id DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@cid", clipId);
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? (reader.GetInt64(0), reader.GetString(1), reader.GetString(2))
            : null;
    }

    public void DeleteByClip(long clipId)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM clip_queue WHERE task_type = 'transcribe' AND clip_id = @cid;";
        cmd.Parameters.AddWithValue("@cid", clipId);
        cmd.ExecuteNonQuery();
    }

    public void MarkRunning(long id) => SetStatus(id, "running", null, bumpAttempts: false);

    public void MarkDone(long id) => SetStatus(id, "done", null, bumpAttempts: false);

    public void MarkError(long id, string error) =>
        SetStatus(id, "error", error, bumpAttempts: true);

    /// <summary>程序异常退出时 running 任务没有机会收尾，下次启动重新排队。</summary>
    public void ResetRunning()
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE clip_queue SET status = 'pending', updated_at = @now
            WHERE status = 'running';
            """;
        cmd.Parameters.AddWithValue("@now", RepoUtil.Fmt(DateTime.Now));
        cmd.ExecuteNonQuery();
    }

    public bool HasPending()
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM clip_queue WHERE status = 'pending' LIMIT 1;";
        return cmd.ExecuteScalar() is not null;
    }

    public int CountPending()
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM clip_queue WHERE status = 'pending';";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    /// <summary>清空等待执行的任务；running 任务保留，执行完自然出队。</summary>
    public int ClearPending()
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM clip_queue WHERE status = 'pending';";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>按任务 ID 直接删除（含 running 状态）；用于 ffmpeg 报错等需彻底清除的任务。</summary>
    public void DeleteById(long id)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM clip_queue WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    private void SetStatus(long id, string status, string? error, bool bumpAttempts)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = bumpAttempts
            ? """
              UPDATE clip_queue
              SET status = @status, attempts = attempts + 1, last_error = @err, updated_at = @now
              WHERE id = @id;
              """
            : """
              UPDATE clip_queue
              SET status = @status, updated_at = @now
              WHERE id = @id;
              """;
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@err", error ?? "");
        cmd.Parameters.AddWithValue("@now", RepoUtil.Fmt(DateTime.Now));
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }
}
