namespace SpritePipeline.Core.Tasks;

public enum TaskStatus
{
    Pending,
    Running,
    /// <summary>厂商已成功,正在取回产物字节(下载阶段单独立相——厂商成功 ≠ 我们拿到图)。</summary>
    Downloading,
    Done,
    Failed,
    Cancelled,
}
