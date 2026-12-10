using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpritePipeline.Core.Config;

/// <summary>
/// 模型级能力(扁平单类,ProviderModel.Type 决定读哪些字段,不搞多态反序列化):
/// image 用 textToImage/singleRef/multiRef/maxRefs/aspects/maxCandidates/sizeOptions/supportsExplicitSize/qualityOptions;
/// video 用 singleRef/maxRefs/aspects/durationsSec/supportsAudio/resolutions/maxVideoRefs/maxAudioRefs/lastFrame/videoMode/videoModeFamily/refImageSizeOptions/audioModeOptions/batchSizeOptions;text 用 vision/maxContextTokens/maxOutputTokens/reasoningEffort/reasoningEffortOptions/chatImageTransport;
/// audio 用 tts/music/voices/durationsSec。
/// 前端 UI 据此按类型联动。
/// </summary>
public sealed class ModelCapabilities : IJsonOnDeserialized
{
    /// <summary>
    /// 列表型能力字段一律**不可为 null**：JSON 里的 null 在反序列化时归一成空数组。
    /// 必要性：文件是手改的（providers.json 当界面用），手写 "stepsOptions": null 会覆盖属性初始值，
    /// 而消费端有 model.Capabilities.StepsOptions.Length 这样的直取（提交校验），null 就是一次 500。
    /// 语义上"没有这个旋钮"用空表表达（各处判据都是 Length/Count 为 0），null 不携带额外含义——
    /// 所以归一是安全的，且让"手写 null"与"手写 []"完全等价。
    /// </summary>
    public void OnDeserialized()
    {
        SizeOptions ??= System.Array.Empty<string>();
        QualityOptions ??= System.Array.Empty<string>();
        OutputFormatOptions ??= System.Array.Empty<string>();
        BackgroundOptions ??= System.Array.Empty<string>();
        VariantOptions ??= System.Array.Empty<string>();
        WorkflowAspectOptions ??= System.Array.Empty<string>();
        Aspects ??= System.Array.Empty<string>();
        DurationsSec ??= System.Array.Empty<int>();
        Resolutions ??= System.Array.Empty<string>();
        RefImageSizeOptions ??= System.Array.Empty<string>();
        AudioModeOptions ??= System.Array.Empty<string>();
        TwoPassResolutions ??= System.Array.Empty<string>();
        TaskModeOptions ??= System.Array.Empty<string>();
        RefineStepsOptions ??= System.Array.Empty<int>();
        StepsOptions ??= System.Array.Empty<int>();
        TurboStepsOptions ??= System.Array.Empty<int>();
        RefResolutionOptions ??= System.Array.Empty<int>();
        SizeModeOptions ??= System.Array.Empty<string>();
        SamplerOptions ??= System.Array.Empty<string>();
        SchedulerOptions ??= System.Array.Empty<string>();
        ReasoningEffortOptions ??= System.Array.Empty<string>();
        Voices ??= System.Array.Empty<string>();
        MaxSampleEdgeOptions ??= System.Array.Empty<int>();
        Tasks ??= System.Array.Empty<string>();
    }

    // ── image ──
    public bool TextToImage { get; set; }
    public bool MultiRef { get; set; }
    public int MaxCandidates { get; set; } = 1;
    /// <summary>图片分辨率档位(如 ["1k","2k"]),空数组=该模型不暴露分辨率选择。</summary>
    public string[] SizeOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>image: 是否支持显式像素 W/H(编辑模式匹配原图尺寸,前端 i2i 时显隐 W/H 输入)。</summary>
    public bool SupportsExplicitSize { get; set; }
    /// <summary>image: 质量档位(如 ["low","medium","high"]),空数组=不暴露质量选择。</summary>
    public string[] QualityOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>image: 输出格式档位(如 ["png","jpeg","webp"]),空数组=不暴露格式选择,厂商默认。</summary>
    public string[] OutputFormatOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>image: 底色模式档位(gpt-image 系 ["auto","opaque","transparent"]),空数组=不暴露。
    /// transparent=透明底,仅 png/webp 输出承载(provider 侧拦截 transparent+jpeg 组合)。</summary>
    public string[] BackgroundOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>image: 变体档位(同一 model id 下的速度/精度通道,如 gpt-image-2-5 的 ["sunburst","flare"]);
    /// 空数组=该模型无变体概念,不暴露选择,异族残留 variant 不生效(§16 参数隔离)。首项=前端下拉与未选时的缺省。</summary>
    public string[] VariantOptions { get; set; } = System.Array.Empty<string>();

