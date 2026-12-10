using System;

namespace SpritePipeline.Core.Media;

/// <summary>
/// 提交瞬间冻结的图层条件（mask / guidance 引用）。随请求/任务记录走，不随来源后续编辑漂移——
/// 「重新生成」必须复现当时的条件。
/// 原与 LayerDocReader（画布节点 layerDoc 读取）同文件；ui-split 无画布，读取端不移植，
/// 这里保留纯数据形状供请求/记录/Provider 透传。
/// </summary>
public sealed class LayerSubmissionSet
{
    public static readonly LayerSubmissionSet Empty = new();

    /// <summary>挂了蒙版的图层（一次生成只允许一个）。</summary>
    public MaskEntry[] Masks { get; set; } = Array.Empty<MaskEntry>();

    /// <summary>参与 guidance 熔入的层图引用（按层序）。</summary>
    public string[] GuidanceRefs { get; set; } = Array.Empty<string>();

    public bool IsEmpty => Masks.Length == 0 && GuidanceRefs.Length == 0;

    /// <summary>
    /// 一张蒙版。OwnerRef = 该蒙版所属的参考 id（它所在那张图的 ref id）；
    /// 多参考时它必须是第一张参考，否则提交入口显式报错。
    /// </summary>
    public sealed record MaskEntry(string LayerId, string OwnerRef, string MaskRef);
}
