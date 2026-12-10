using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;

namespace UiSplitServer.Db;

/// <summary>
/// ui-split 的 SQLite 存储。db 当带事务的文档库用：screens/versions/tasks 的内容列存 JSON 字符串。
/// 单连接 + lock 串行化（量级很小，KISS）；进程内唯一实例随 Program 生命周期。
/// </summary>
public sealed partial class StudioDb : IDisposable
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    readonly SqliteConnection _conn;
    readonly object _gate = new();

    StudioDb(SqliteConnection conn) => _conn = conn;

    public static StudioDb Open(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        conn.Open();
        var db = new StudioDb(conn);
        db.EnsureSchema();
        return db;
    }

    public void Dispose()
    {
        lock (_gate) _conn.Dispose();
    }

    void EnsureSchema()
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            Exec("""
                CREATE TABLE IF NOT EXISTS screens (
                  screen_id          TEXT PRIMARY KEY,
                  name               TEXT NOT NULL,
                  current_version_id TEXT,
                  layout_json        TEXT,
                  created_at         TEXT NOT NULL,
                  updated_at         TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS screen_versions (
                  screen_id     TEXT NOT NULL,
                  version_key   TEXT NOT NULL,
                  variant_id    TEXT NOT NULL,
                  layer_doc     TEXT,
                  width         INTEGER NOT NULL,
                  height        INTEGER NOT NULL,
                  created_at    TEXT NOT NULL,
                  PRIMARY KEY (screen_id, version_key)
                );
                CREATE INDEX IF NOT EXISTS idx_versions_screen ON screen_versions(screen_id);
                CREATE TABLE IF NOT EXISTS variants (
                  variant_id TEXT PRIMARY KEY,
                  screen_id  TEXT NOT NULL,
                  rel_path   TEXT NOT NULL,
                  media      TEXT NOT NULL,
                  bytes      INTEGER NOT NULL,
                  created_at TEXT NOT NULL,
                  media_meta TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_variants_screen ON variants(screen_id);
                CREATE TABLE IF NOT EXISTS asset_sequences (
                  screen_id     TEXT NOT NULL,
                  prefix        TEXT NOT NULL,
                  next_sequence INTEGER NOT NULL,
                  PRIMARY KEY (screen_id, prefix)
                );
                CREATE TABLE IF NOT EXISTS tasks (
                  task_id   TEXT PRIMARY KEY,
                  screen_id TEXT,
                  json      TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_tasks_screen ON tasks(screen_id);
                CREATE TABLE IF NOT EXISTS task_sequence (
                  id INTEGER PRIMARY KEY CHECK (id = 1),
                  last_issued INTEGER NOT NULL
                );
                INSERT OR IGNORE INTO task_sequence(id, last_issued) VALUES (1, 0);
                CREATE TABLE IF NOT EXISTS ui_split_jobs (
                  job_id      TEXT PRIMARY KEY,
                  screen_id   TEXT NOT NULL,
                  version_key TEXT NOT NULL,
                  status      TEXT NOT NULL,
                  revision    INTEGER NOT NULL,
                  json        TEXT NOT NULL,
                  created_at  TEXT NOT NULL,
                  updated_at  TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_uisplit_jobs_screen ON ui_split_jobs(screen_id);
                CREATE TABLE IF NOT EXISTS layer_drafts (
                  screen_id   TEXT NOT NULL,
                  version_key TEXT NOT NULL,
                  revision    INTEGER NOT NULL,
                  json        TEXT NOT NULL,
                  updated_at  TEXT NOT NULL,
                  PRIMARY KEY (screen_id, version_key)
                );
                CREATE TABLE IF NOT EXISTS agent_sessions (
                  session_id   TEXT PRIMARY KEY,
                  screen_id    TEXT,
                  title        TEXT NOT NULL,
                  status       TEXT NOT NULL,
                  created_at   TEXT NOT NULL,
                  updated_at   TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_agent_sessions_screen ON agent_sessions(screen_id);
                CREATE TABLE IF NOT EXISTS agent_session_messages (
                  session_id TEXT NOT NULL,
                  seq        INTEGER NOT NULL,
                  role       TEXT NOT NULL,
                  json       TEXT NOT NULL,
                  created_at TEXT NOT NULL,
                  PRIMARY KEY (session_id, seq)
                );
                CREATE TABLE IF NOT EXISTS agent_session_llm_log (
                  session_id TEXT NOT NULL,
                  seq        INTEGER NOT NULL,
                  json       TEXT NOT NULL,
                  PRIMARY KEY (session_id, seq)
                );
                """, tx);
            MigrateDropTenantColumns(tx);
            MigrateGenerateColumns(tx);
            MigrateAgentLlmImages(tx);
            tx.Commit();
            PipeLog.Info("Db", "schema 就绪");
        }
    }

    /// <summary>
    /// 去租户列迁移（本地单用户版，2026-12-10 拆除登录/租户维度）：screens/agent_sessions 曾有
    /// owner_tenant 列（创空间多访客按魔搭账号隔离），本地版数据归属唯一本地用户，列整体拆除。
    /// 旧库经 ALTER TABLE DROP COLUMN 摘列（**行数据一条不删**）；新库建表即无此列，按 PRAGMA 判存在跳过。
    /// </summary>
    void MigrateDropTenantColumns(SqliteTransaction tx)
    {
        DropColumnIfPresent("screens", "owner_tenant", tx);
        DropColumnIfPresent("agent_sessions", "owner_tenant", tx);
    }

    /// <summary>摘列（列不存在即跳过）。PRAGMA table_info 读列名，不靠「ALTER 抛错再吞」判存在。</summary>
    void DropColumnIfPresent(string table, string column, SqliteTransaction tx)
    {
        using (var probe = _conn.CreateCommand())
        {
            probe.Transaction = tx;
            probe.CommandText = $"PRAGMA table_info({table})";
            using var r = probe.ExecuteReader();
            while (r.Read())
                if (!string.Equals(r.GetString(1), column, StringComparison.Ordinal)) continue;
                else
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"ALTER TABLE {table} DROP COLUMN {column}";
                    cmd.ExecuteNonQuery();
                    PipeLog.Info("Db", $"去租户迁移：{table} 摘列 {column}（行数据保留）");
                    return;
                }
        }
    }

    /// <summary>生图簿记列（可空，与版面 JSON 分开存；旧库补列，新库同样经此迁移）。</summary>
    void MigrateGenerateColumns(SqliteTransaction tx)
    {
        foreach (var col in new[] { "gen_task_id", "gen_variant_id", "gen_version_key", "gen_submitted_json" })
            AddColumnIfMissing("screens", col, "TEXT", tx);
    }

    /// <summary>补列（存在即跳过）。PRAGMA table_info 读列名，不靠「ALTER 抛错再吞」判存在。</summary>
    void AddColumnIfMissing(string table, string column, string definition, SqliteTransaction tx)
    {
        using (var probe = _conn.CreateCommand())
        {
            probe.Transaction = tx;
            probe.CommandText = $"PRAGMA table_info({table})";
            using var r = probe.ExecuteReader();
            while (r.Read())
                if (string.Equals(r.GetString(1), column, StringComparison.Ordinal)) return;
        }
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        cmd.ExecuteNonQuery();
        PipeLog.Info("Db", $"租户迁移：{table} 补列 {column}");
    }

    void Exec(string sql, SqliteTransaction tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---------- screens ----------
    //
    // 本地单用户版（2026-12-10 拆除登录/租户维度）：无归属维度，screenId 是聚合根，
    // 其下的版本/变体/作业/草稿都随它归属；HTTP 路由与 Core 服务（经 IStudioStore）共用同一组方法。

    public sealed record ScreenRow(
        string ScreenId, string Name, string? CurrentVersionId, string? LayoutJson,
        string CreatedAt, string UpdatedAt);

    public List<ScreenRow> ListScreens()
        => ListScreensWhere("", _ => { });

    public ScreenRow? GetScreen(string screenId)
        => GetScreenWhere("", cmd => cmd.Parameters.AddWithValue("$id", screenId));

    public ScreenRow CreateScreen(string screenId, string name, string now)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT INTO screens(screen_id, name, created_at, updated_at) VALUES ($id, $name, $created, $updated)";
            cmd.Parameters.AddWithValue("$id", screenId);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$created", now);
            cmd.Parameters.AddWithValue("$updated", now);
            cmd.ExecuteNonQuery();
            return new ScreenRow(screenId, name, null, null, now, now);
        }
    }

    /// <summary>更新界面名。返回是否命中。</summary>
    public bool RenameScreen(string screenId, string name, string now)
        => UpdateScreen("name = $name, updated_at = $now", cmd =>
        {
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", screenId);
        });

    /// <summary>写版面 JSON（agent 画的 JSON bbox 节点）。返回是否命中。</summary>
    public bool SetScreenLayout(string screenId, string? layoutJson, string now)
        => UpdateScreen("layout_json = $layout, updated_at = $now", cmd =>
        {
            cmd.Parameters.AddWithValue("$layout", (object?)layoutJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", screenId);
        });

    /// <summary>删界面及附属（版本行；变体行保留由调用方决定清理）。返回是否命中。</summary>
    public bool DeleteScreen(string screenId)
        => DeleteScreenWhere("screen_id = $id", cmd => cmd.Parameters.AddWithValue("$id", screenId), screenId);

    // ---- 生图簿记（screens.gen_* 列；与版面 JSON 分开存） ----

    public ScreenGenerateState? GetScreenGenerateState(string screenId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT gen_task_id, gen_variant_id, gen_version_key, gen_submitted_json FROM screens WHERE screen_id = $id";
            cmd.Parameters.AddWithValue("$id", screenId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            return new ScreenGenerateState(S(0), S(1), S(2), S(3));
        }
    }

    public bool SetScreenGenerateState(string screenId, ScreenGenerateState state)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE screens SET gen_task_id = $task, gen_variant_id = $variant, gen_version_key = $version, gen_submitted_json = $submitted WHERE screen_id = $id";
            cmd.Parameters.AddWithValue("$id", screenId);
            cmd.Parameters.AddWithValue("$task", (object?)state.TaskId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$variant", (object?)state.VariantId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$version", (object?)state.VersionKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$submitted", (object?)state.SubmittedJson ?? DBNull.Value);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>记当前指针版本。返回是否命中。</summary>
    public bool SetCurrentVersion(string screenId, string versionKey, string now)
        => UpdateScreen("current_version_id = $version, updated_at = $now", cmd =>
        {
            cmd.Parameters.AddWithValue("$version", versionKey);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", screenId);
        });

    List<ScreenRow> ListScreensWhere(string where, Action<SqliteCommand> bind)
    {
        lock (_gate)
        {
            var list = new List<ScreenRow>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT screen_id, name, current_version_id, layout_json, created_at, updated_at FROM screens " + where + " ORDER BY updated_at DESC";
            bind(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadScreenRow(r));
            return list;
        }
    }

    ScreenRow? GetScreenWhere(string extraWhere, Action<SqliteCommand> bind)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT screen_id, name, current_version_id, layout_json, created_at, updated_at FROM screens WHERE screen_id = $id " + extraWhere;
            bind(cmd);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadScreenRow(r) : null;
        }
    }

    bool UpdateScreen(string setClause, Action<SqliteCommand> bind)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE screens SET " + setClause + " WHERE screen_id = $id";
            bind(cmd);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    bool DeleteScreenWhere(string where, Action<SqliteCommand> bind, string screenId)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var deleted = false;
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM screens WHERE " + where;
                bind(cmd);
                deleted = cmd.ExecuteNonQuery() > 0;
            }
            if (!deleted)
            {
                // 未命中（不存在）= 整笔不动作，附属行也不动。
                tx.Commit();
                return false;
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM screen_versions WHERE screen_id = $id";
                cmd.Parameters.AddWithValue("$id", screenId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        }
    }

    static ScreenRow ReadScreenRow(SqliteDataReader r)
        => new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
            r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetString(5));

    // ---------- screen versions ----------

    public sealed record VersionRow(
        string ScreenId, string VersionKey, string VariantId, string? LayerDoc, int Width, int Height, string CreatedAt);

    public void SaveVersion(VersionRow row)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO screen_versions(screen_id, version_key, variant_id, layer_doc, width, height, created_at)
                VALUES ($s, $v, $variant, $doc, $w, $h, $created)
                ON CONFLICT(screen_id, version_key) DO UPDATE SET
                  variant_id = $variant, layer_doc = $doc, width = $w, height = $h
                """;
            cmd.Parameters.AddWithValue("$s", row.ScreenId);
            cmd.Parameters.AddWithValue("$v", row.VersionKey);
            cmd.Parameters.AddWithValue("$variant", row.VariantId);
            cmd.Parameters.AddWithValue("$doc", (object?)row.LayerDoc ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$w", row.Width);
            cmd.Parameters.AddWithValue("$h", row.Height);
            cmd.Parameters.AddWithValue("$created", row.CreatedAt);
            cmd.ExecuteNonQuery();
        }
    }

    public List<VersionRow> ListVersions(string screenId)
    {
        lock (_gate)
        {
            var list = new List<VersionRow>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT screen_id, version_key, variant_id, layer_doc, width, height, created_at FROM screen_versions WHERE screen_id = $s ORDER BY created_at";
            cmd.Parameters.AddWithValue("$s", screenId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new VersionRow(r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6)));
            return list;
        }
    }

    public VersionRow? GetVersion(string screenId, string versionKey)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT screen_id, version_key, variant_id, layer_doc, width, height, created_at FROM screen_versions WHERE screen_id = $s AND version_key = $v";
            cmd.Parameters.AddWithValue("$s", screenId);
            cmd.Parameters.AddWithValue("$v", versionKey);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new VersionRow(r.GetString(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6));
        }
    }

    // ---------- variants（资产索引；字节落 assets 文件夹，库只记索引） ----------

    public sealed record VariantRow(string VariantId, string ScreenId, string RelPath, string Media, long Bytes, string CreatedAt, string? MediaMeta);

    public void SaveVariant(VariantRow row)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO variants(variant_id, screen_id, rel_path, media, bytes, created_at, media_meta)
                VALUES ($id, $s, $rel, $media, $bytes, $created, $meta)
                ON CONFLICT(variant_id) DO UPDATE SET
                  rel_path = $rel, media = $media, bytes = $bytes, media_meta = $meta
                """;
            cmd.Parameters.AddWithValue("$id", row.VariantId);
            cmd.Parameters.AddWithValue("$s", row.ScreenId);
            cmd.Parameters.AddWithValue("$rel", row.RelPath);
            cmd.Parameters.AddWithValue("$media", row.Media);
            cmd.Parameters.AddWithValue("$bytes", row.Bytes);
            cmd.Parameters.AddWithValue("$created", row.CreatedAt);
            cmd.Parameters.AddWithValue("$meta", (object?)row.MediaMeta ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public VariantRow? GetVariant(string variantId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT variant_id, screen_id, rel_path, media, bytes, created_at, media_meta FROM variants WHERE variant_id = $id";
            cmd.Parameters.AddWithValue("$id", variantId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new VariantRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt64(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6));
        }
    }

    /// <summary>资产序号原子自增（内容寻址文件名的序号来源）。</summary>
    public long AllocateAssetSequence(string screenId, string prefix)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO asset_sequences(screen_id, prefix, next_sequence) VALUES ($s, $p, 2)
                ON CONFLICT(screen_id, prefix) DO UPDATE SET next_sequence = next_sequence + 1
                RETURNING next_sequence - 1
                """;
            cmd.Parameters.AddWithValue("$s", screenId);
            cmd.Parameters.AddWithValue("$p", prefix);
            var result = cmd.ExecuteScalar();
            return Convert.ToInt64(result);
        }
    }
}