    // ── image 尺寸意图约束(联动尺寸编辑器的数据单源;与各 provider 侧 ImageSizeMapper.Policy 同值) ──
    /// <summary>像素对齐倍数(8/16),0=未声明(前端 W/H 步进/对齐用)。</summary>
    public int SizeMultiple { get; set; }
    /// <summary>总像素下限(null=不钳)。</summary>
    public long? SizeMinArea { get; set; }
    /// <summary>总像素上限(null=不钳)。</summary>
    public long? SizeMaxArea { get; set; }
    /// <summary>边长下限(null=不钳)。</summary>
    public int? SizeMinEdge { get; set; }
    /// <summary>边长上限(null=不钳)。</summary>
    public int? SizeMaxEdge { get; set; }
    /// <summary>档位语义:"area"=档位值是总像素 / "longEdge"=档位值是长边像素 / ""=未声明。</summary>
    public string SizeTierMode { get; set; } = "";
    /// <summary>档位→像素值(area 模式=总像素,longEdge 模式=长边像素),如 {"1k":1048576,"2k":4194304}。null=未声明。</summary>
    public Dictionary<string, long>? SizeTierValues { get; set; }

    // ── image：工作流自带尺寸旋钮的可填区间（本地 ComfyUI 图工作流，面板要能设、设了真进节点）──
    /// <summary>
    /// ResolutionSelector.megapixels 可填区间（本地 ComfyUI 图工作流的「面板尺寸」旋钮：总像素面积，
    /// 1 MP = 1024²）。非空=面板暴露「面积」数字输入，提交写 ResolutionSelector.megapixels，
    /// **宽高由该节点自己按 megapixels+aspect_ratio+multiple 算**——不绕过去写死 latent 宽高，
    /// 否则 megapixels/aspect_ratio/multiple 三个旋钮在面板上永远调不动（写了也不生效）。
    /// null=该模板没有这个旋钮（尺寸写空 latent 宽高，走 sizeOptions/sizeTierValues 那条路）。
    /// </summary>
    public NumberKnobRange? MegapixelsRange { get; set; }
    /// <summary>
    /// TextEncodeQwenImage21.resolution 可填区间（参考图重采样目标边长，0=保持参考图原始尺寸）。
    /// 非空=面板暴露「参考分辨率」自由数字输入（不再只给固定候选，模板允许的值都能填）。
    /// null=该模板没有这个旋钮。
    /// </summary>
    public NumberKnobRange? RefResolutionRange { get; set; }
    /// <summary>
    /// ResolutionSelector.aspect_ratio 的合法选项原文（工作流自己的字符串，如 "4:3 (Standard)"）。
    /// 非空=面板的比例按这张表映射：显示 "4:3"，写节点时用原文——ComfyUI 会按 COMBO 选项校验，
    /// 写 "4:3" 会被拒。表里没有的比例不暴露（没有承载的旋钮不给）。
    /// </summary>
    public string[] WorkflowAspectOptions { get; set; } = System.Array.Empty<string>();

    /// <summary>图工作流：「加速档」布尔开关（模板 PrimitiveBoolean，三路 ComfySwitchNode 同时切
    /// 模型路径/步数/CFG，如双档模板的 DMD 8步加速 vs 质量档）。true=面板暴露开关、请求 turboMode
    /// 才透传（§16 配置声明制）；false=残留不生效。CFG 是该档的官方定值（DMD 恒 1.0），不做旋钮；
    /// 步数单独用 <see cref="TurboStepsOptions"/> 声明（加速档吃自己的候选表）。</summary>
    public bool TurboSwitch { get; set; }

