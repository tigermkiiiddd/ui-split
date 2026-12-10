using System;
using System.Security.Cryptography;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Canvases;

/// <summary>
/// 草稿像素块（draft-blob:）的唯一读取与登记实现（AGENTS §18：同一动作只能有一套实现）。
///
/// 草稿像素块是编辑器（合并下层、画笔、橡皮、蒙版）写下的未登记像素，文档里以 draft-blob:&lt;hash&gt; 引用。
/// 凡是要把它当成「资产图」用的地方（版本保存、拆 UI 读工作底图、看图合成）都经这里：
/// - 登记口径（contentId = draftlayer-&lt;screenId&gt;，内容寻址）只在这里定义，版本保存与拆 UI 同字节得到同一个变体 id；
/// - 登记幂等：变体 id 由（screenId，内容哈希）决定，块文件名 hash 与资产内容哈希同源（都是 sha256 前 16 位），
///   已登记则直接返回既有变体，不读块文件、不新写文件；
/// - 块文件缺失 = 明确报错，绝不回退到别的像素。
/// 本类无状态，实例由宿主/服务各自持有即可。
/// </summary>
public sealed class DraftBlobAssets
{
    /// <summary>图层资产的 contentId 前缀：同 screen 同字节 = 同一变体 id（版本保存与拆 UI 共用）。</summary>
    public const string LayerContentPrefix = "draftlayer-";

    readonly LayerDraftService _drafts;
    readonly AssetStore _assets;

    public DraftBlobAssets(LayerDraftService drafts, AssetStore assets)
    {
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
    }

    /// <summary>读草稿像素块字节（不登记）。块文件不存在返回 null，由调用方如实报错。</summary>
    public byte[]? ReadBlob(LayerDraftKey key, string hash)
        => _drafts.GetBlob(key.ScreenId, hash);

    /// <summary>
    /// 把草稿像素块登记为图层资产，返回 (变体 id, 是否真的新写了文件)。
    /// 已登记（变体存在且文件在盘上）直接返回既有变体；否则读块字节、校验内容哈希与块文件名一致，再内容寻址落盘。
    /// 块文件缺失且未登记 = InvalidOperationException（不静默给空层）。
    /// </summary>
    public (string VariantId, bool Created) RegisterLayerBlob(LayerDraftKey key, string hash)
    {
        var contentId = LayerContentPrefix + key.ScreenId;
        var predicted = new VariantId(key.ScreenId, contentId, "ref_" + hash, 0, "png");
        if (_assets.PathOf(predicted) != null) return (predicted.ToString(), false);

        var bytes = ReadBlob(key, hash)
                    ?? throw new InvalidOperationException($"草稿像素块缺失: draft-blob:{hash}（screen {key.ScreenId}，像素未登记、块文件已不在）");
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
        if (actualHash != hash)
            throw new InvalidOperationException($"草稿像素块内容与引用不符: draft-blob:{hash} 实际哈希 {actualHash}（块文件被改写？）");

        var id = _assets.SaveContentAddressed(key.ScreenId, contentId, hash, bytes, "png", AssetKind.Layer);
        PipeLog.Info("DraftBlob", $"草稿像素块登记为图层资产 screen={key.ScreenId} hash={hash} variant={id}");
        return (id.ToString(), true);
    }
}
