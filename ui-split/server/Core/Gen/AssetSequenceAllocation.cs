namespace SpritePipeline.Core.Gen;

/// <summary>一次正式资产落盘占用的画布内序号和物理文件名前缀。</summary>
public sealed class AssetSequenceAllocation
{
    public long Sequence { get; init; }
    public string Prefix { get; init; } = "未命名画布";
}
