using System;

namespace SpritePipeline.Core.Gen;

/// <summary>
/// 变体稳定 id。编码 screenId/contentId/taskId/variantIndex/扩展名,可序列化为字符串。
/// 格式: "scr_&lt;screenId&gt;/&lt;contentId&gt;/&lt;taskId&gt;/v&lt;N&gt;.&lt;ext&gt;"(如 v0.png / v0.jpeg)。
/// 首段带 scr_ 前缀(老仓库是裸 projectId 段)——同一段形状自证身份,排除本机路径误判也更直接。
/// 扩展名是 id 的一部分:同一路径段下图像变体互不混淆。
/// </summary>
public readonly struct VariantId : IEquatable<VariantId>
{
    /// <summary>variant id 首段前缀（物理目录与字符串形状共用）。</summary>
    public const string ScreenPrefix = "scr_";

    public string ScreenId { get; }
    public string ContentId { get; }
    public string TaskId { get; }
    public int VariantIndex { get; }
    /// <summary>变体文件扩展名(不带点),如 "png" / "jpeg"。</summary>
    public string Ext { get; }

    [System.Text.Json.Serialization.JsonConstructor]
    public VariantId(string screenId, string contentId, string taskId, int variantIndex, string ext)
    {
        ScreenId = screenId;
        ContentId = contentId;
        TaskId = taskId;
        VariantIndex = variantIndex;
        Ext = ext;
    }

    public override string ToString() => $"{ScreenPrefix}{ScreenId}/{ContentId}/{TaskId}/v{VariantIndex}.{Ext}";

    public static VariantId Parse(string s)
        => TryParse(s, out var id) ? id : throw new FormatException("bad VariantId: " + s);

    /// <summary>
    /// 非抛出解析：格式不符返回 false（不抛 FormatException）。
    /// 清理判定"这是不是变体引用"（而非本机路径）走这里，避免第二份形状判据。
    /// </summary>
    public static bool TryParse(string? s, out VariantId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var parts = s.Split('/');
        if (parts.Length != 4) return false;
        // 首段必须是 scr_<screenId>；盘符路径（"D:/a/b/v0.png"）天然不满足这个前缀。
        if (!parts[0].StartsWith(ScreenPrefix, StringComparison.Ordinal)) return false;
        var screenId = parts[0][ScreenPrefix.Length..];
        if (screenId.Length == 0 || parts[1].Length == 0 || parts[2].Length == 0) return false;
        var seg = parts[3];
        var dot = seg.IndexOf('.');
        if (!seg.StartsWith("v", StringComparison.Ordinal) || dot <= 1 || dot == seg.Length - 1) return false;
        if (!int.TryParse(seg[1..dot], out var index)) return false;
        id = new VariantId(screenId, parts[1], parts[2], index, seg[(dot + 1)..]);
        return true;
    }

    public bool Equals(VariantId other) => ToString() == other.ToString();
    public override bool Equals(object? obj) => obj is VariantId id && Equals(id);
    public override int GetHashCode() => ToString().GetHashCode();
    public static bool operator ==(VariantId a, VariantId b) => a.Equals(b);
    public static bool operator !=(VariantId a, VariantId b) => !a.Equals(b);
}
