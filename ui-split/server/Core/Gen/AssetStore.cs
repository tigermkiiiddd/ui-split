using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.Gen;

/// <summary>
/// 变体资产存储（按 screen 归档）：字节落 ui-split 自己的资产文件夹，一个 screen 一个文件夹——
/// &lt;资产根&gt;/&lt;media&gt;/&lt;screen前缀&gt;/&lt;screen前缀&gt;_&lt;序号&gt;.&lt;ext&gt;（布局见 AssetPaths）,
/// 索引(variants 表,rel_path=资产根相对路径)经 IStudioStore 登记。
/// variantId 字符串形状 scr_&lt;screenId&gt;/content/task/v0.png(前端零感知);
/// 资产根（&lt;uiSplitRoot&gt;/.gen/assets）由宿主构造时注入——单工具单根,不再按项目注册表解析。
/// </summary>
public sealed class AssetStore
{
    const string Module = "Assets";

    readonly IStudioStore _store;
    readonly string _root;
    readonly Server.EventHub? _events;

    /// <summary>store = variants 索引;root = 资产字节根绝对路径（uiSplitRoot/.gen/assets）;
    /// events = 变更事件总线(可选,null 不播,测试友好)。</summary>
    public AssetStore(IStudioStore store, string root, Server.EventHub? events = null)
    {
        _store = store;
        _root = root;
        _events = events;
    }

    /// <summary>资产根绝对路径（预览等旁路直写场景用）。</summary>
    public string ResolveRootAbs() => _root;

    /// <summary>保存一份变体字节:写文件 + SaveVariant 索引,返回 id。</summary>
    public VariantId Save(
        string screenId, string contentId,
        string taskId, int variantIndex, byte[] bytes, string ext, bool publishChange = true,
        AssetKind kind = AssetKind.Output)
    {
        RequireSafePathSegment(contentId, nameof(contentId));
        RequireSafePathSegment(taskId, nameof(taskId));
        var id = new VariantId(screenId, contentId, taskId, variantIndex, ext);
        var existing = _store.GetVariant(id.ToString());
        if (existing != null)
        {
            // 变体 id 嵌着 taskId，taskId 全进程唯一，所以同一个 id 再来一次必是撞号或重复提交。
            // 绝不"返回既有 id 假装存了"：调用方会把旧资产当成这次的产物，新产物静默丢失。
            var message = $"变体 id 已存在，拒绝覆盖或复用既有资产: {id}（既有 rel_path={existing.RelPath}）";
            PipeLog.Error(Module, message);
            throw new InvalidOperationException(message);
        }
        // 恢复/导入会带入旧库的 task_<n>：先把任务序号推过它，后续分配才不会撞号（序号库内只增不减）。
        TaskIdSequence.AdvancePast(_store, taskId);
        var allocation = _store.AllocateAssetSequence(screenId, PrefixOf(screenId));
        var rel = RelPath(id, allocation.Prefix, allocation.Sequence, kind);
        return WriteAndIndex(id, rel, MediaOf(ext), bytes, publishChange);
    }

    /// <summary>
    /// 内容寻址保存（素材登记）：id 的 taskId 段是 "ref_&lt;字节哈希&gt;"，同字节必同 id，重复登记天然幂等——
    /// 这是唯一允许"id 已存在 = 成功"的入口。既有且文件在 → 直接返回既有 id（字节必然相同）；
    /// 索引在但文件缺 → 重新分配当前 screen 平铺路径补写（不探测、不复活旧路径）。
    /// 任务产物走 <see cref="Save"/>：那里 id 已存在一律是撞号，必须报错。
    /// </summary>
    public VariantId SaveContentAddressed(
        string screenId, string contentId, string contentHash, byte[] bytes, string ext, AssetKind kind = AssetKind.Output)
    {
        var taskSegment = "ref_" + contentHash;
        RequireSafePathSegment(contentId, nameof(contentId));
        RequireSafePathSegment(taskSegment, nameof(contentHash));
        var id = new VariantId(screenId, contentId, taskSegment, 0, ext);
        var existing = _store.GetVariant(id.ToString());
        if (existing != null)
        {
            if (File.Exists(Path.Combine(_root, existing.RelPath))) return id;
            PipeLog.Warn(Module, $"素材登记：变体索引已存在但文件缺失，重新分配当前 screen 平铺路径: {id}");
        }
        var allocation = _store.AllocateAssetSequence(screenId, PrefixOf(screenId));
        return WriteAndIndex(id, RelPath(id, allocation.Prefix, allocation.Sequence, kind), MediaOf(ext), bytes, publishChange: true);
    }

    /// <summary>批量写入全部完成后统一通知一次资产变化，避免逐帧刷新资产树。</summary>
    public void PublishChanged(string screenId) => _events?.Publish("gen", null, screenId);

    /// <summary>screenId → 物理文件名前缀（稳定派生，同 screen 恒同前缀）。</summary>
    internal static string PrefixOf(string screenId)
    {
        var safe = SanitizeFileName(screenId);
        return safe.Length > 0 ? safe : "screen";
    }

