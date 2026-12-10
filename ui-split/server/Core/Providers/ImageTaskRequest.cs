namespace SpritePipeline.Core.Providers;

using SpritePipeline.Core.Media;
using SpritePipeline.Core.UiSplit;

/// <summary>
/// 任务式图生图请求(厂商侧异步:提交→轮询→取字节)。Provider 各自翻译成自己的 HTTP 请求。
///
/// 与 ImageGenerateRequest 字段集不同:
/// - 不含 Count(任务式一次出一图)
/// - 不含 Extra(任务式无 escape hatch)
/// - Size 语义统一为 "1k"/"2k"/"4k"/"8k" 档位(厂商协议原生枚举)
/// - 加 OutputFormat(png/jpeg)
/// - 加 Width/Height(显式像素,覆盖 Size 档位,供 Atlas 等编辑模型匹配原图尺寸)
/// Model 是用户选的模型身份(虚拟 id),provider 内部翻译成真实 URL。
/// </summary>
public sealed class ImageTaskRequest
{
    public string Prompt { get; set; } = "";
    /// <summary>MOSS 结构化版面（仅声明 layoutPrompt 的模型由 Provider 单点机械翻译为模型输入 JSON；其余模型忽略）。</summary>
    public MossLayoutDoc? Layout { get; init; }
    /// <summary>参考图字节(PNG)。空数组=t2i、非空=i2i。Provider 自己决定怎么传(base64/URL)。</summary>
    public byte[][] Refs { get; set; } = System.Array.Empty<byte[]>();
    /// <summary>提交瞬间冻结的图层条件（mask / guidance），从参考节点的 layerDoc 读；Provider 无承载时由提交服务拒绝。</summary>
    public Media.LayerSubmissionSet Layers { get; set; } = Media.LayerSubmissionSet.Empty;
    /// <summary>用户选的模型身份(虚拟 id,如 "dola-Seedream-5.0-pro")。Provider 内部翻译成真实 endpoint URL。</summary>
    public string Model { get; set; } = "";
    public string Aspect { get; set; } = "1:1";        // "1:1"/"16:9"/...
    /// <summary>分辨率档位,"1k"/"2k"/"4k"/"8k"。Provider 各自映射成 width/height。</summary>
    public string Size { get; set; } = "";
    /// <summary>显式像素宽(覆盖 Size 档位)。Provider 支持 explicit size 时优先用(如 Atlas 编辑模式匹配原图尺寸)。</summary>
    public int? Width { get; set; }
    /// <summary>显式像素高。同 Width。</summary>
    public int? Height { get; set; }
    /// <summary>图片质量档位(如 low/medium/high)。Provider 支持 quality 时透传给厂商。</summary>
    public string? Quality { get; set; }
    /// <summary>模型变体档位(同一 model id 下的通道，如 gpt-image-2-5 的 flare/sunburst)。
    /// null=未选(provider 按自身缺省)；只透传给声明 variantOptions 的模型。</summary>
    public string? Variant { get; set; }
    /// <summary>种子全域 int32 口径(0..2147483647)。null=厂商默认。</summary>
    public int? Seed { get; set; }
    /// <summary>输出格式 png/jpeg/webp。Provider 透传给厂商 outputFormat 字段。</summary>
    public string? OutputFormat { get; set; }
    /// <summary>底色模式(auto/opaque/transparent,transparent=透明底)。仅声明 backgroundOptions 的模型透传。</summary>
    public string? BackgroundMode { get; set; }
    /// <summary>一次生成的张数(n/num_images)。仅 capabilities.MaxCandidates>1 的模型支持;null/1=单图。</summary>
    public int? NumImages { get; set; }
    /// <summary>本地 ComfyUI 图编辑：Krea2EditModelPatch.ref_boost。null=模板默认。合法域 1–6。</summary>
    public int? RefBoost { get; set; }
    /// <summary>本地 ComfyUI 图编辑：Krea2EditModelPatch.ref_boost_a。null=模板默认。合法域 1–6。</summary>
    public int? RefBoostA { get; set; }
    /// <summary>本地 ComfyUI 图片工作流：KSampler.steps（加速档关着时的质量档那一支）。
    /// null=模板默认。合法域由 capabilities.stepsOptions 声明。</summary>
    public int? Steps { get; set; }
    /// <summary>本地 ComfyUI 图片工作流：加速档步数（ComfySwitchNode 的 on_true 支，与 <see cref="Steps"/>
    /// 是两条独立的步数节点，互不覆盖）。null=模板默认。合法域由 capabilities.turboStepsOptions 声明。</summary>
    public int? TurboSteps { get; set; }
    /// <summary>本地 ComfyUI Qwen 图工作流：TextEncodeQwenImage21.resolution（参考图重采样目标面积；0=保持原始尺寸）。
    /// null=模板默认。它同时决定「跟随源图」模式的输出像素。</summary>
    public int? RefResolution { get; set; }
    /// <summary>本地 ComfyUI Qwen 图工作流：输出尺寸模式（source=按参考图派生 / custom=按面板比例档位）。
    /// null=不写，模板自己的 ComfySwitchNode.switch 生效（缺省=模板值）。仅声明 sizeModeOptions 的模型透传。</summary>
    public string? SizeMode { get; set; }
    /// <summary>本地 ComfyUI 图工作流：ResolutionSelector.megapixels（「面板尺寸」的面积旋钮，1 MP = 1024²）。
    /// null=不写，模板值生效。写完由节点自己按 megapixels+aspect_ratio+multiple 算宽高——
    /// 不绕过去写死 latent 宽高，否则该节点的这几个旋钮在面板上永远调不动（写了也不生效）。
    /// 仅声明 capabilities.megapixelsRange 的模型透传。</summary>
    public double? Megapixels { get; set; }
    /// <summary>本地 ComfyUI 图工作流：KSampler.cfg（引导强度）。null=模板默认。合法域由 capabilities.cfgRange 声明。</summary>
    public double? Cfg { get; set; }
    /// <summary>本地 ComfyUI 图工作流：KSampler.sampler_name。null=模板默认。合法域由 capabilities.samplerOptions 声明。</summary>
    public string? Sampler { get; set; }
    /// <summary>本地 ComfyUI 图工作流：KSampler.scheduler。null=模板默认。合法域由 capabilities.schedulerOptions 声明。</summary>
    public string? Scheduler { get; set; }
    /// <summary>本地 ComfyUI 图工作流：「加速档」开关（模板 PrimitiveBoolean，同切模型路径/步数/CFG）。
    /// null=不写，模板值生效。仅声明 turboSwitch 的模型透传。</summary>
    public bool? TurboMode { get; set; }
    /// <summary>局部重绘/移除链：GH_CropRestore.颜色还原强度（0=关闭，1=全强度）。null=模板默认。
    /// 仅声明 colorRestoreRange 的模型透传（§16 区间校验在提交服务）。</summary>
    public double? ColorRestore { get; set; }
    /// <summary>移除+抠图二合一（云端垫片）：抠图产物颜色还原强度（0/null=关闭，0..1=仅在前景不透明区估色并校 RGB、不动 Alpha）。</summary>
    public double? CutoutColorRestore { get; set; }
    /// <summary>本地 ComfyUI 局部重绘：GH_MaskCropV2.遮罩填充（填 mask 孔洞，双链同值）。null=模板默认。
    /// 仅声明 maskFillSwitch 的模型透传（§16）。</summary>
    public bool? MaskFill { get; set; }
    /// <summary>局部重绘/拆图链的采样长边尺寸（工作流模板的长边滑块口径）。null=模板默认。
    /// 仅声明 maxSampleEdgeOptions 的模型透传（§16）。</summary>
    public int? MaxSampleEdge { get; set; }
    /// <summary>本地 ComfyUI 移除+拆图二合一：抠图链专用提示词（TextEncodeQwenImage21GH#460）。
    /// null=模板默认。</summary>
    public string? CutoutPrompt { get; set; }
    /// <summary>移除+抠图二合一：移除链 GH_MaskCropV2 的蒙版外扩系数（四边同值）。null=模板值生效。
    /// 仅声明 cropExpandRange 的模型透传。</summary>
    public double? RemoveCropExpand { get; set; }
    /// <summary>移除+抠图二合一：抠图链 GH_MaskCropV2 的蒙版外扩系数（四边同值）。null=模板值生效。
    /// 仅声明 cropExpandRange 的模型透传。</summary>
    public double? CutoutCropExpand { get; set; }
    /// <summary>重绘 mask（PNG；**透明（alpha=0）= 要编辑的区域**、不透明 = 保留区；尺寸=所属参考图）。
    /// 极性与编辑器一致：新建蒙版全白，黑笔用 destination-out 把 alpha 削到 0
    /// （见 web `useEditorGestures` 的蒙版画笔分支），拆图链取 mask = 1 - alpha/255。
    /// 由提交服务从 ImageReferenceSnapshots 的 enabled mask 层装载，仅 supportsMaskLayer 模型可达。
    /// Provider 按厂商口径转换后送出（gpt-image 系同是透明=编辑区，只需 RGB 归白）。</summary>
    public byte[]? Mask { get; set; }
}

