// UI Split 独立产品的共享类型（最小集）：只保留设置页 / 图层编辑器用到的
// provider-模型能力相关类型与画布节点几何键（settings.json 的 nodeMinWidth 等表的键型）。
// 画布图（GraphNode/GraphEdge/版本栈等）不属于本产品，不搬——M3 接入时按 screens 契约另立。
import { msg } from "./i18n/messages";

/** 画布节点类型（settings.json → nodeMinWidth/nodeEstimateHeightPx 等几何表的键）。 */
export type NodeType = "image" | "slice" | "saveSheet" | "import" | "text" | "video" | "storyboard" | "audio" | "audioSplit" | "videoSplit" | "compose" | "style" | "grid" | "sequence" | "scene3d" | "json" | "anim";

/** 模型类型（provider 三层结构）：决定哪类节点能选、能力字段哪些有意义。 */
export type ModelType = "image" | "video" | "text" | "audio";

/**
 * 模型级能力（GET /api/providers：后端按 type 只回该类型有意义的字段）。
 * image: textToImage/singleRef/multiRef/maxRefs/aspects/maxCandidates/sizeOptions/supportsExplicitSize/qualityOptions
 *        + 尺寸意图约束 sizeMultiple/sizeMinArea/sizeMaxArea/sizeMinEdge/sizeMaxEdge/sizeTierMode/sizeTierValues
 * video: singleRef/maxRefs/aspects/durationsSec/supportsAudio/resolutions/maxVideoRefs/maxAudioRefs/lastFrame/videoMode/videoModeFamily
 * text:  vision/maxContextTokens/maxOutputTokens
 * audio: tts/music/voices/durationsSec
 */