    /// <summary>图工作流：加速档（开关=true 那一支）的步数候选。
    /// 非空=面板在加速档下暴露「加速档步数」下拉，请求 turboSteps 须落在候选内；空数组=加速档步数锁模板值。
    /// 与 <see cref="StepsOptions"/>（质量档 steps）是两条独立的候选表——工作流里加速/质量各有一个
    /// PrimitiveInt 步数节点，同一个值写不到两支上，所以不能共用一张表。</summary>
    public int[] TurboStepsOptions { get; set; } = System.Array.Empty<int>();

    /// <summary>
    /// 局部重绘（工作流模板 GH_CropRestore.颜色还原强度，移除/重绘双链同值）可填区间（0–1）。
    /// null=不暴露；非空=面板暴露「色彩还原强度」数字输入，提交按区间显式校验（§16）。
    /// </summary>
    public NumberKnobRange? ColorRestoreRange { get; set; }
    /// <summary>面板色彩还原强度默认（模板读数优先，声明值兜底）。</summary>
    public double? ColorRestoreDefault { get; set; }
    /// <summary>
    /// 局部重绘遮罩填充开关存在性（工作流模板 GH_MaskCropV2.遮罩填充=填 mask 孔洞，双链同值）。
    /// true=面板暴露开关、请求 maskFill 才透传（§16 配置声明制）；false=残留不生效。
    /// </summary>
    public bool MaskFillSwitch { get; set; }
    /// <summary>面板遮罩填充默认（模板读数优先，声明值兜底）。</summary>
    public bool? MaskFillDefault { get; set; }
    /// <summary>长边采样尺寸候选（工作流模板的长边滑块 #288 或 easy int #304）。
    /// 非空=前端暴露「采样长边」下拉或数值，请求 maxSampleEdge 须落在候选内。空数组=不暴露（模板值生效）。</summary>
    public int[] MaxSampleEdgeOptions { get; set; } = System.Array.Empty<int>();
    /// <summary>面板采样长边默认（模板长边滑块读数优先，声明值兜底）。</summary>
    public int? MaxSampleEdgeDefault { get; set; }
    /// <summary>
    /// 移除+抠图二合一的「蒙版外扩」系数可填区间（GH_MaskCropV2 的 扩展系数上/下/左/右 四边同值，
    /// 移除链与抠图链各一个旋钮）。非空=面板暴露「蒙版外扩」数字输入，提交按区间显式校验（越界报错、不夹边界）；
    /// null=不暴露（模板四边系数生效）。
    /// </summary>
    public NumberKnobRange? CropExpandRange { get; set; }
    /// <summary>
    /// 拆 UI 工作流遮罩的「元素框外扩」像素（仅 remove_split 角色读）：送进移除/抠图工作流的遮罩 = 元素形状向外扩这么多像素，
    /// 贴回也按外扩后的形状算。null=用代码缺省（UiSplitService.DefaultMaskGrowPx）。热生效：提交时现读。
    /// </summary>
    public int? MaskGrowPxDefault { get; set; }

    /// <summary>面板蒙版外扩默认（两条链各自的默认，模板读数优先，声明值兜底）。</summary>
    public double? CropExpandDefault { get; set; }
    /// <summary>
    /// 空 prompt 是合法操作（移除类工具工作流：空提示词=移除、非空=局部重绘替换）。
    /// false=维持「空订单拒收」全局规则；true 时提交服务放行空 prompt。
    /// </summary>
    public bool PromptOptional { get; set; }
    /// <summary>
    /// 支持 MOSS 结构化版面（<see cref="UiSplit.MossLayoutDoc"/>）：提交前经 <see cref="Providers.MossLayoutTranslator"/> 单点机械翻译成官方口径。
    /// 不声明的模型不走翻译。
    /// </summary>
    public bool LayoutPrompt { get; set; }

