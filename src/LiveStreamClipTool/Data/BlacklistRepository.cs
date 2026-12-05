// Copyright (c) 2026 cnoctave.top
// SPDX-License-Identifier: GPL-3.0-or-later
// This file is part of LiveStreamClipTool; see LICENSE for the full license text.

using LiveStreamClipTool.Models;

namespace LiveStreamClipTool.Data;

/// <summary>主播黑名单：按 UID 独立存储，不与 streamers 表外键关联，
/// 因此主播被删除时黑名单条目保留，只能在黑名单模块中手动删除。</summary>
public sealed class BlacklistRepository
{
    private readonly Database _db;

    public BlacklistRepository(Database db) => _db = db;

    public List<BlacklistEntry> GetAll()
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, uid, nickname, room_id, reason, created_at
            FROM streamer_blacklist
            ORDER BY id DESC;
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<BlacklistEntry>();
        while (reader.Read())
        {
            list.Add(Map(reader));
        }
        return list;
    }

    public BlacklistEntry? FindByUid(string uid)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, uid, nickname, room_id, reason, created_at
            FROM streamer_blacklist WHERE uid = @uid LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@uid", uid);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    /// <summary>添加（或更新）黑名单条目，按 UID 去重。</summary>
    public BlacklistEntry Add(string uid, string nickname, string roomId, string reason)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        var now = DateTime.Now;
        cmd.CommandText = """
            INSERT INTO streamer_blacklist (uid, nickname, room_id, reason, created_at)
            VALUES (@uid, @nickname, @room, @reason, @created)
            ON CONFLICT(uid) DO UPDATE SET
                nickname = excluded.nickname,
                room_id = excluded.room_id,
                reason = excluded.reason;
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@uid", uid);
        cmd.Parameters.AddWithValue("@nickname", nickname);
        cmd.Parameters.AddWithValue("@room", roomId);
        cmd.Parameters.AddWithValue("@reason", reason);
        cmd.Parameters.AddWithValue("@created", RepoUtil.Fmt(now));
        var id = (long)(cmd.ExecuteScalar() ?? 0L);
        return new BlacklistEntry
        {
            Id = id,
            Uid = uid,
            Nickname = nickname,
            RoomId = roomId,
            Reason = reason,
            CreatedAt = now
        };
    }

    public void Delete(long id)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM streamer_blacklist WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    private static BlacklistEntry Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        Uid = r.GetString(1),
        Nickname = r.GetString(2),
        RoomId = r.GetString(3),
        Reason = r.GetString(4),
        CreatedAt = RepoUtil.Parse(r.GetString(5))
    };
}
