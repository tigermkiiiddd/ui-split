using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SpritePipeline.Core.Agent;
using SpritePipeline.Core.Store;

namespace UiSplitServer.Db;

/// <summary>
/// StudioDb 的 Agent 会话存储分部（Core 接口 → SQLite）。
/// 三张表（schema 见基类 EnsureSchema）：agent_sessions（元数据行）/ agent_session_messages（展示轨，seq 升序）
/// / agent_session_llm_log（模型回放轨，seq 升序）。两轨正文都是 JSON 文档列——消息形状变化不动库。
/// 两轨 append-only：唯一写入口是 Append*；截断（rerun/edit）由 TruncateAgentSession 成对裁剪，禁止散处改写。
/// </summary>
public sealed partial class StudioDb : IStudioStore
{
    static readonly JsonSerializerOptions AgentJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // 这些成员名与基类便捷方法不撞名（SaveVersion/SaveVariant 那类才有撞名问题），按隐式接口实现注册为
    // StudioDb 的公开方法——路由层直接调 StudioDb 实例即可，不必经接口强转；IStudioStore 契约照常满足。
    public void CreateAgentSession(AgentSessionRow row)
    {
        lock (_gate)
        {
            try
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO agent_sessions(session_id, screen_id, title, status, created_at, updated_at)
                    VALUES ($id, $s, $title, $status, $created, $updated)
                    """;
                cmd.Parameters.AddWithValue("$id", row.SessionId);
                cmd.Parameters.AddWithValue("$s", row.ScreenId);
                cmd.Parameters.AddWithValue("$title", row.Title);
                cmd.Parameters.AddWithValue("$status", row.Status);
                cmd.Parameters.AddWithValue("$created", row.CreatedAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$updated", row.UpdatedAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                throw new InvalidOperationException($"会话已存在: {row.SessionId}", ex);
            }
        }
    }

    public List<AgentSessionRow> ListAgentSessions(string? screenId)
    {
        lock (_gate)
        {
            var list = new List<AgentSessionRow>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT s.session_id, s.screen_id, s.title, s.status, s.created_at, s.updated_at,
                  (SELECT COUNT(*) FROM agent_session_messages m WHERE m.session_id = s.session_id),
                  (SELECT COUNT(*) FROM agent_session_llm_log l WHERE l.session_id = s.session_id)
                FROM agent_sessions s
                WHERE ($s0 IS NULL OR s.screen_id = $s0)
                ORDER BY s.updated_at DESC
                """;
            cmd.Parameters.AddWithValue("$s0", (object?)screenId ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadAgentSessionRow(r));
            return list;
        }
    }