export interface ModelCapabilities {
  textToImage?: boolean;
  singleRef?: boolean;
  multiRef?: boolean;
  maxRefs?: number;
  /** 供应商参考图传输能力；后端据此自动选择 Base64 或上传 URL。 */
  referenceImageTransport?: ReferenceImageTransportCapabilities;
  aspects?: string[];
  maxCandidates?: number;
  sizeOptions?: string[];
  /**
   * image：本地 ComfyUI 工作流映射出的 LoRA 槽（LoRA 列表初始行）。
   * name=lora_name（提交 key），strength=模板默认，label=短名。
   * 空/缺 = 该模板无 LoRA，不暴露列表。
   */
  loraSlots?: LoraSlot[];
  /** image：本地 ComfyUI 图编辑 ref_boost（参考强度）。空/缺 = 不暴露。 */
  refBoost?: IntParamRange;
  /** image：本地 ComfyUI 图编辑 ref_boost_a（图1 参考强度）。空/缺 = 不暴露。 */
  refBoostA?: IntParamRange;
  /**
   * image：本地 ComfyUI 工作流模板有没有可写种子的采样器（KSampler）。
   * 种子能力只取决于模板有没有采样器，与 LoRA 无关——Qwen 家族模板没有 LoRA 槽但照样有种子。
   * 空/缺 = 该模型不暴露种子控件。
   */
  seedControl?: boolean;
  /** image：采样步数的模板默认值（后端从工作流模板读出；候选见共用的 stepsOptions）。 */
  stepsDefault?: number;
  /**
   * image：加速档（工作流开关=true 那一支）的步数候选。
   * 与 stepsOptions 是两条独立的候选表——双档模板里加速/质量各有一个步数节点，同一个值写不到两支上。
   * 空/缺 = 加速档步数锁模板值，不暴露旋钮。
   */
  turboStepsOptions?: number[];
  /** image：加速档步数的模板默认值（后端从 ComfySwitchNode 的 on_true 支读出）。 */
  turboStepsDefault?: number;
  /** image：Qwen 参考图重采样分辨率候选（0=保持参考图原始尺寸）；空/缺 = 不暴露。
   * 「跟随源图」模式下它同时决定输出像素。 */
  refResolutionOptions?: number[];
  /** image：参考分辨率的模板默认值。 */
  refResolutionDefault?: number;
  /** image：Qwen 输出尺寸模式候选（source=按参考图派生 / custom=按面板比例档位）；空/缺 = 不暴露。 */
  sizeModeOptions?: string[];
  /** image：尺寸模式的模板默认值。 */
  sizeModeDefault?: string;
  /**
   * 本地 ComfyUI 工作流采样器旋钮的候选/区间（配置声明制）。
   * image：KSampler 三旋钮——samplerOptions = KSampler.sampler_name 候选，schedulerOptions = KSampler.scheduler
   * 候选，cfgRange = KSampler.cfg 可填区间。默认值（cfgDefault/samplerDefault/schedulerDefault）
   * 由后端从工作流模板读出。
   * video：本地 H3 家族=MiniMaxH3DualClockSamplerT8 的 sampler_name/scheduler（首项 dual_clock_euler /
   * native_flow=官方专用通路；二采 sigma 序列由 ParityPlan 固定）。
   * 空/缺 = 该模型不暴露对应旋钮（模板值生效）。
   */
  cfgRange?: NumberKnobRange;
  cfgDefault?: number;
  samplerOptions?: string[];
  samplerDefault?: string;
  schedulerOptions?: string[];
  schedulerDefault?: string;
  /** image：本地 ComfyUI「加速档」布尔开关声明（模板 PrimitiveBoolean，同切模型路径/步数/CFG）。
   * true=面板暴露开关、请求 turbo 透传；空/缺 = 不暴露（残留不生效）。 */
  turboSwitch?: boolean;
  /** image：加速档的模板默认值（后端从 PrimitiveBoolean 读数）。 */
  turboDefault?: boolean;
  /** image：局部重绘色彩还原强度（工作流模板 GH_CropRestore.颜色还原强度，移除/重绘双链同值）
   * 可填区间（0–1）。非空=高级区暴露数字输入；空/缺 = 不暴露（模板值生效）。 */
  colorRestoreRange?: NumberKnobRange | null;
  /** image：色彩还原强度的模板默认值（后端从 GH_CropRestore 读数）。 */
  colorRestoreDefault?: number | null;
  /** image：局部重绘遮罩填充开关声明（GH_MaskCropV2.遮罩填充=填 mask 孔洞，双链同值）。
   * true=高级区暴露开关、请求 maskFill 透传；空/缺 = 不暴露（模板值生效）。 */
  maskFillSwitch?: boolean;
  /** image：遮罩填充的模板默认值（后端从 GH_MaskCropV2 读数）。 */
  maskFillDefault?: boolean | null;
  /** image：空提示词是合法操作（移除类工作流：空=移除、非空=重绘替换）；false/缺=空订单照旧拒收。 */
  promptOptional?: boolean;
  /**
   * remove_split：两条链（背景修复 / 抠图）各自裁剪蒙版外扩区域的倍数范围（同一区间共用）。
   * null/缺 = 后端不支持外扩设置，面板不显示外扩滑块，预览框也不画。
   */
  cropExpandRange?: NumberKnobRange | null;
  /** remove_split：两条链共用的模板外扩默认（后端 providers 声明的 cropExpandDefault）；null/缺 = 无默认。 */
  cropExpandDefault?: number | null;
  /** 本模型承担的任务角色（如 editor_inpaint / remove_split）；缺省 = 不承担任何角色。 */
  tasks?: string[];
  /**
   * image：面板默认比例/档位，从工作流模板读出（分辨率选择器的 aspect_ratio/megapixels，
   * 或空 latent 的字面宽高）。模板定稿 4:3 / 3MP，面板打开就是 4:3 / 3MP。
   * 空/缺 = 模板没给出可落进候选词汇的值，前端回落自己的兜底。
   */
  aspectDefault?: string;
  sizeDefault?: string;
  /**
   * image：提示词润色轨（配置声明制）。qwen21=Qwen Image 2.1 文生图口径（观察者口吻英文画面描述），
   * qwen21edit=Qwen Image 2.1 官方图编辑指令改写；空/缺=通用轨。
   * 变种工作流（fusal / noctq 等）的 id 不含 "qwen-image-2.1"，按 id 猜族会漏掉专用轨，必须由配置声明。
   */
  promptDialect?: string;
  /**
   * image：本地工作流自带尺寸旋钮的可填区间（面板渲染数字输入，提交按同一区间校验）。
   * megapixels = ResolutionSelector.megapixels（面板尺寸的面积，1 MP = 1024²），
   * refResolutionRange = TextEncodeQwenImage21.resolution（参考图边长，0=保持原始尺寸）。
   * 空/缺 = 该模板没有这个旋钮，不暴露。
   */
  megapixelsRange?: NumberKnobRange;
  refResolutionRange?: NumberKnobRange;
  /**
   * image：工作流的比例选项原文（ResolutionSelector.aspect_ratio 的 COMBO 候选，如 "4:3 (Standard)"）。
   * 面板显示比例部分（"4:3"），提交时写回原文——ComfyUI 按原文校验，写 "4:3" 会被拒。
   * 空/缺 = 该模板的尺寸不由比例选择器决定。
   */
  workflowAspectOptions?: string[];
  /** image：是否支持显式像素 W/H（编辑模式匹配原图尺寸，如 Atlas Seedream Pro Edit）。 */
  supportsExplicitSize?: boolean;
  /** image：质量档位（如 ["low","medium","high"]）；空/缺 = 不暴露质量选择。 */
  qualityOptions?: string[];
  /** 输出格式档位(png/jpeg/webp)；空/缺 = 该模型不暴露格式选择（异族残留 outputFormat 不生效）。 */
  outputFormatOptions?: string[];
  /** 底色模式档位(gpt-image 系 auto/opaque/transparent)；空/缺 = 不暴露。transparent=透明底,仅 png/webp。 */
  backgroundOptions?: string[];
  /** image：变体档位（同一模型的速度/精度通道，如 gpt-image-2-5 的 ["sunburst","flare"]）；
   * 空/缺 = 该模型无变体概念，不暴露选择（异族残留 variant 不生效）。首项=下拉缺省。 */
  variantOptions?: string[];
  /** image 尺寸意图约束（联动尺寸编辑器数据源，与各 provider 的 ImageSizeMapper.Policy 同值）：像素对齐倍数（8/16），0/缺 = 未声明。 */
  sizeMultiple?: number;
  /** image：总像素钳（null/缺 = 不钳）。 */
  sizeMinArea?: number | null;
  sizeMaxArea?: number | null;
  /** image：边长钳（null/缺 = 不钳）。 */
  sizeMinEdge?: number | null;
  sizeMaxEdge?: number | null;
  /** image：档位语义："area"=档位值是总像素 / "longEdge"=档位值是长边像素；空/缺 = 未声明。 */
  sizeTierMode?: string;
  /** image：档位→像素值（area=总像素，longEdge=长边像素），如 {"1k":1048576,"2k":4194304}。 */
  sizeTierValues?: Record<string, number>;
  durationsSec?: number[];
  /** 视频：是否支持「生成音频」开关 */
  supportsAudio?: boolean;
  /** 视频：清晰度档位（空 = 不暴露清晰度选择） */
  resolutions?: string[];
  /** 视频：参考视频上限（0/缺 = 不支持） */
  maxVideoRefs?: number;
  /** 视频：参考音频上限（0/缺 = 不支持） */
  maxAudioRefs?: number;
  /** 视频：是否支持返回尾帧图 */
  lastFrame?: boolean;
  /** 视频模式族内角色：text / firstLast / multiRef（同族模型可切换） */
  videoMode?: "text" | "firstLast" | "multiRef" | string;
  /** 视频模式族 id（如 minimax-hailuo-h3）；有则节点显示模式选择器 */
  videoModeFamily?: string;
  /** 视频参考图尺寸模式选项（如 ["match","max"]）；非空=高级区暴露 match/max 切换，仅 MiniMax H3 R2V 有此参数。 */
  refImageSizeOptions?: string[];
  /** 视频音频生成模式选项（如 ["native","lock_source","remix_source","reference_only"]）；非空=高级区暴露切换，仅 H3 T8 有此参数。 */
  audioModeOptions?: string[];
  /** 视频：二采目标清晰度档位（总像素 MP 字符串，如 ["1.0","1.6","2.0"]）；非空=高级区暴露「二采」下拉，仅本地 H3 高质量二采工作流有此参数。 */
  twoPassResolutions?: string[];
  /** 视频：任务模式候选（AudioConditioningT8.task_type，如 ["auto","T2VA","Ref2VA"]）；非空=高级区暴露「任务」下拉，auto=按参考与帧自动路由。 */
  taskModeOptions?: string[];
  /** 视频：单采总步数候选（本地 H3 多参/文生首尾帧 DualClockSamplerT8.steps）；非空=高级区暴露「步数」下拉。二采模板不声明（由 ParityPlan 驱动）。 */
  stepsOptions?: number[];
  /** 视频：二采精炼步数候选（ParityPlan.refine_steps，官方表 [3,4,5]）；非空=高级区暴露「精炼」下拉，越大越细越慢。 */
  refineStepsOptions?: number[];
  /** 视频：一采步数上限（ParityPlan.base_steps-1，模板 base=9 时为 8）；>0=高级区暴露「一采步数」输入（1..上限）。 */
  coarseStepsMax?: number;
  /** 视频：是否暴露 UNET 变体切换（本地 ComfyUI H3 家族；选项实时拉活 ComfyUI /object_info）。 */
  unetOptions?: boolean;
  /** 视频：是否暴露 LoRA 列表与 UNET 变体（本地 ComfyUI H3 家族；「＋ LoRA」候选实时拉活 ComfyUI /object_info 全量清单）。 */
  loraOptions?: boolean;
  /** 视频：「＋ LoRA」候选目录白名单（ComfyUI loras 下顶层目录名，如 "MinimaxH3"）。非空=候选只列该目录及其子目录下的包；空=不过滤（SCAIL2 rgthree 等全量）。 */
  loraOptionsDir?: string | null;
  /** 视频：双采家族（latentHd 高质量二采 V2）的独立双组 LoRA 挂载位。true=高级区渲染「共享 / LOW 一采 / HIGH 二采」
   * 三段挂载位，提交走 sharedLoraSlots/lowLoraSlots/highLoraSlots 三组字段；扁平 loraSlots 对该模型不使用。 */
  dualLoraSlots?: boolean;
  /** 视频：共享主干 LoRA 模板默认槽（仅 dualLoraSlots 模型；主干同时喂两条采样链）。 */
  sharedLoraSlots?: LoraSlot[];
  /** 视频：LOW 一采链 LoRA 模板默认槽（仅 dualLoraSlots 模型；模板默认强度是 LOW 链自己的值）。 */
  lowLoraSlots?: LoraSlot[];
  /** 视频：HIGH 二采链 LoRA 模板默认槽（仅 dualLoraSlots 模型）。 */
  highLoraSlots?: LoraSlot[];
  /** 视频：是否提供「续接上一段」（模板带接续链）。缺省=true；显式 false=纯单段工作流，高级区隐藏「存一采/续接自」。 */
  latentContinue?: boolean;
  vision?: boolean;
  maxContextTokens?: number;
  maxOutputTokens?: number;
  /** OpenAI 兼容 reasoning_effort（low/medium/high/xhigh 等）；空=不发该字段，用服务端默认 */
  reasoningEffort?: string;
  /** 模型支持档位表（如 ["low","medium","xhigh"]）；空=不约束，Agent 面板档位下拉据此渲染，后端据此夹档。 */
  reasoningEffortOptions?: string[];
  /** text：Agent 聊天附图传输声明（DeepSeek 官方等声明 supportsBase64 免图床中转）；缺省=未声明走图床旧口径。 */
  chatImageTransport?: ReferenceImageTransportCapabilities;
  tts?: boolean;
  music?: boolean;
  /** TTS 音色 id 清单（中性标识，后端负责映射到 provider 原生音色码） */
  voices?: string[];
  /** audio：自由时长下限（秒）；durationsSec 为空且 durationMaxSec>0 时时长不锁档位（如本地 Music3）。 */
  durationMinSec?: number;
  /** audio：自由时长上限（秒）；0/缺 = 未声明自由时长。 */
  durationMaxSec?: number;
  /** 图片/视频模型是否有真实承载来消费图层文档（layerDoc）里的 mask。未声明时后端拒绝带 mask 的提交。 */
  supportsMaskLayer?: boolean;
  /** 图片/视频模型是否有真实承载来消费图层文档（layerDoc）里的 guidance。未声明时后端拒绝带 guidance 的提交。 */
  supportsGuidanceLayer?: boolean;
}