    /// <summary>净化用户输入的保存名：去扩展名、路径分隔与非法文件名字符；空则返回空串。</summary>
    public static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "";
        // 先把路径分隔换成下划线，再取无扩展名（否则 GetFileName 会只留最后一段）
        var name = fileName.Trim().Replace('/', '_').Replace('\\', '_');
        name = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(name)) return "";
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        while (name.Contains("__", StringComparison.Ordinal))
            name = name.Replace("__", "_", StringComparison.Ordinal);
        name = name.Trim('_', '.', ' ', '\t');
        if (string.IsNullOrWhiteSpace(name)) return "";
        return name;
    }

    /// <summary>
    /// contentId/taskId 同时是 VariantId 段和物理目录段，必须在所有平台上保持单一安全段。
    /// 不做静默替换：身份字段若非法就由调用方直接改正，避免逻辑 id 与落盘路径暗中分叉。
    /// </summary>
    public static bool IsSafePathSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or "..") return false;
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal)) return false;
        if (value.EndsWith(".", StringComparison.Ordinal) || value.EndsWith(" ", StringComparison.Ordinal)) return false;
        const string invalid = "<>:\"/\\|?*";
        foreach (var c in value)
            if (c < 32 || invalid.IndexOf(c) >= 0) return false;
        var stem = value.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL") return false;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && stem[3] is >= '1' and <= '9') return false;
        return true;
    }

    static void RequireSafePathSegment(string value, string paramName)
    {
        if (!IsSafePathSegment(value))
            throw new ArgumentException($"{paramName} 不是安全的单一路径段: {value}", paramName);
    }

    VariantId WriteAndIndex(VariantId id, string rel, string media, byte[] bytes, bool publishChange)
    {
        var abs = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        try
        {
            using var stream = new FileStream(abs, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (IOException ex)
        {
            PipeLog.Error(Module, $"资产文件已存在或无法安全创建，拒绝覆盖: {abs}", ex);
            throw;
        }
        try
        {
            _store.SaveVariant(new VariantEntry
            {
                VariantId = id.ToString(),
                ScreenId = id.ScreenId,
                RelPath = rel,
                Media = media,
                Bytes = bytes.Length,
                CreatedAt = DateTime.UtcNow,
            });
        }
        catch (Exception ex)
        {
            try { File.Delete(abs); }
            catch (Exception cleanup) { PipeLog.Error(Module, $"资产索引写入失败且新文件清理失败: {abs}", cleanup); }
            PipeLog.Error(Module, $"资产索引写入失败，已清理本次新文件: {abs}", ex);
            throw;
        }
        if (publishChange) PublishChanged(id.ScreenId);
        return id;
    }

    /// <summary>按 id 读字节:索引缺失 / 文件缺失都返回 null。</summary>
    public byte[]? Load(VariantId id)
    {
        var entry = _store.GetVariant(id.ToString());
        if (entry == null) return null;
        var abs = Path.Combine(_root, entry.RelPath);
        return File.Exists(abs) ? File.ReadAllBytes(abs) : null;
    }

    /// <summary>变体 → 磁盘绝对路径(文件存在才返回)。供本机文件直出(FileBodyPath):
    /// HttpServer 按 Range 流式读盘,音视频进度条拖动(seek)依赖 206 响应,整字节返回拖不动。</summary>
    public string? PathOf(VariantId id)
    {
        var entry = _store.GetVariant(id.ToString());
        if (entry == null) return null;
        var abs = Path.Combine(_root, entry.RelPath);
        return File.Exists(abs) ? abs : null;
    }

    /// <summary>
    /// 变体 id → 资产根相对路径：一个 screen 一个文件夹，中间文件（图层、序列帧）进子文件夹。
    /// 布局的唯一定义在 <see cref="AssetPaths.ScreenRelPath"/>。
    /// </summary>
    public static string RelPath(VariantId id, string prefix, long sequence, AssetKind kind = AssetKind.Output)
        => AssetPaths.ScreenRelPath(MediaOf(id.Ext), prefix, sequence, id.Ext, kind);

    /// <summary>
    /// 批量删除变体（索引行 + 物理文件），返回成功删掉索引的个数。
    /// 用于任务中途失败/取消后回收半份产物：这些产物不被任何记录引用，不删就是永久孤儿。
    /// 物理文件删不掉不阻断索引清理（文件残留可事后人工清理，索引残留会让资产系统以为它还在）。
    /// </summary>
    public int DeleteAll(IReadOnlyList<VariantId> ids)
    {
        if (ids == null || ids.Count == 0) return 0;
        var idStrings = ids.Select(i => i.ToString()).ToList();
        List<string> relPaths;
        try
        {
            relPaths = _store.DeleteVariants(idStrings);
        }
        catch (Exception ex)
        {
            PipeLog.Error(Module, $"删除变体索引失败（{ids.Count} 个）", ex);
            return 0;
        }
        var deleted = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            if (i >= relPaths.Count) break;
            var abs = Path.Combine(_root, relPaths[i]);
            try
            {
                if (File.Exists(abs)) File.Delete(abs);
                deleted++;
            }
            catch (Exception ex)
            {
                PipeLog.Warn(Module, $"删除资产文件失败: {abs}（{ex.Message}）");
                deleted++; // 索引已清，文件残留不影响资产树一致性
            }
        }
        if (deleted > 0) _events?.Publish("gen", null, ids[0].ScreenId);
        return deleted;
    }

    /// <summary>扩展名 → 媒体大类:ui-split 只产图片，png/jpeg/jpg/webp→images;未知归 images 并记日志。</summary>
    public static string MediaOf(string ext)
    {
        switch (ext.ToLowerInvariant())
        {
            case "png":
            case "jpeg":
            case "jpg":
            case "webp":
                return "images";
            default:
                PipeLog.Info(Module, $"未知扩展名 .{ext}，媒体大类归 images");
                return "images";
        }
    }
}
