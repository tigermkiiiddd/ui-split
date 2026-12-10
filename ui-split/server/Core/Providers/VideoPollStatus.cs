namespace SpritePipeline.Core.Providers;

/// <summary>厂商侧任务状态(轮询返回)。原与视频请求同文件；ui-split 只保留任务式图片通道
/// （ImageTaskPollResult 复用本枚举），图片通道能到的相位只有 Pending/Running/Succeeded/Failed。</summary>
public enum VideoPollStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
}