export interface ReferenceImageTransportCapabilities {
  supportsBase64: boolean;
  supportsUpload: boolean;
  base64MaxRefs: number;
  base64MaxBytesPerRef: number;
  base64MaxEncodedBytes: number;
  /** 0 = 供应商未声明单张硬上限。 */
  maxBytesPerRef: number;
  /** 超过单张硬上限时，先保持比例缩小再选择传输方式。 */
  resizeOversized: boolean;
}

/** 本地 ComfyUI 图编辑：工作流映射出的一个 LoRA 槽（GET /api/providers capabilities.loraSlots）。 */
export interface LoraSlot {
  name: string;
  strength: number;
  label: string;
}

/** 整数参数范围（ref_boost / ref_boost_a：1–6）。 */
export interface IntParamRange {
  min: number;
  max: number;
  default: number;
}

/** 连续数值旋钮的可填区间（工作流节点上的自由输入，与小数的 megapixels/resolution 同源）。
 * 面板渲染数字输入，提交按同一 min/max 显式校验——越界报错，不静默夹到边界。 */
export interface NumberKnobRange {
  min: number;
  max: number;
  step: number;
}

/** 中性音色 id → 中文 label（AudioNodeBody 音色下拉 / SettingsPanel voices chips 共用；未知 id 直接显示 id）。 */
export const TTS_VOICE_LABELS: Record<string, string> = {
  get "female-gentle"() { return msg().core.voice.femaleGentle; },
  get "female-bright"() { return msg().core.voice.femaleBright; },
  get "male-deep"() { return msg().core.voice.maleDeep; },
  get "male-bright"() { return msg().core.voice.maleBright; },
  get child() { return msg().core.voice.child; },
};

