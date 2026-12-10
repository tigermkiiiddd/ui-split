using System;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// Mock 文本 Provider(链路测试/单测用):确定性输出。
/// storyboard 返回 JSON 数组文本,走真实解析路径(顺带覆盖解析器)。
/// </summary>
public sealed class MockTextProvider : ITextProvider, IKeylessProvider
{
    public const string GeneratePrefix = "[生成] ";
    public const string VideoPromptPrefix = "[视频提示词] ";
    public const string ShotImagePromptPrefix = "[分镜图提示词] ";
    public const string OptimizeVideoPromptPrefix = "[优化视频提示词] ";
    public const string OptimizeH3VideoPromptPrefix = "[H3润色视频提示词] ";
    public const string OptimizeH3VideoPromptCnPrefix = "[H3润色视频提示词中文] ";
    public const string OptimizeImagePromptPrefix = "[优化图片提示词] ";
    public const string OptimizeImagePromptMidjourneyPrefix = "[Midjourney润色] ";
    public const string OptimizeImagePromptQwen21Prefix = "[Qwen2.1优化图片提示词] ";
    public const string TranslatePromptPrefix = "[翻译提示词] ";
    public const string LyricsPrefix = "[歌词] ";
    public const string DescribeResult = "像素风格蓝色史莱姆，半透明胶质身体，游戏怪物立绘，干净背景";
    public const string StoryboardResult =
        "[" +
        "{\"camera\":{\"title\":\"神庙外远景\",\"shotSize\":\"远景\",\"description\":\"神庙正门外的石阶下方，贴近地面的低位，朝门洞仰拍\"},\"intent\":{\"directorPurpose\":\"先把人物压进远大于他的危险空间\",\"directorTechnique\":\"远景缓慢推近，让神庙逐步吞没人物\",\"cutReason\":\"人物触及门前危险边界时切\"},\"continuity\":{\"in\":\"剑士站在神庙外，剑在鞘中\",\"out\":\"剑士走到门前，右手按住剑柄\"},\"visual\":{\"description\":\"废弃神庙前的剑士剪影走到门前，黄昏逆光，尘雾弥漫\",\"shotSize\":\"远景\",\"lens\":\"24mm\",\"cameraMove\":\"缓慢推近\",\"lighting\":\"黄昏逆光，冷蓝灰调\",\"styleOverride\":null},\"timing\":{\"durationSec\":5},\"audio\":{\"sfx\":\"风声与远处乌鸦\",\"dialogue\":null}}," +
        "{\"camera\":{\"title\":\"门内正面\",\"shotSize\":\"中景\",\"description\":\"神庙门内两步处，与剑士胸口同高，正对门口朝外拍\"},\"intent\":{\"directorPurpose\":\"让剑士主动接管局面\",\"directorTechnique\":\"固定中景承接拔剑动作，让火光击中剑刃\",\"cutReason\":\"拔剑完成后切向其视线对象\"},\"continuity\":{\"in\":\"剑士右手按住剑柄，面向神庙内部\",\"out\":\"长剑已经出鞘，剑尖指向前方\"},\"visual\":{\"description\":\"剑士拔剑，剑刃反射火光，火花四溅\",\"shotSize\":\"中景\",\"lens\":\"50mm\",\"cameraMove\":\"固定\",\"lighting\":\"火光暖调，高反差\",\"styleOverride\":null},\"timing\":{\"durationSec\":3},\"audio\":{\"sfx\":\"金属出鞘声\",\"dialogue\":\"剑士：让开。\"}}," +
        "{\"camera\":{\"title\":\"门内正面\",\"shotSize\":\"中景\",\"description\":\"神庙门内两步处，与剑士胸口同高，正对门口朝外拍\"},\"intent\":{\"directorPurpose\":\"揭示敌人数量超出预期\",\"directorTechnique\":\"眼部特写以瞳孔倒影压入敌军规模\",\"cutReason\":\"用主观反应完成规模揭示\"},\"continuity\":{\"in\":\"剑士持剑指向前方，敌军位于视线方向\",\"out\":\"剑士保持持剑姿态，呼吸变重\"},\"visual\":{\"description\":\"剑士眼睛保持正视，瞳孔中映出敌军，浅景深\",\"shotSize\":\"特写\",\"lens\":\"85mm\",\"cameraMove\":\"固定\",\"lighting\":\"冷光侧打\",\"styleOverride\":null},\"timing\":{\"durationSec\":2},\"audio\":{\"sfx\":\"死寂，仅余呼吸声\",\"dialogue\":null}}" +
        "]";

    public string Adapter => "mock_text";

    public Task<string> ChatAsync(
        TextChatRequest request, Provider provider, ProviderModel model, ProviderSecret secret, CancellationToken ct = default)
    {
        return Task.FromResult(request.Action switch
        {
            "storyboard" => StoryboardResult,
            "describe" => DescribeResult,
            "generate" => GeneratePrefix + "[" + provider.ProviderId + "/" + request.Model + "] " + request.UserText,
            "videoPrompt" => VideoPromptPrefix + request.UserText,
            "shotImagePrompt" => ShotImagePromptPrefix + request.UserText,
            "optimizeVideoPrompt" => OptimizeVideoPromptPrefix + request.UserText,
            // H3 润色双轨回显:把路由追加的构思后缀轨别编进输出,供测试断言(思考区轨=[think:block],原生推理轨=[think:native])。
            "optimizeH3VideoPrompt" => OptimizeH3VideoPromptPrefix
                + (request.SystemPrompt.Contains("<构思>") ? "[think:block] "
                    : request.SystemPrompt.Contains("原生推理") ? "[think:native] "
                    : "")
                + request.UserText,
            // 中文成稿版同轨别回显(与英文版共用构思后缀,轨别断言口径一致)。
            "optimizeH3VideoPromptCn" => OptimizeH3VideoPromptCnPrefix
                + (request.SystemPrompt.Contains("<构思>") ? "[think:block] "
                    : request.SystemPrompt.Contains("原生推理") ? "[think:native] "
                    : "")
                + request.UserText,
            "optimizeImagePrompt" => OptimizeImagePromptPrefix + request.UserText,
            "optimizeImagePromptMidjourney" => OptimizeImagePromptMidjourneyPrefix + request.UserText,
            // Qwen 2.1 轨:把轨别编进输出供测试断言(系统提示确实换成该轨模板时=[skill:qwen21]),
            // 并回传模板约定的 wh_ratio 末行,覆盖前端剥离路径。
            "optimizeImagePromptQwen21" => OptimizeImagePromptQwen21Prefix
                + (request.SystemPrompt.Contains("Image Prompt Rewriting Expert") ? "[skill:qwen21] " : "[skill:?] ")
                + request.UserText
                + QwenRatioSuffix(request.UserText),
            "translatePrompt" => TranslatePromptPrefix + request.UserText,
            "lyrics" => LyricsPrefix + request.UserText,
            _ => throw new InvalidOperationException($"未知 action: {request.Action}"),
        });
    }

    /// <summary>Qwen 2.1 轨:模板约定「面板比例自由时在描述后另起一行 wh_ratio: X:Y」，空草稿不给比例行。</summary>
    static string QwenRatioSuffix(string userText)
        => string.IsNullOrWhiteSpace(userText) ? "" : "\n\nwh_ratio: 2:3";
}
