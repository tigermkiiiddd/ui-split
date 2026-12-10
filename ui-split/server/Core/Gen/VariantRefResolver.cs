using System;

namespace SpritePipeline.Core.Gen;

/// <summary>
/// 变体引用还原（唯一实现，摘自老仓库 MediaRefResolver.TryParseVariantResourceUrl 与
/// VariantReferenceScanner.VariantIdOfRef——老类依赖画布文档，ui-split 只需要「一段引用字符串 → 变体 id」这一步）：
/// 裸变体 id 原样返回；资源直链 <c>/api/gen?id=…</c>（前端持久化图层 url 的形态，含百分号编码与额外参数）解码后返回；
/// 其余（res://、本机路径、blob:、空串）返回 null。
/// 只认裸 id 时，图层位图与蒙版在消费方眼里等于"没人引用"（老仓库 2026-11-11 审计教训）。
/// </summary>
public static class VariantRefResolver
{
    /// <summary>把一条引用字符串还原成变体 id（唯一实现）。不是资产引用返回 null。</summary>
    public static string? VariantIdOfRef(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        if (VariantId.TryParse(reference, out _)) return reference;
        var decoded = TryParseVariantResourceUrl(reference);
        return decoded != null && VariantId.TryParse(decoded, out _) ? decoded : null;
    }

    /// <summary>解析正式资源直链 /api/gen?id=…（允许额外查询参数）；非目标或坏编码返回 null。</summary>
    public static string? TryParseVariantResourceUrl(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var raw = reference.Trim();
        var q = raw.IndexOf('?');
        if (q < 0 || !string.Equals(raw[..q], "/api/gen", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var field in raw[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = field.IndexOf('=');
            if (eq <= 0 || !string.Equals(field[..eq], "id", StringComparison.Ordinal)) continue;
            var encoded = field[(eq + 1)..];
            if (encoded.Length == 0) return null;
            for (var i = 0; i < encoded.Length; i++)
            {
                if (encoded[i] != '%') continue;
                if (i + 2 >= encoded.Length || !IsHex(encoded[i + 1]) || !IsHex(encoded[i + 2])) return null;
                i += 2;
            }
            try { return Uri.UnescapeDataString(encoded); }
            catch (UriFormatException) { return null; }
        }
        return null;
    }

    static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
}