    // ── 魔搭 API 拆图通道（adapter=modelscope_image_task 的拆图链条目专用，§16 声明制）──
    /// <summary>
    /// 本条目提交体 <c>loras</c> 参数的 LoRA 仓库 id（魔搭 API-Inference 官方口径：单挂=字符串，
    /// 提交时原样透传）。空 = 不挂 LoRA。拆图双链 = 抠图链/移除链各一个条目、各挂各的仓库。
    /// </summary>
    public string? LoraRepo { get; set; }
    /// <summary>
    /// 提交体 <c>model</c> 字段的厂商真实模型 id。拆图双链两个条目共用同一基模
    /// （如 Qwen/Qwen-Image-2.1-Turbo），但条目 id 必须在 provider 内唯一——提交时用本字段翻译，
    /// 空 = 用条目 Id 本身（现状口径，如文生图的 Qwen/Qwen-Image）。
    /// </summary>
    public string? ApiModelId { get; set; }
    /// <summary>
    /// 拆图链身份（§16：有真实承载才声明）："" = 非拆图链条目；"extract" = 抠图链
    /// （遮罩裁剪 + 抠图提示词 + extract LoRA → 裁剪框尺寸 RGBA 抠图）；"remove" = 移除链
    /// （遮罩裁剪 + 绿幕染色 + 移除 LoRA + 羽化贴回 → 原尺寸整帧）。手写 null 等价空串。
    /// </summary>
    private string _splitChain = "";
    public string SplitChain { get => _splitChain; set => _splitChain = value ?? ""; }
    /// <summary>
    /// 拆图双链的兄弟条目 id（同 provider 下另一条链）。仅 remove_split 角色条目声明：
    /// 编排在提交时按它找到另一条链的 LoRA/条目配置。空 = 单链（本条目独立跑自己的链）。
    /// </summary>
    public string? SplitChainPairId { get; set; }

    // ── 本地面板默认值（模板读不出时的声明兜底，不是第二套权威） ──
    // 解析顺序固定为「模板 > 声明」：工作流模板里能读到的值永远赢（它是作者定稿），
    // 模板没有该旋钮的承载（如通用 CLIPTextEncode 族模板没有 TextEncodeQwenImage21 专属字段、
    // 或模板压根没有 ResolutionSelector/尺寸分路）时才用这里的声明值补默认。
    // 八个字段只在 type=image 且声明了对应候选/区间的模型上生效；未声明=不补（前端自行兜底）。
    /// <summary>面板步数默认（KSampler.steps）。模板无采样器或读不出时用。</summary>
    public int? StepsDefault { get; set; }
    /// <summary>面板参考分辨率默认（TextEncodeQwenImage21.resolution，0=保持参考图原尺寸）。模板无该字段时用。</summary>
    public int? RefResolutionDefault { get; set; }
    /// <summary>面板尺寸模式默认（source/custom，须在 SizeModeOptions 内）。模板无尺寸分路时用。</summary>
    public string? SizeModeDefault { get; set; }
    /// <summary>面板 CFG 默认（KSampler.cfg，须在 CfgRange 区间内）。</summary>
    public double? CfgDefault { get; set; }
    /// <summary>面板采样器默认（KSampler.sampler_name，须在 SamplerOptions 内）。</summary>
    public string? SamplerDefault { get; set; }
    /// <summary>面板调度器默认（KSampler.scheduler，须在 SchedulerOptions 内）。</summary>
    public string? SchedulerDefault { get; set; }
    /// <summary>面板打开时的默认比例（须在 Aspects 内；模板 ResolutionSelector 读得出时以模板为准）。</summary>
    public string? AspectDefault { get; set; }
    /// <summary>面板打开时的默认档位（须在 SizeOptions 内；模板读得出时以模板为准）。</summary>
    public string? SizeDefault { get; set; }
    /// <summary>
    /// 提示词润色轨（image）："qwen21"=Qwen Image 2.1 文生图口径（观察者口吻英文画面描述）、
    /// "qwen21edit"=Qwen Image 2.1 官方图编辑指令改写；空=未声明（面板走通用轨）。
    /// 配置声明制（§16）：同族工作流要显式声明——变体名（fusal / noctq 等）不含 "qwen-image-2.1"，
    /// 面板按 id 字符串猜族会漏掉专用轨，变种模型就只能拿到通用润色口径。
    /// </summary>
    private string _promptDialect = "";
    public string PromptDialect
    {
        get => _promptDialect;
        set => _promptDialect = value ?? "";
    }

