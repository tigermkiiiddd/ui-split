using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;
using SpritePipeline.Core.Tasks;
using CoreScreenRow = SpritePipeline.Core.Store.ScreenRow;
using CoreVersionRow = SpritePipeline.Core.Store.VersionRow;

namespace UiSplitServer.Db;

/// <summary>
/// StudioDb 的 IStudioStore 实现分部（Core 接口 → SQLite）。
/// 表结构与基类 EnsureSchema 一致（tasks/task_sequence/variants/asset_sequences/screens/screen_versions/
/// ui_split_jobs/layer_drafts），列即契约——不新增列，文档形状变化只动 JSON 序列化。
/// screens/versions 的基类行记录与 Core 行记录同形，经 positional record 映射交接（两层各自持有自己的形状）。
/// </summary>
public sealed partial class StudioDb : IStudioStore
{
    long IStudioStore.AllocateTaskSequence()
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE task_sequence SET last_issued = last_issued + 1 WHERE id = 1 RETURNING last_issued";
            var result = cmd.ExecuteScalar();
            return Convert.ToInt64(result);
        }
    }

    void IStudioStore.AdvanceTaskSequenceTo(long issued)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE task_sequence SET last_issued = MAX(last_issued, $n) WHERE id = 1";
            cmd.Parameters.AddWithValue("$n", issued);
            cmd.ExecuteNonQuery();
        }
    }

    void IStudioStore.CreateTask(GenerateRecord r)
    {
        lock (_gate)
        {
            try
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "INSERT INTO tasks(task_id, screen_id, json) VALUES ($id, $s, $json)";
                cmd.Parameters.AddWithValue("$id", r.TaskId);
                cmd.Parameters.AddWithValue("$s", r.ScreenId);
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(r, JsonOpts));
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
            {
                throw new TaskIdConflictException(r.TaskId, ex);
            }
        }
    }

    void IStudioStore.SaveTask(GenerateRecord r)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tasks(task_id, screen_id, json) VALUES ($id, $s, $json)
                ON CONFLICT(task_id) DO UPDATE SET screen_id = $s, json = $json
                """;
            cmd.Parameters.AddWithValue("$id", r.TaskId);
            cmd.Parameters.AddWithValue("$s", r.ScreenId);
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(r, JsonOpts));
            cmd.ExecuteNonQuery();
        }
    }

    List<GenerateRecord> IStudioStore.LoadAllTasks()
    {
        lock (_gate)
        {
            var list = new List<GenerateRecord>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT json FROM tasks ORDER BY rowid";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var rec = JsonSerializer.Deserialize<GenerateRecord>(reader.GetString(0), JsonOpts);
                    if (rec != null) list.Add(rec);
                }
                catch (JsonException ex)
                {
                    // 单条坏档不拖垮恢复：跳过并记日志（记录面板少一条，任务通道不受影响）。
                    PipeLog.Error("Db", $"任务记录反序列化失败，跳过: {ex.Message}");
                }
            }
            return list;
        }
    }

    // ---------- variants ----------

    void IStudioStore.SaveVariant(VariantEntry v)
    {
        SaveVariant(new VariantRow(v.VariantId, v.ScreenId, v.RelPath, v.Media, v.Bytes,
            v.CreatedAt.ToString("o"), null));
    }

    VariantEntry? IStudioStore.GetVariant(string variantId)
    {
        var row = GetVariant(variantId);
        return row == null ? null : ToVariantEntry(row);
    }

    List<VariantEntry> IStudioStore.ListVariants(string screenId)
    {
        lock (_gate)
        {
            var list = new List<VariantEntry>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT variant_id, screen_id, rel_path, media, bytes, created_at, media_meta
                FROM variants WHERE screen_id = $s ORDER BY created_at DESC
                """;
            cmd.Parameters.AddWithValue("$s", screenId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(ToVariantEntry(new VariantRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6))));
            return list;
        }
    }

    List<string> IStudioStore.DeleteVariants(IReadOnlyList<string> variantIds)
    {
        var removed = new List<string>();
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            foreach (var id in variantIds)
            {
                using var cmd = _conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM variants WHERE variant_id = $id RETURNING rel_path";
                cmd.Parameters.AddWithValue("$id", id);
                var result = cmd.ExecuteScalar();
                if (result is string rel) removed.Add(rel);
            }
            tx.Commit();
        }
        return removed;
    }

    static VariantEntry ToVariantEntry(VariantRow row)
        => new()
        {
            VariantId = row.VariantId,
            ScreenId = row.ScreenId,
            RelPath = row.RelPath,
            Media = row.Media,
            Bytes = row.Bytes,
            CreatedAt = DateTime.TryParse(row.CreatedAt, out var at) ? at.ToUniversalTime() : DateTime.UtcNow,
        };

    AssetSequenceAllocation IStudioStore.AllocateAssetSequence(string screenId, string prefix)
        => new() { Sequence = AllocateAssetSequence(screenId, prefix), Prefix = prefix };

    // ---------- screens ----------
    //
    // 显式接口实现：Core 侧行类型（CoreScreenRow）与 StudioDb 侧行类型不同，经 ToCoreScreenRow 转换；
    // 方法本体即 StudioDb 的公开同名方法（本地单用户版单一形状，见 IStudioStore 注释）。

    List<CoreScreenRow> IStudioStore.ListScreens()
        => ListScreens().Select(ToCoreScreenRow).ToList();

    CoreScreenRow? IStudioStore.GetScreen(string screenId)
        => GetScreen(screenId) is { } row ? ToCoreScreenRow(row) : null;

    CoreScreenRow IStudioStore.CreateScreen(string screenId, string name, string now)
        => ToCoreScreenRow(CreateScreen(screenId, name, now));

    bool IStudioStore.DeleteScreen(string screenId) => DeleteScreen(screenId);

    bool IStudioStore.SetScreenLayout(string screenId, string? layoutJson, string now)
        => SetScreenLayout(screenId, layoutJson, now);

    ScreenGenerateState? IStudioStore.GetScreenGenerateState(string screenId)
        => GetScreenGenerateState(screenId);

    bool IStudioStore.SetScreenGenerateState(string screenId, ScreenGenerateState state)
        => SetScreenGenerateState(screenId, state);

    bool IStudioStore.SetCurrentVersion(string screenId, string versionKey, string now)
        => SetCurrentVersion(screenId, versionKey, now);

    static CoreScreenRow ToCoreScreenRow(ScreenRow row)
        => new(row.ScreenId, row.Name, row.CurrentVersionId, row.LayoutJson, row.CreatedAt, row.UpdatedAt);

    // ---------- screen versions ----------

    void IStudioStore.SaveVersion(CoreVersionRow row)
        => SaveVersion(new VersionRow(row.ScreenId, row.VersionKey, row.VariantId, row.LayerDoc, row.Width, row.Height, row.CreatedAt));

    List<CoreVersionRow> IStudioStore.ListVersions(string screenId)
        => ListVersions(screenId).Select(ToCoreVersionRow).ToList();

    CoreVersionRow? IStudioStore.GetVersion(string screenId, string versionKey)
        => GetVersion(screenId, versionKey) is { } row ? ToCoreVersionRow(row) : null;

    static CoreVersionRow ToCoreVersionRow(VersionRow row)
        => new(row.ScreenId, row.VersionKey, row.VariantId, row.LayerDoc, row.Width, row.Height, row.CreatedAt);

    // ---------- 拆 UI 作业 ----------

    UiSplitJobRow? IStudioStore.GetUiSplitJob(string screenId, string jobId)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT job_id, screen_id, version_key, status, revision, json, created_at, updated_at
                FROM ui_split_jobs WHERE job_id = $id AND screen_id = $s
                """;
            cmd.Parameters.AddWithValue("$id", jobId);
            cmd.Parameters.AddWithValue("$s", screenId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadJobRow(r) : null;
        }
    }

    List<UiSplitJobRow> IStudioStore.ListUiSplitJobs(string screenId, string? versionKey)
    {
        lock (_gate)
        {
            var list = new List<UiSplitJobRow>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT job_id, screen_id, version_key, status, revision, json, created_at, updated_at
                FROM ui_split_jobs WHERE screen_id = $s AND ($v IS NULL OR version_key = $v)
                ORDER BY created_at DESC
                """;
            cmd.Parameters.AddWithValue("$s", screenId);
            cmd.Parameters.AddWithValue("$v", (object?)versionKey ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadJobRow(r));
            return list;
        }
    }

    bool IStudioStore.TrySaveUiSplitJob(UiSplitJobRow row, long expectedRevision)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var updated = 0;
            if (expectedRevision == 0)
            {
                // 新建走 insert-only：同号已存在 = 撞建（0 行更新），不覆盖既有作业。
                using var cmd = _conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO ui_split_jobs(job_id, screen_id, version_key, status, revision, json, created_at, updated_at)
                    VALUES ($id, $s, $v, $status, 1, $json, $created, $updated)
                    """;
                cmd.Parameters.AddWithValue("$id", row.JobId);
                cmd.Parameters.AddWithValue("$s", row.ScreenId);
                cmd.Parameters.AddWithValue("$v", row.VersionKey);
                cmd.Parameters.AddWithValue("$status", row.Status);
                cmd.Parameters.AddWithValue("$json", row.Json);
                cmd.Parameters.AddWithValue("$created", row.CreatedAt);
                cmd.Parameters.AddWithValue("$updated", row.UpdatedAt);
                try
                {
                    updated = cmd.ExecuteNonQuery();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    updated = 0; // 同号已存在
                }
            }
            else
            {
                using var cmd = _conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE ui_split_jobs
                    SET version_key = $v, status = $status, revision = $next, json = $json, updated_at = $updated
                    WHERE job_id = $id AND screen_id = $s AND revision = $expected
                    """;
                cmd.Parameters.AddWithValue("$id", row.JobId);
                cmd.Parameters.AddWithValue("$s", row.ScreenId);
                cmd.Parameters.AddWithValue("$v", row.VersionKey);
                cmd.Parameters.AddWithValue("$status", row.Status);
                cmd.Parameters.AddWithValue("$next", expectedRevision + 1);
                cmd.Parameters.AddWithValue("$json", row.Json);
                cmd.Parameters.AddWithValue("$updated", row.UpdatedAt);
                cmd.Parameters.AddWithValue("$expected", expectedRevision);
                updated = cmd.ExecuteNonQuery();
            }
            tx.Commit();
            if (updated > 0) row.Revision = expectedRevision + 1;
            return updated > 0;
        }
    }

    static UiSplitJobRow ReadJobRow(SqliteDataReader r)
        => new()
        {
            JobId = r.GetString(0),
            ScreenId = r.GetString(1),
            VersionKey = r.GetString(2),
            Status = r.GetString(3),
            Revision = r.GetInt64(4),
            Json = r.GetString(5),
            CreatedAt = r.GetString(6),
            UpdatedAt = r.GetString(7),
        };

    // ---------- 版本草稿 ----------

    LayerDraftRow? IStudioStore.GetLayerDraft(string screenId, string versionKey)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT screen_id, version_key, revision, json, updated_at
                FROM layer_drafts WHERE screen_id = $s AND version_key = $v
                """;
            cmd.Parameters.AddWithValue("$s", screenId);
            cmd.Parameters.AddWithValue("$v", versionKey);
            using var r = cmd.ExecuteReader();
            return r.Read() ? ReadDraftRow(r) : null;
        }
    }

    List<LayerDraftRow> IStudioStore.ListLayerDrafts(string screenId)
    {
        lock (_gate)
        {
            var list = new List<LayerDraftRow>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = """
                SELECT screen_id, version_key, revision, json, updated_at
                FROM layer_drafts WHERE screen_id = $s ORDER BY version_key
                """;
            cmd.Parameters.AddWithValue("$s", screenId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadDraftRow(r));
            return list;
        }
    }

    bool IStudioStore.TrySaveLayerDraft(LayerDraftRow draft, long expectedRevision)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            var updated = 0;
            if (expectedRevision == 0)
            {
                using var cmd = _conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO layer_drafts(screen_id, version_key, revision, json, updated_at)
                    VALUES ($s, $v, 1, $json, $updated)
                    """;
                cmd.Parameters.AddWithValue("$s", draft.ScreenId);
                cmd.Parameters.AddWithValue("$v", draft.VersionKey);
                cmd.Parameters.AddWithValue("$json", draft.Json);
                cmd.Parameters.AddWithValue("$updated", draft.UpdatedAt);
                try
                {
                    updated = cmd.ExecuteNonQuery();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    updated = 0; // 同键已存在
                }
            }
            else
            {
                using var cmd = _conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE layer_drafts
                    SET revision = $next, json = $json, updated_at = $updated
                    WHERE screen_id = $s AND version_key = $v AND revision = $expected
                    """;
                cmd.Parameters.AddWithValue("$s", draft.ScreenId);
                cmd.Parameters.AddWithValue("$v", draft.VersionKey);
                cmd.Parameters.AddWithValue("$next", expectedRevision + 1);
                cmd.Parameters.AddWithValue("$json", draft.Json);
                cmd.Parameters.AddWithValue("$updated", draft.UpdatedAt);
                cmd.Parameters.AddWithValue("$expected", expectedRevision);
                updated = cmd.ExecuteNonQuery();
            }
            tx.Commit();
            if (updated > 0) draft.Revision = expectedRevision + 1;
            return updated > 0;
        }
    }

    bool IStudioStore.DeleteLayerDraft(string screenId, string versionKey)
    {
        lock (_gate)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM layer_drafts WHERE screen_id = $s AND version_key = $v";
            cmd.Parameters.AddWithValue("$s", screenId);
            cmd.Parameters.AddWithValue("$v", versionKey);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    static LayerDraftRow ReadDraftRow(SqliteDataReader r)
        => new()
        {
            ScreenId = r.GetString(0),
            VersionKey = r.GetString(1),
            Revision = r.GetInt64(2),
            Json = r.GetString(3),
            UpdatedAt = r.GetString(4),
        };
}