/// <summary>
/// 任务式图生图轮询结果。复用 VideoPollStatus 枚举(语义通用:Pending/Running/Succeeded/Failed)。
/// Succeeded 不直接带字节,带一个取字节的回调——厂商成功 ≠ 我们拿到图,中间隔着下载阶段。
/// 下载由 TaskRegistry 发起(发起前把任务置 Downloading,前端可见「下载中」),
/// 下载中的传输异常与轮询传输异常同等容忍(重 poll 拿新回调重下)。
/// </summary>
public sealed class ImageTaskPollResult
{
    public VideoPollStatus Status { get; set; }
    /// <summary>Succeeded 时非空:取产物字节(如按厂商 results[].url 下载),经 onProgress 逐块上报下载进度。</summary>
    public DownloadProductBytes? DownloadBytes { get; set; }
    /// <summary>一次任务多产物(Midjourney grid 等):Succeeded 时非空则优先生效,取整组字节。
    /// 与 DownloadBytes 二选一——provider 按厂商协议真相二选一,不并存。</summary>
    public DownloadProductGroup? DownloadImages { get; set; }
    /// <summary>输出扩展名(png/jpeg),从厂商结果取。null=默认 png。</summary>
    public string? OutputExt { get; set; }
    public string? Error { get; set; }
    /// <summary>厂商回报的本任务消耗（有则填）。</summary>
    public decimal? CostAmount { get; set; }
    public string? CostUnit { get; set; }
    /// <summary>移除+拆图工作流输出的裁剪包围盒（x, y, w, h，基于编辑原图像素坐标系；= 抠图链 CutoutMask）。</summary>
    public (int x, int y, int w, int h)? CropRect { get; set; }
    /// <summary>移除链实际送进模型的裁剪外扩框（x, y, w, h，基于编辑原图像素坐标系；= 移除链 RemoveMask）。
    /// 采纳贴回与发图逻辑严格同框：只在它之内把模型返回的干净移除结果贴回工作底图。</summary>
    public (int x, int y, int w, int h)? RemoveCropRect { get; set; }

    public static ImageTaskPollResult PendingLike(VideoPollStatus s) => new() { Status = s };
    public static ImageTaskPollResult Ok(
        DownloadProductBytes downloadBytes,
        string? ext = null,
        decimal? costAmount = null,
        string? costUnit = null) =>
        new()
        {
            Status = VideoPollStatus.Succeeded,
            DownloadBytes = downloadBytes,
            OutputExt = ext,
            CostAmount = costAmount,
            CostUnit = costUnit,
        };
    /// <summary>一次任务多产物:下载回调返回整组字节(顺序即 variant 顺序,如 Midjourney grid 4 图)。</summary>
    public static ImageTaskPollResult OkMany(
        DownloadProductGroup downloadImages,
        string? ext = null,
        decimal? costAmount = null,
        string? costUnit = null) =>
        new()
        {
            Status = VideoPollStatus.Succeeded,
            DownloadImages = downloadImages,
            OutputExt = ext,
            CostAmount = costAmount,
            CostUnit = costUnit,
        };
    public static ImageTaskPollResult Fail(string error, decimal? costAmount = null, string? costUnit = null) =>
        new() { Status = VideoPollStatus.Failed, Error = error, CostAmount = costAmount, CostUnit = costUnit };
}
