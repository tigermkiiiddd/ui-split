namespace SpritePipeline.Core.Config;

/// <summary>
/// Provider 下的一个可用模型。Type 决定生命周期(一次性/任务轮询/同步 chat)、
/// 哪类节点能选、能力字段哪些有意义;Adapter 是协议适配器标识(原 profile.kind 下沉到模型级)。
/// </summary>
public sealed class ProviderModel
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>"image" / "video" / "text" / "audio"。</summary>
    public string Type { get; set; } = "";
    /// <summary>mock / openai_image / seedream / seedance_video / runninghub_image_task / runninghub_video_task / runninghub_audio_task / crun_image_task / crun_video_task / mock_text / openai_chat / mock_audio / ark_tts …</summary>
    public string Adapter { get; set; } = "";
    public ModelCapabilities Capabilities { get; set; } = new();
}