    // ── image + video 共用 ──
    public bool SingleRef { get; set; }
    public int MaxRefs { get; set; } = 1;
    public string[] Aspects { get; set; } = System.Array.Empty<string>();
    /// <summary>
    /// 参考图传输能力；仅需要在支持多种传输方式的模型上配置。
    /// Provider 必须按这里的阈值选择 Base64/上传 URL，不得写死某个模型规则。
    /// </summary>
    public ReferenceImageTransportCapabilities? ReferenceImageTransport { get; set; }

    // ── video + audio(music) ──
    /// <summary>时长档位(秒):type=video 是视频时长,type=audio 是音乐时长。前端节点时长下拉据此联动。</summary>
    public int[] DurationsSec { get; set; } = System.Array.Empty<int>();

    // ── video ──
    /// <summary>是否支持「生成音频」开关(如 Seedance 2.0 原生出声)。false = 前端不显示声音开关。</summary>
    public bool SupportsAudio { get; set; }
    /// <summary>视频清晰度档位(如 ["480p","720p","1080p"]),空数组 = 该模型不暴露清晰度选择。</summary>
    public string[] Resolutions { get; set; } = System.Array.Empty<string>();
    /// <summary>参考视频上限(0 = 不支持参考视频,前端不显示视频参考入口)。</summary>
    public int MaxVideoRefs { get; set; }
    /// <summary>参考音频上限(0 = 不支持参考音频)。</summary>
    public int MaxAudioRefs { get; set; }
    /// <summary>厂商是否支持随任务返回尾帧图；后端自动请求（无 UI）。成片侧另有 ffmpeg 抽帧兜底。</summary>
    public bool LastFrame { get; set; }
    /// <summary>
    /// 视频生成模式族内本模型扮演的角色:"text"(文生)/"firstLast"(首尾帧)/"multiRef"(多参)。
    /// 空 = 非模式族模型(如 Seedance 单端点多模态)。同族模型共用 VideoModeFamily。
    /// 特例流水线(非族角色):latentHd(本地 H3 高质量二采,模式全能)、scail2(换人)、
    /// upscale(超分)、magi2(RunningHub MAGI-2 单模型三分支:端点按输入形态内部切换)。
    /// 判据一律经 ModelCapabilityQueries,禁止散写比较。
    /// </summary>
    public string VideoMode { get; set; } = "";
    /// <summary>
    /// 视频模式族 id(如 "minimax-hailuo-h3")。同族多模型在前端用模式选择器互相切换;
    /// 空 = 不参与模式族切换。
    /// </summary>
    public string VideoModeFamily { get; set; } = "";
    /// <summary>
    /// 视频端点按参考素材分流（Seedance 2.5 双端点：无参考走 text-to-video，有参考走 multimodal-video）。
    /// 由声明决定，禁止按 model id 子串猜型号。MAGI-2 的三分支不读本字段——它由
    /// <c>videoMode=magi2</c> 声明（见 <see cref="ModelCapabilityQueries.IsMagi2"/>）。
    /// </summary>
    public bool SplitEndpointByRefs { get; set; }
    /// <summary>
    /// 本模型承担的任务角色（如 "editor_inpaint"、"remove_split"）。路由按角色找模型
    /// （ProviderModelResolver.ResolveForTask），禁止按模型 id 字面量查找。同一角色只允许一个模型声明。
    /// </summary>
    public string[] Tasks { get; set; } = System.Array.Empty<string>();
    /// <summary>视频参考图尺寸模式选项(如 ["match","max"])；非空=前端在高级区暴露切换。
    /// 仅 MiniMax H3 R2V 的 MiniMaxH3ReferenceToVideo 节点有 ref_image_size 参数。</summary>
    public string[] RefImageSizeOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>视频音频生成模式选项(如 ["native","lock_source","remix_source","reference_only"])；非空=前端暴露切换。
    /// 仅 MiniMax H3 T8 的 AudioConditioningT8 节点有 audio_mode 参数。native=模型原生生成音画同步声音;
    /// lock_source/remix_source=复用驱动音频(复刻/改编配音);reference_only=参考音色生成新内容。</summary>
    public string[] AudioModeOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>二采目标清晰度档位(总像素 MP 字符串,如 ["1.0","1.6","2.0"])；非空=前端在高级区暴露「二采目标」下拉。
    /// 仅本地 H3 高质量二采工作流(videoMode=latentHd)的 MiniMaxH3LearnedLatentUpscaleT8Advanced 认。</summary>
    public string[] TwoPassResolutions { get; set; } = System.Array.Empty<string>();
    /// <summary>任务模式候选(AudioConditioningT8.task_type,如 ["auto","T2VA","I2VA","FL2VA","L2VA","Ref2VA","Hybrid"])；
    /// 非空=前端在高级区暴露「任务」下拉。auto=按有无参考/帧自动路由;显式指定强制走对应通路。空数组=不暴露。</summary>
    public string[] TaskModeOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>二采精炼步数候选(ParityPlan.refine_steps,官方发布表只允许 [3,4,5])；非空=前端在高级区暴露「精炼」下拉。
    /// 步数越多高分辨率精修越细、耗时线性增加。空数组=不暴露。</summary>
    public int[] RefineStepsOptions { get; set; } = System.Array.Empty<int>();
    /// <summary>单采总步数候选(video: 本地 H3 DualClockSamplerT8.steps;image: 本地 ComfyUI 图工作流 KSampler.steps
    /// ——加速档关着时的质量档那一支)；非空=前端暴露档位下拉,请求 steps 须落在候选内。空数组=不暴露(模板值生效)。
    /// 加速档（开关=true）另一支的步数候选见 <see cref="TurboStepsOptions"/>。</summary>
    public int[] StepsOptions { get; set; } = System.Array.Empty<int>();
    /// <summary>image: 参考图重采样分辨率候选(本地 Qwen TextEncodeQwenImage21.resolution，0=保持参考图原始尺寸)。
    /// 非空=前端暴露下拉;该值同时决定「跟随源图」模式的输出像素(参考图按此面积重采样后 32 对齐)。
    /// 空数组=不暴露(模板值生效)。</summary>
    public int[] RefResolutionOptions { get; set; } = System.Array.Empty<int>();
    /// <summary>image: 输出尺寸模式候选(["source","custom"];本地 Qwen 工作流的 ComfySwitchNode:
    /// source=走 conditioning 节点按参考图派生的 latent，custom=走 ResolutionSelector+空 latent)。
    /// 非空=前端暴露切换,请求 sizeMode 须落在候选内。空数组=该工作流无尺寸分路,不暴露。</summary>
    public string[] SizeModeOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>采样器候选:本地 ComfyUI 工作流采样器的 sampler_name(原文=ComfyUI SAMPLER_NAMES)。
    /// image=KSampler.sampler_name;video=本地 H3 家族 MiniMaxH3DualClockSamplerT8.sampler_name(首项 dual_clock_euler=官方双时钟专用通路;双采模板作用于二采链的一采)。
    /// 非空=前端暴露「采样器」下拉,请求 sampler 须落在候选内。空数组=不暴露(模板值生效)。</summary>
    public string[] SamplerOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>调度器候选:本地 ComfyUI 工作流采样器的 scheduler(原文=ComfyUI SCHEDULER_NAMES)。
    /// image=KSampler.scheduler;video=本地 H3 家族 MiniMaxH3DualClockSamplerT8.scheduler(缺省 native_flow)。
    /// 接线事实(2026-09-28 查证,用户知情保留声明):hd-v2 双采模板里一采的 sigmas 实际接 ParityPlan.coarse_sigmas、
    /// 二采走 refine_sigmas(官方发布表),采样节点的 sigmas 输出无消费者——改此旋钮不改变 hd-v2 的生成结果;
    /// 单采模板(i2v/r2v)sigmas 输出被消费,两旋钮都真实生效。非空=前端暴露下拉,请求须落在候选内。</summary>
    public string[] SchedulerOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>
    /// KSampler.cfg 可填区间（本地 ComfyUI 图工作流的引导强度旋钮；节点本体域 0–100 step 0.1）。
    /// 非空=面板暴露 CFG 数字输入，提交按区间显式校验。null=该模板不暴露 CFG（模板值生效）。
    /// </summary>
    public NumberKnobRange? CfgRange { get; set; }
    /// <summary>一采步数上限(ParityPlan.base_steps-1;模板 base=9 时为 8)。
    /// >0=前端在高级区暴露「一采步数」输入(1..上限);0=不暴露。base_steps 本身锁模板值不暴露。</summary>
    public int CoarseStepsMax { get; set; }
    /// <summary>本地 ComfyUI H3：前端暴露 UNET 变体切换(高级区下拉,清单实时拉活 ComfyUI /object_info)。
    /// 配置声明制(AGENTS.md §16 家族隔离)——不按适配器代理推算,scail2 等非 H3 工作流声明 false 即不暴露。</summary>
    public bool UnetOptions { get; set; }
    /// <summary>前端暴露 LoRA 列表(本地 H3 加速包 / SCAIL2 rgthree)。配置声明制,同 §16。</summary>
    public bool LoraOptions { get; set; }
    /// <summary>LoRA「＋ LoRA」候选目录白名单(ComfyUI models/loras 下的顶层目录名,如 "MinimaxH3")。
    /// 非空=前端候选只列该目录及其子目录下的包,其它目录与无目录的不显示;空/未声明=不过滤(全量,SCAIL2 rgthree 等)。
    /// 配置声明制,同 §16 家族隔离——按模型声明,不按 loraOptions 旗标推算。</summary>
    public string LoraOptionsDir { get; set; } = "";
    /// <summary>双采家族(latentHd 高质量二采 V2)的独立双组 LoRA 挂载位(共享主干 / LOW 一采 / HIGH 二采各一组)。
    /// 配置声明制(§16):声明 true 时前端渲染分组挂载位、提交走 sharedLoraSlots/lowLoraSlots/highLoraSlots
    /// 三组字段,扁平 loraSlots 对该模型不再读取;组间同名不去重、模板默认强度互不覆盖。</summary>
    public bool DualLoraSlots { get; set; }
    /// <summary>该工作流是否提供「续接上一段」(模板带 keyframe 接续链)。缺省=true(latentHd 家族默认带,已显式声明为准);
    /// 显式 false=纯单段工作流:前端隐藏「存一采/续接自」,提交 continueFromTaskId 直接报错(§16 工作流隔离,禁止参数空转)。</summary>
    public bool? LatentContinue { get; set; }