/** SettingsPanel voices chips 的可点选预设（自定义音色 id 也可追加）。 */
export const TTS_VOICE_PRESETS = ["female-gentle", "female-bright", "male-deep", "male-bright", "child"];

/** Provider 下挂的模型（三层结构中间层）。全局引用 = providerId + model.id 二元组。 */
export interface ProviderModel {
  id: string;
  displayName: string;
  type: ModelType;
  adapter: string;
  capabilities: ModelCapabilities;
}

/** GET /api/providers 的单个 Provider（脱敏：只暴露 hasKey 标志，永不回 key 值）。 */
export interface ProviderView {
  providerId: string;
  displayName: string;
  baseUrl: string;
  /** SLB/备用端点（主 baseUrl 不可用时切换，如中转站双地址）；空/缺 = 未配置。 */
  slbBaseUrl?: string;
  /** HTTP/HTTPS 代理地址（境外端点用，空 = 直连）。非秘密，后端独立进程不继承系统代理。 */
  proxy: string;
  keyEnvVar: string;
  hasKey: boolean;
  models: ProviderModel[];
}

/** GET /api/providers 根对象（不再是裸数组）：providers + 可用 adapter 清单（源自后端注册表，前端不写死）。 */
export interface ProvidersResponse {
  providers: ProviderView[];
  adapters: {
    image: string[];
    imageTask: string[];
    video: string[];
    text: string[];
    audio: string[];
  };
  /** 功能型默认模型（设置页可配，来自 user_prefs.json）；null/缺省=未指定，相关功能会要求先选（无兜底）。 */
  defaults?: {
    text?: { providerId: string; modelId: string } | null;
  } | null;
  /** A9 托管声明：true=模型配置由平台托管，设置页只读（不能改服务商与 Key）；默认文本模型仍可选。 */
  configManaged?: boolean;
  /** 任务角色 → 后端解析出的模型（含拆图通道闸；解析不出的角色缺省）。前端只按它找模型，不自己挑（§18）。 */
  resolvedRoles?: Record<string, { providerId: string; modelId: string }>;
}

/** PUT /api/user-prefs 报文（用户偏好整份覆盖；text=null 即未指定）。 */
export interface UserPrefsBody {
  defaults: {
    text: { providerId: string; modelId: string } | null;
  };
}