    public AgentSessionRow? GetAgentSessionRow(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT s.session_id, s.screen_id, s.title, s.status, s.created_at, s.updated_at,
                  (SELECT COUNT(*) FROM agent_session_messages m WHERE m.session_id = s.session_id),
                  (SELECT COUNT(*) FROM agent_session_llm_log l WHERE l.session_id = s.session_id)
                FROM agent_sessions s WHERE s.session_id = $id
                """;
            cmd.Parameters.AddWithValue("$id", sessionId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadAgentSessionRow(r) : null;
        }
    }

    public bool AgentSessionIdTaken(string sessionId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM agent_sessions WHERE session_id = $id";
            cmd.Parameters.AddWithValue("$id", sessionId);
            return cmd.ExecuteScalar() != null;
        }
    }

    public bool DeleteAgentSession(string sessionId)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            long deleted;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM agent_sessions WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$id", sessionId);
                deleted = cmd.ExecuteNonQuery();
            }
            if (deleted == 0)
            {
                // 未命中 = 整笔不动作。
                tx.Commit();
                return false;
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM agent_session_messages WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM agent_session_llm_log WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        }
    }

    /// <summary>占位对话改挂到新建的真实界面（agent 在占位对话上建界面后）。唯一入口：只从占位（NoScreenId）出发，
    /// 已在真实界面的对话不动（对话按界面隔离）。两轨日志不动；不在占位上返回 false。</summary>
    public bool MoveAgentSession(string sessionId, string screenId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE agent_sessions SET screen_id = $s WHERE session_id = $id AND screen_id = $from";
            cmd.Parameters.AddWithValue("$s", screenId);
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$from", AgentTools.NoScreenId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public void TouchAgentSession(string sessionId, long nowUnixSeconds)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE agent_sessions SET updated_at = $now WHERE session_id = $id";
            cmd.Parameters.AddWithValue("$now", nowUnixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void AppendAgentMessage(string sessionId, AgentChatMessage message)
    {
        lock (_gate)
        {
 
            using var tx = _conn.BeginTransaction();
            long seq;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO agent_session_messages(session_id, seq, role, json, created_at)
                    SELECT $id,
                           COALESCE((SELECT MAX(seq) FROM agent_session_messages WHERE session_id = $id), 0) + 1,
                           $role, $json,
                           $created
                    """;
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.Parameters.AddWithValue("$role", message.Role);
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(message, AgentJsonOpts));
                cmd.Parameters.AddWithValue("$created", message.CreatedAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT MAX(seq) FROM agent_session_messages WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$id", sessionId);
                seq = Convert.ToInt64(cmd.ExecuteScalar());
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE agent_sessions SET updated_at = $now WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            _ = seq; // seq 由 (session_id, seq) 主键保证单调；调用方按时间序读回
        }
    }

    public AgentSessionMessagesPage ListAgentMessages(string sessionId, int? since, string? lastId)
    {
        lock (_gate)
        {
            var meta = GetAgentSessionRow(sessionId)
                ?? throw new InvalidOperationException("session not found: " + sessionId);
            var all = new List<AgentChatMessage>();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT json FROM agent_session_messages WHERE session_id = $id ORDER BY seq";
                cmd.Parameters.AddWithValue("$id", sessionId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    try
                    {
                        var m = JsonSerializer.Deserialize<AgentChatMessage>(r.GetString(0), AgentJsonOpts);
                        if (m != null) all.Add(m);
                    }
                    catch (JsonException ex)
                    {
                        // 单条坏档不拖垮整轨：跳过并记日志（少一张卡，会话其余完好）。
                        SpritePipeline.Core.Logging.PipeLog.Error("Db", $"agent 消息反序列化失败，跳过: {ex.Message}");
                    }
                }
            }

            var total = all.Count;
            // 游标校验：since 落在 [0, total] 且第 since-1 条 id 对得上 lastId 才算增量命中；
            // 对不上（截断/重发改写过历史）或缺参 = 全量（Reset=true），前端自然回落。
            var incremental = since is { } s && s >= 0 && s <= total
                && (s == 0 || (lastId != null && s - 1 < total && all[s - 1].Id == lastId));
            var items = incremental
                ? all.GetRange(Math.Min(since!.Value, total), total - Math.Min(since.Value, total))
                : all;
            return new AgentSessionMessagesPage
            {
                Meta = meta.ToMeta(),
                Messages = items,
                Total = total,
                Reset = !incremental,
            };
        }
    }

    public void AppendAgentLlm(string sessionId, AgentLlmMessage entry)
    {
        lock (_gate)
        {
 
            using var tx = _conn.BeginTransaction();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO agent_session_llm_log(session_id, seq, json)
                    SELECT $id,
                           COALESCE((SELECT MAX(seq) FROM agent_session_llm_log WHERE session_id = $id), 0) + 1,
                           $json
                    """;
                cmd.Parameters.AddWithValue("$id", sessionId);
                // 看图附图不落库（2026-11-29 决定）：唯一写入口统一剥离，运行/导入/恢复同口径。
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(AgentSessionOps.StripImagesForLog(entry), AgentJsonOpts));
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE agent_sessions SET updated_at = $now WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<AgentLlmMessage> ListAgentLlm(string sessionId)
    {
        lock (_gate)
        {
 
            var list = new List<AgentLlmMessage>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT json FROM agent_session_llm_log WHERE session_id = $id ORDER BY seq";
            cmd.Parameters.AddWithValue("$id", sessionId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try
                {
                    var m = JsonSerializer.Deserialize<AgentLlmMessage>(r.GetString(0), AgentJsonOpts);
                    if (m != null) list.Add(m);
                }
                catch (JsonException ex)
                {
                    SpritePipeline.Core.Logging.PipeLog.Error("Db", $"agent LLM 日志反序列化失败，跳过: {ex.Message}");
                }
            }
            return list;
        }
    }

    public void TruncateAgentSession(string sessionId, int keepMessages, int keepLlm)
    {
        lock (_gate)
        {
 
            using var tx = _conn.BeginTransaction();
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM agent_session_messages
                    WHERE session_id = $id AND seq > $keep
                    """;
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.Parameters.AddWithValue("$keep", keepMessages);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM agent_session_llm_log
                    WHERE session_id = $id AND seq > $keep
                    """;
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.Parameters.AddWithValue("$keep", keepLlm);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE agent_sessions SET updated_at = $now WHERE session_id = $id";
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// 一次性清理（2026-11-29）：历史 LLM 日志里的看图附图 image_url 部件改写为占位文本，回收 data URI 体积。
    /// 幂等：改过的行不再含 image_url，之后启动不再命中。仅本子项目的 §3 例外（用户决定，见 devlog）。
    /// </summary>
    void MigrateAgentLlmImages(SqliteTransaction tx)
    {
        var rows = new List<(string SessionId, long Seq, string Json)>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT session_id, seq, json FROM agent_session_llm_log WHERE json LIKE '%image_url%'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), r.GetInt64(1), r.GetString(2)));
        }
        var cleaned = 0;
        foreach (var row in rows)
        {
            AgentLlmMessage? entry;
            try { entry = JsonSerializer.Deserialize<AgentLlmMessage>(row.Json, AgentJsonOpts); }
            catch (JsonException ex)
            {
                SpritePipeline.Core.Logging.PipeLog.Error("Db", $"看图附图清理：LLM 日志行反序列化失败，跳过 {row.SessionId}#{row.Seq}: {ex.Message}");
                continue;
            }
            if (entry == null) continue;
            var stripped = AgentSessionOps.StripImagesForLog(entry);
            if (ReferenceEquals(stripped, entry)) continue;
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE agent_session_llm_log SET json = $json WHERE session_id = $id AND seq = $seq";
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(stripped, AgentJsonOpts));
            cmd.Parameters.AddWithValue("$id", row.SessionId);
            cmd.Parameters.AddWithValue("$seq", row.Seq);
            cmd.ExecuteNonQuery();
            cleaned++;
        }
        if (cleaned > 0) SpritePipeline.Core.Logging.PipeLog.Info("Db", $"agent LLM 日志：{cleaned} 条历史看图附图已改写为占位文本");
    }

    static AgentSessionRow ReadAgentSessionRow(SqliteDataReader r)
        => new()
        {
            SessionId = r.GetString(0),
            ScreenId = r.IsDBNull(1) ? "" : r.GetString(1),
            Title = r.GetString(2),
            Status = r.GetString(3),
            CreatedAt = long.TryParse(r.GetString(4), out var c) ? c : 0,
            UpdatedAt = long.TryParse(r.GetString(5), out var u) ? u : 0,
            MessageCount = r.GetInt32(6),
            LlmCount = r.GetInt32(7),
        };
}