    // ── text ──
    /// <summary>是否支持图+文(describe 反推只列 vision=true 的文本模型)。</summary>
    public bool Vision { get; set; }
    /// <summary>上下文窗口(token 数),0 = 未申明。</summary>
    public int MaxContextTokens { get; set; }
    /// <summary>最大输出 token 数,0 = 未申明(openai_chat 组装请求体时 >0 才带 max_tokens)。</summary>
    public int MaxOutputTokens { get; set; }
    /// <summary>
    /// 推理力度(OpenAI 兼容 chat/completions 的 reasoning_effort)。
    /// 空 = 不传该字段；非空常见值 low/medium/high（Grok 4.5 等推理模型）。
    /// </summary>
    public string ReasoningEffort { get; set; } = "";
    /// <summary>
    /// 推理力度支持档位（升序，如 ["low","medium","xhigh"]）。空数组 = 不约束，请求档位原样下发；
    /// 非空 = 请求档位不在表内时夹到最近档（同距取高档）。Qwen3.8 模板只认 xhigh/medium/low，
    /// OpenAI 口径的 high 不夹会被 Jinja 模板 raise_exception 打 500。
    /// </summary>
    public string[] ReasoningEffortOptions { get; set; } = System.Array.Empty<string>();
    /// <summary>
    /// text：Agent 聊天附图传输声明（用户附件与 inspect_node_media 同源选路）。null = 未声明，
    /// 维持旧口径：本地（loopback）LLM 内联 data URI、云端走临时图床（未配图床则该图附不上并明确报因）。
    /// 声明后按 SupportsBase64/SupportsUpload + 阈值选路——OpenAI 兼容视觉模型（DeepSeek 官方等）
    /// 的 image_url 直接吃 data URI（官方上限单图 32MiB、请求体 48MiB），声明 supportsBase64 即免图床中转。
    /// </summary>
    public ReferenceImageTransportCapabilities? ChatImageTransport { get; set; }

    // ── audio ──
    /// <summary>是否支持 TTS(文字转语音)。</summary>
    public bool Tts { get; set; }
    /// <summary>是否支持文字生音乐。</summary>
    public bool Music { get; set; }
    /// <summary>music 自由时长区间(秒)：durationsSec 为空且 durationMaxSec>0 时,时长不锁档位、
    /// 在 [min,max] 区间内自由填(如本地 ComfyUI Music3 的 max_duration)。0=未声明。</summary>
    public int DurationMinSec { get; set; }
    /// <summary>music 自由时长上限(秒),0=未声明。缺省时长=上限(不截断,实际曲长由歌词决定)。</summary>
    public int DurationMaxSec { get; set; }
    /// <summary>中性音色 id 列表(female-gentle/female-bright/male-deep/male-bright/child 等),适配器内部映射到 provider 原生音色码。</summary>
    public string[] Voices { get; set; } = System.Array.Empty<string>();
    /// <summary>
    /// 提示词引用胶囊转写声明（providers.json 逐模型声明，§16 四层一致）。null=未声明：
    /// 胶囊 token 提交时只褪成可读的「@名字」（不发明编号），非胶囊文本原样透传。
    /// 声明了某媒体类型的模板，提交时把引用胶囊按本次请求的真实输入顺序转写成该语法；
    /// 声明了模型但提示词引用了未声明媒体的胶囊=显式报错。
    /// </summary>
    public RefSyntaxCapabilities? RefSyntax { get; set; }

    // ── ImageVersion metadata layers ──
    /// <summary>
    /// 只有 Provider/工作流确实有 mask 输入承载时才能置 true；当前唯一声明者:
    /// fal gpt-image-2.5 sunburst edit(极性转换后走 mask_url,见条件层 spec §3)。
    /// false 时生成服务必须拒绝带 enabled mask layer 的引用，禁止静默丢弃。
    /// </summary>
    public bool SupportsMaskLayer { get; set; }
    /// <summary>
    /// 只有 Provider/工作流确实有 guidance 输入承载时才能置 true；当前内置 Provider 均未声明。
    /// false 时生成服务必须拒绝带 enabled guidance layer 的引用，禁止静默丢弃。
    /// </summary>
    public bool SupportsGuidanceLayer { get; set; }
    // 音乐时长档位复用 DurationsSec;语速 0.5–2.0 全局固定,不进 capabilities。

    /// <summary>
    /// providers.json 里手改的类外未知能力字段,load→save 原样保留。
    /// 保存是整体覆盖,没有这条,强类型反序列化会把不认识的字段静默丢掉
    /// (真实事故:手改的 reasoningEffortOptions 被 GET 视图漏回 + 保存覆盖双重抹掉)。
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

/// <summary>
/// 提示词引用胶囊的按媒体类型转写模板（{n} 占位输入序号，1-based、按媒体类型独立计数）。
/// 例：H3 = image:"&lt;Picture {n}&gt;"；Qwen edit = image:"&lt;image{n}&gt;"；Seedream = image:"图{n}"；
/// Seedance 2.0 = image:"@图片{n}"/video:"@视频{n}"/audio:"@音频{n}"。
/// </summary>
public sealed class RefSyntaxCapabilities
{
    public string? Image { get; set; }
    public string? Video { get; set; }
    public string? Audio { get; set; }
}

/// <summary>
/// 连续数值旋钮的可填区间（工作流节点上的自由输入，如 ResolutionSelector.megapixels 0.1–16 step 0.1、
/// TextEncodeQwenImage21.resolution 0–4096 step 32）。面板按它渲染数字输入，提交按 min/max 显式校验——
/// 越界报错，不静默夹到边界。
/// </summary>
public sealed class NumberKnobRange
{
    public double Min { get; set; }
    public double Max { get; set; }
    public double Step { get; set; }
}
