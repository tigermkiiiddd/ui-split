/** 带 HTTP status 的 API 错误：调用方需要分辨 404（资源不存在）等状态码时用。 */
import type { ProvidersResponse, UserPrefsBody } from "./types";
import {
  draftScopeQuery,
  type LayerDraftDto,
  type LayerDraftGet,
  type LayerDraftScope,
} from "./image/layerDraft";
import type { LayerDoc, ViewPatch } from "./image/layerDoc";
import type { LayoutDoc } from "./image/mossJson";

export class ApiError extends Error {
  status: number;
  /** 服务端原始响应体（未解析）。rev 冲突等需要读信封里其它字段的调用方用它。 */
  rawBody: string;
  constructor(status: number, message: string, rawBody = "") {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.rawBody = rawBody || message;
  }
}

/**
 * 错误响应体 → 人能读的一句话。
 * 后端错误一律是 `{"error":"…"}`（其余字段如 rev/path 是给程序读的），
 * 整串 JSON 塞进 message 会让提示条显示 `{"error":"…"}` 甚至 `\uXXXX` 转义码。
 * 解析不了（纯文本/HTML/空体）就原样返回，不吞内容。
 */
export function errorTextOf(rawBody: string, statusText: string): string {
  const text = (rawBody ?? "").trim();
  if (!text) return statusText;
  if (text.startsWith("{")) {
    try {
      const env = JSON.parse(text) as { error?: unknown };
      if (typeof env?.error === "string" && env.error.trim()) return env.error;
    } catch {
      /* 不是合法 JSON：按纯文本展示 */
    }
  }
  return text;
}

/** 非 2xx 响应的唯一出口：读体 → 抛 ApiError。 */
export async function throwApiError(res: Response): Promise<never> {
  const body = await res.text();
  throw new ApiError(res.status, errorTextOf(body, res.statusText), body);
}

export async function api<T = unknown>(path: string, opts?: RequestInit): Promise<T> {
  // X-Requested-With：后端 CSRF 门（浏览器发起的写请求必须带自定义头，跨站简单请求发不出它）。
  const headers = new Headers(opts?.headers);
  headers.set("X-Requested-With", "XMLHttpRequest");
  const res = await fetch(path, { ...opts, headers });
  if (!res.ok) await throwApiError(res);
  const ct = res.headers.get("content-type") || "";
  if (ct.includes("application/json")) return (await res.json()) as T;
  return res as unknown as T;
}

/**
 * GET /api/providers：provider 三层结构 + 可用 adapter 清单（根对象，非裸数组）。
 * 各节点 Body / SettingsPanel 共用此入口，避免各自解析根对象形状。
 */
let providersCache: ProvidersResponse | null = null;
let providersRequest: Promise<ProvidersResponse> | null = null;

export function peekProvidersCache(): ProvidersResponse | null {
  return providersCache;
}

export function invalidateProvidersCache(): void {
  providersCache = null;
  providersRequest = null;
}

export async function fetchProviders(): Promise<ProvidersResponse> {
  if (providersCache) return providersCache;
  if (providersRequest) return providersRequest;
  providersRequest = api<ProvidersResponse>("/api/providers")
    .then((r) => {
      providersCache = {
        providers: Array.isArray(r.providers) ? r.providers : [],
        adapters: r.adapters ?? { image: [], imageTask: [], video: [], text: [] },
        defaults: r.defaults ?? null,
        configManaged: r.configManaged === true,
        resolvedRoles: r.resolvedRoles ?? {},
      };
      return providersCache;
    })
    .finally(() => {
      providersRequest = null;
    });
  return providersRequest;
}

/** PUT /api/user-prefs：整份覆盖用户偏好（默认文本模型）。后端校验并热生效；成功后失效 provider 缓存。 */
export async function saveUserPrefs(body: UserPrefsBody): Promise<void> {
  await api("/api/user-prefs", {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  invalidateProvidersCache();
}

export interface TempHostUsage {
  ok: boolean;
  objects: number;
  bytes: number;
  mb: number;
  lifecycleNote?: string;
}

/** GET /api/temphost/usage：自用临时图床 R2 用量。未配置/查询失败返回 null（调用方静默隐藏）。 */
export async function fetchTempHostUsage(): Promise<TempHostUsage | null> {
  try {
    const r = await api<TempHostUsage>("/api/temphost/usage");
    return r && r.ok ? r : null;
  } catch {
    return null;
  }
}

export interface StylePresetTagDto {
  id: string;
  label: string;
  prompt: string;
}

export interface StylePresetCategoryDto {
  id: string;
  label: string;
  tags: StylePresetTagDto[];
}

/**
 * GET /api/style-presets：生图风格词库（单源后端 config/style_presets.json；
 * Agent list_style_presets 读同一份）。
 */
export async function fetchStylePresets(): Promise<{ categories: StylePresetCategoryDto[] }> {
  const r = await api<{ ok?: boolean; categories?: StylePresetCategoryDto[] }>("/api/style-presets");
  return { categories: Array.isArray(r.categories) ? r.categories : [] };
}

export interface LinkRuleDto {
  from: string;
  to: string;
  fromPort: string;
  toPort: string;
  type: string;
  multi?: boolean;
  extraToPorts?: string[];
}

/**
 * GET /api/link-rules：节点连接规则（唯一权威 = 后端 Core/Canvases/LinkRules.cs）。
 * 写边时后端按同一张表解析端口并拒绝非法连接；前端装载它做拖线手柄提示。
 */
export async function fetchLinkRules(): Promise<{ rules: LinkRuleDto[]; segmentPortPrefix?: string }> {
  const r = await api<{ ok?: boolean; rules?: LinkRuleDto[]; segmentPortPrefix?: string }>("/api/link-rules");
  return {
    rules: Array.isArray(r.rules) ? r.rules : [],
    ...(r.segmentPortPrefix ? { segmentPortPrefix: r.segmentPortPrefix } : {}),
  };
}

export interface PromptPresetDto {
  id: string;
  label: string;
  template: string;
}

export interface PromptPresetFamilyDto {
  id: string;
  label: string;
  presets: PromptPresetDto[];
}

/**
 * GET /api/prompt-presets：图片节点提示词模板库（单源后端 config/prompt_presets.json；
 * 前端「＋宫格/＋模板」菜单与 Agent assemble_prompt 枚举共用同一份）。
 */
export async function fetchPromptPresets(): Promise<{ families: PromptPresetFamilyDto[] }> {
  const r = await api<{ ok?: boolean; families?: PromptPresetFamilyDto[] }>("/api/prompt-presets");
  return { families: Array.isArray(r.families) ? r.families : [] };
}

export interface BackgroundPresetDto {
  id: string;
  label: string;
  /** 解析后的完整背景段（后端已组装「禁止环境色污染主体」，前端直接采用） */
  text: string;
}

/**
 * GET /api/background-presets：卡片背景词库（单源后端 config/background_presets.json；
 * 前端「背景 ▾」选择菜单与 Agent set_node_state background 枚举共用同一份）。
 */
export async function fetchBackgroundPresets(): Promise<{ defaultId: string; backgrounds: BackgroundPresetDto[] }> {
  const r = await api<{ ok?: boolean; defaultId?: string; backgrounds?: BackgroundPresetDto[] }>("/api/background-presets");
  return { defaultId: r.defaultId ?? "white", backgrounds: Array.isArray(r.backgrounds) ? r.backgrounds : [] };
}

export interface VideoTemplateDto {
  id: string;
  label: string;
  desc: string;
  prompt: string;
}

export interface VideoTemplateCategoryDto {
  id: string;
  label: string;
  templates: VideoTemplateDto[];
}

/**
 * GET /api/video-templates：视频模板库（单源后端 config/video_templates.json；
 * 整段 prompt 范文，选模板追加进 NodeState.prompt）。
 */
export async function fetchVideoTemplates(): Promise<{ categories: VideoTemplateCategoryDto[] }> {
  const r = await api<{ ok?: boolean; categories?: VideoTemplateCategoryDto[] }>("/api/video-templates");
  return { categories: Array.isArray(r.categories) ? r.categories : [] };
}

/**
 * GET /api/video-style-presets：视频风格模板库（单源后端 config/video_style_presets.json；
 * 视觉风格描述卡片——导演电影风/CG·3D游戏风/动画风/影像质感，选了追加进 NodeState.prompt 与手输组合）。
 */
export async function fetchVideoStylePresets(): Promise<{ categories: VideoTemplateCategoryDto[] }> {
  const r = await api<{ ok?: boolean; categories?: VideoTemplateCategoryDto[] }>("/api/video-style-presets");
  return { categories: Array.isArray(r.categories) ? r.categories : [] };
}

/**
 * GET /api/comfyui/unetOptions?providerId=…：本地 ComfyUI 的 UNET 变体清单（实时拉活，服务端按 baseUrl 缓存）。
 * 值 = UNETLoader.unet_name 合法值，下拉选中后原样回填 POST /api/generateVideo 的 unetName。
 * 失败抛错由调用方提示（ComfyUI 未启动等）。
 */
export async function fetchUnetOptions(providerId: string): Promise<string[]> {
  const r = await api<{ ok?: boolean; options?: string[] }>(
    `/api/comfyui/unetOptions?providerId=${encodeURIComponent(providerId)}`
  );
  return Array.isArray(r.options) ? r.options : [];
}

/**
 * GET /api/comfyui/loraOptions?providerId=…：ComfyUI 的 LoRA 全量清单（实时拉活，服务端按 baseUrl 缓存）。
 * 值 = loras 目录下的相对路径全量（各目录原样直通，含子目录前缀）；按目录的白名单过滤由前端按
 * caps.loraOptionsDir 做。失败抛错由调用方提示（ComfyUI 未启动等）。
 */
export async function fetchLoraOptions(providerId: string): Promise<string[]> {
  const r = await api<{ ok?: boolean; options?: string[] }>(
    `/api/comfyui/loraOptions?providerId=${encodeURIComponent(providerId)}`
  );
  return Array.isArray(r.options) ? r.options : [];
}

/** GET /api/localServices 回包里的单服务占用状态。 */
export interface LocalServiceView {
  providerId: string;
  displayName: string;
  /** "comfyui" | "llama" */
  kind: string;
  baseUrl: string;
  /** 服务可达。false = 未启动/不可达，summary 说明原因。 */
  ready: boolean;
  /** 是否存在值得清理的模型占用（false = 空载，按钮置灰；ComfyUI 侧已按 CUDA 底座 ≤2G 豁免）。 */
  loaded: boolean;
  /** 后端的一句话占用概述（「空载」/「已载 xxx」/「已占 3G（空闲 30G）」）。 */
  summary: string;
  /** llama：当前 loaded 的模型 id 清单（router 模式）。 */
  loadedModels: string[];
  /** ComfyUI：显卡显存水位（字节；拿不到为 null）。 */
  vramFreeBytes: number | null;
  vramTotalBytes: number | null;
}

/** POST /api/localServices/unload 回包里的单服务结果。 */
export interface LocalUnloadResultView {
  providerId: string;
  displayName: string;
  kind: string;
  ok: boolean;
  /** 该服务是否具备运行时卸载能力（旧构建/不可达 = false，message 说明原因）。 */
  supported: boolean;
  message: string;
}

/**
 * GET /api/localServices：本地推理服务（ComfyUI / llama.cpp router）占用检测。
 * 前端按需取用（挂载/获焦/卸载后），不做轮询。
 */
export async function fetchLocalServices(): Promise<LocalServiceView[]> {
  const r = await api<{ services: LocalServiceView[] }>("/api/localServices");
  return Array.isArray(r.services) ? r.services : [];
}

/**
 * POST /api/localServices/unload?service=comfyui|llama：分开卸载指定家族已加载的本地模型（释放显存/内存，不关服务）。
 * 失败抛错由调用方提示。
 */
export async function unloadLocalService(service: "comfyui" | "llama"): Promise<LocalUnloadResultView[]> {
  const r = await api<{ results: LocalUnloadResultView[] }>(
    `/api/localServices/unload?service=${service}`,
    { method: "POST" }
  );
  return Array.isArray(r.results) ? r.results : [];
}

/**
 * 前端埋点日志：fire-and-forget POST /api/clientlog，日志落进后端日志文件。
 * catch 全吞——绝不因日志请求失败影响业务。data 里不放敏感信息，prompt 需先截断再传。
 */
export function clientLog(event: string, message: string, data?: unknown): void {
  void api("/api/clientlog", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ source: "web", event, message, ...(data !== undefined ? { data } : {}) }),
  }).catch(() => {
    /* 日志失败静默吞掉 */
  });
}

/**
 * 把 projectId 拼到一个已有 query string 的 URL 上：
 * - 已含 `?` → 追加 `&projectId=xxx`
 * - 不含 `?` → 追加 `?projectId=xxx`
 * 用于 spec §3.7 的多项目硬性要求：所有资源 API 都要显式 projectId。
 */
export function withProject(path: string, projectId: string | null | undefined): string {
  if (!projectId) return path;
  const sep = path.includes("?") ? "&" : "?";
  return `${path}${sep}projectId=${encodeURIComponent(projectId)}`;
}

/**
 * 把 canvasId 拼到 URL 上（棒4）：generate 类路由（/api/generate、/api/generateVideo、/api/audioGenerate）
 * 改由 canvasId 反查 projectId——后端不信前端传的 projectId，串工程从根上堵死。
 */
export function withCanvas(path: string, canvasId: string): string {
  const sep = path.includes("?") ? "&" : "?";
  return `${path}${sep}canvasId=${encodeURIComponent(canvasId)}`;
}

/** POST /api/layersplit — See-through 拆层：image 节点当前图 → N 层部件 variants + 拆层组清单（任务异步）。 */
export async function submitLayerSplit(
  projectId: string,
  canvasId: string,
  contentId: string,
  sourceRef: string
): Promise<{ taskId: string }> {
  return api(
    withProject(`/api/layersplit?canvasId=${encodeURIComponent(canvasId)}`, projectId),
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ contentId, sourceRef }),
    }
  );
}

/** GET /api/project/meta — 项目 Metadata 正文（项目级唯一真相；projects 事件后回源用）。 */
export async function fetchProjectMeta(projectId: string | null | undefined): Promise<string> {
  if (!projectId) return "";
  const res = await api<{ text?: string }>(withProject(`/api/project/meta`, projectId));
  return res.text ?? "";
}

// ---------------------------------------------------------------- 画布资源清理 / 回收站

export interface CleanupVariantDto {
  variantId: string;
  bytes: number;
  media: string;
}

/** 回收清单一组 = 一条历史版本条目（多文件：图层/帧集同组）或一个游离资源。 */
export interface CleanupGroupDto {
  groupId: string;
  kind: "entry" | "orphan";
  nodeId?: string | null;
  nodeTitle?: string | null;
  nodeType?: string | null;
  entryIndex: number;
  variants: CleanupVariantDto[];
}

export interface CleanupNodeDto {
  nodeId: string;
  title?: string | null;
  type?: string | null;
  keepVersionId?: string | null;
  keptEntries: number;
  droppedEntries: number;
}

export interface CleanupPreview {
  ok: boolean;
  canvasId: string;
  canvasName: string;
  nodes: CleanupNodeDto[];
  groups: CleanupGroupDto[];
  summary: {
    keepCount: number;
    keepBytes: number;
    recycleCount: number;
    recycleBytes: number;
    droppedEntries: number;
    skippedShared: number;
    skippedForeign: number;
    historyGroups: number;
    orphanGroups: number;
  };
  warnings: string[];
}

/** GET /api/cleanup/preview — 清理预览（只算不动；不落盘、不动盘）。 */
export async function fetchCleanupPreview(projectId: string, canvasId: string): Promise<CleanupPreview> {
  return api<CleanupPreview>(
    withProject(`/api/cleanup/preview?canvasId=${encodeURIComponent(canvasId)}`, projectId)
  );
}

export interface CleanupResultDto {
  ok: boolean;
  recycled: number;
  bytes: number;
  droppedEntries: number;
  missingFiles: number;
  warnings: string[];
  failures: string[];
}

/** POST /api/cleanup — 执行清理：丢弃当前画布的历史版本 + 回收游离资源（搬进回收站）。 */
export async function runCanvasCleanup(projectId: string, canvasId: string): Promise<CleanupResultDto> {
  return api<CleanupResultDto>(withProject("/api/cleanup", projectId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ canvasId }),
  });
}

export interface TrashItemDto {
  variantId: string;
  groupId: string;
  reason: "history" | "orphan" | string;
  media: string;
  bytes: number;
  canvasId: string;
  canvasName?: string | null;
  nodeId?: string | null;
  nodeTitle?: string | null;
  nodeType?: string | null;
  /** version=插回原节点版本栈；node=新建节点承载；none=不可恢复。 */
  restoreTarget: "version" | "node" | "none" | string;
  nodeAlive: boolean;
  canvasAlive: boolean;
  recycledAt: string;
  expiresAt: string;
  expired: boolean;
  blockedReason?: string | null;
}

/** GET /api/trash — 回收站列表。 */
export async function fetchTrash(projectId: string): Promise<TrashItemDto[]> {
  const res = await api<{ items?: TrashItemDto[] }>(withProject("/api/trash", projectId));
  return Array.isArray(res.items) ? res.items : [];
}

export interface RestoreResultDto {
  variantId: string;
  ok: boolean;
  action: string;
  nodeId?: string | null;
  message?: string | null;
}

/** POST /api/trash/restore — 增量恢复（节点还在→插回版本栈，节点没了→新建节点承载）。 */
export async function restoreFromTrash(projectId: string, variantIds: string[]): Promise<RestoreResultDto[]> {
  const res = await api<{ results?: RestoreResultDto[] }>(withProject("/api/trash/restore", projectId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ variantIds }),
  });
  return Array.isArray(res.results) ? res.results : [];
}

/** POST /api/trash/purge — 永久删除（不传 variantIds = 清空回收站）。 */
export async function purgeTrash(projectId: string, variantIds?: string[]): Promise<number> {
  const res = await api<{ purged?: number }>(withProject("/api/trash/purge", projectId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(variantIds && variantIds.length > 0 ? { variantIds } : {}),
  });
  return res.purged ?? 0;
}

/**
 * POST /api/canvas/active — 上报当前激活画布（前端切画布时调用）。
 * 后端按项目记下指针（落 SQLite），供 Agent/MCP 在 list_canvases 里标出"web 当前激活的画布"。
 * 跨进程共享：MCP 子进程读同一 db。fire-and-forget，失败不拖死 UI（§3 唯一真相在后端）。
 */
export async function postActiveCanvas(projectId: string, canvasId: string | null): Promise<void> {
  const path = canvasId
    ? withProject(`/api/canvas/active?canvasId=${encodeURIComponent(canvasId)}`, projectId)
    : withProject(`/api/canvas/active`, projectId);
  try {
    await api(path, { method: "POST" });
  } catch {
    /* 上报失败静默——不拖死切画布交互；下次切画布会再报 */
  }
}

/**
 * POST /api/canvas/node-sizes — 批量上报节点卡面实测渲染尺寸（GraphNodeCard 的 ResizeObserver 量 .node-surface）。
 * 后端内存缓存（不落库不发 SSE），Agent 读画布时实测优先于按态派生。fire-and-forget：失败静默（下次变化重报）。
 */
export async function postNodeSizes(
  projectId: string,
  canvasId: string,
  sizes: { id: string; width: number; height: number }[]
): Promise<void> {
  await api(withProject(`/api/canvas/node-sizes?canvasId=${encodeURIComponent(canvasId)}`, projectId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ sizes }),
  });
}

export interface AgentRunStep {
  index?: number;
  kind?: string;
  tool?: string;
  toolCallId?: string;
  args?: unknown;
  result?: string;
  content?: string;
  reasoning?: string | null;
  thought?: string;
  /** 该步 LLM 调用的 usage（thought/final 步有；provider 不给则 null） */
  usagePromptTokens?: number | null;
  usageCompletionTokens?: number | null;
  usageCachedTokens?: number | null;
}

/** 最新一次 LLM 调用的 usage（完整前缀口径；cachedTokens=前缀缓存命中）。 */
export interface AgentRunUsage {
  promptTokens?: number | null;
  completionTokens?: number | null;
  cachedTokens?: number | null;
  /** 产生这次实测的模型上下文上限，避免切模型后沿用错误分母。 */
  maxContextTokens?: number | null;
}

/** POST 202：立刻返回 runId；进度走 SSE scope=agent + GET 回源。 */
export interface AgentRunAccepted {
  ok: boolean;
  runId: string;
  sessionId: string;
  status: string;
}

export interface AgentAskOption {
  /** 按钮文字，也是点选后透明提交的 user 消息。 */
  label: string;
  description?: string | null;
}

export interface AgentAskPrompt {
  questions: AgentAskQuestion[];
}

export interface AgentAskQuestion {
  question: string;
  options: AgentAskOption[];
}

export interface AgentRunSnapshot {
  runId: string;
  sessionId?: string | null;
  projectId: string;
  canvasId?: string | null;
  status: "running" | "done" | "failed" | string;
  reply?: string | null;
  reasoning?: string | null;
  streamedContent?: string | null;
  streamedReasoning?: string | null;
  error?: string | null;
  ask?: AgentAskPrompt | null;
  usage?: AgentRunUsage | null;
  steps: AgentRunStep[];
}

/** role=subagent 的进度卡身份：前端按 agentId 聚成列表行、按段落分段展示。 */
export interface AgentSubagentProgress {
  agentId: string;
  title?: string | null;
  /** 段落号（1 起）：一次派单/一次续段各成一段记录。 */
  segment: number;
  /** start | queue | in | narration | tool | compact | report | reply | done | error | cancelled | interrupted
   * （in/report/reply 带对话正文，渲染成气泡） */
  kind: string;
  /** 过程事件来自哪一步（流式卡与落盘条目按步接替用）。 */
  step?: number | null;
}

export interface AgentChatMessage {
  id: string;
  role: "user" | "assistant" | "step" | "thought" | "compaction" | "subagent" | string;
  text: string;
  /** user 消息里明确选中的画布节点引用；与正文 @Label 一起持久化。 */
  mentions?: AgentMessageMention[];
  /** assistant 消息的思考过程（ reasoning_content ）。 */
  thinking?: string | null;
  /** 产生该消息的 agent run（工具卡/思考卡/终稿有）。 */
  runId?: string | null;
  /** 该卡所属 ReAct 步号（thought/终稿 assistant 卡有）：流式卡按 runId+步号交棒，替代文本比对。 */
  stepIndex?: number | null;
  /** 该步 LLM 调用的 token 用量（provider 未上报的项为 null，前端不显示对应项）。 */
  usagePromptTokens?: number | null;
  usageCompletionTokens?: number | null;
  usageCachedTokens?: number | null;
  /** ask_user 产生的批量追问；活动问题在聊天气泡外的独立界面展示。 */
  ask?: AgentAskPrompt | null;
  /** role=subagent 的子代理进度身份（气泡分组键与卡种类）。 */
  subagent?: AgentSubagentProgress | null;
  createdAt: number;
}

export interface AgentMessageMention {
  nodeId: string;
  label: string;
}

export interface AgentSessionMeta {
  sessionId: string;
  projectId: string;
  title: string;
  canvasId?: string | null;
  createdAt: number;
  updatedAt: number;
  messageCount: number;
}

export interface AgentSessionData {
  sessionId: string;
  projectId: string;
  title: string;
  canvasId?: string | null;
  createdAt: number;
  updatedAt: number;
  /** 展示轨消息总数（增量响应里含未传输的前缀）。 */
  total: number;
  /** true=messages 为全量；false=messages 为自 since 游标以来的增量。 */
  reset: boolean;
  messages: AgentChatMessage[];
  /** 后端权威压缩状态；marker/LlmLog 正文永不从接口下发。 */
  compactionState?: "idle" | "queued" | "running" | "failed" | string;
  canCompact?: boolean;
  compactionUnavailableReason?: string | null;
  compactionError?: string | null;
}

/** POST /api/agent/run — 接受编排任务（异步，经 SSE 推进度）。 */
export async function agentRunStart(
  projectId: string,
  body: {
    canvasId?: string;
    sessionId?: string;
    message: string;
    mentions?: AgentMessageMention[];
    refIds?: string[];
    providerId?: string;
    modelId?: string;
    /** null/省略=模型默认；off=关闭；none/low/medium/high=显式档 */
    reasoningEffort?: string | null;
    /** true=不追加新的 user 消息（从已有 user 消息 rerun 时使用） */
    skipAppend?: boolean;
  }
): Promise<AgentRunAccepted> {
  return api(withProject("/api/agent/run", projectId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

/** GET /api/agent/run — SSE 失效回源。 */
export async function agentRunGet(projectId: string, runId: string): Promise<AgentRunSnapshot> {
  return api(
    withProject(`/api/agent/run?runId=${encodeURIComponent(runId)}`, projectId)
  );
}

/**
 * 只取本轮实测 usage（GET /api/agent/run?usageOnly=1）。
 *
 * 每个 step 事件都要拿一次最新 token 实测值；整份 run 快照含每步全文正文
 * （单 run 可达 180KB），一路下来是"越跑越卡"的一部分。这个出口只回
 * status + usage，usage 形状与整份快照一致（共用 AgentRunUsage）。
 */
export async function agentRunUsageGet(
  projectId: string,
  runId: string
): Promise<{ runId: string; status: string; usage: AgentRunUsage | null }> {
  return api(
    withProject(`/api/agent/run?usageOnly=1&runId=${encodeURIComponent(runId)}`, projectId)
  );
}

/** POST /api/agent/run/cancel — 取消正在运行的 Agent。 */
export async function agentRunCancel(
  projectId: string,
  runId: string
): Promise<{ ok: boolean; status?: string; error?: string }> {
  return api(
    withProject(`/api/agent/run/cancel?runId=${encodeURIComponent(runId)}`, projectId),
    { method: "POST" }
  );
}

/** GET /api/agent/sessions?projectId=[&canvasId=] — 传 canvasId 则只列绑定该画布的会话（对话按画布隔离）。 */
export async function listAgentSessions(projectId: string, canvasId?: string | null): Promise<AgentSessionMeta[]> {
  const path = canvasId ? `/api/agent/sessions?canvasId=${encodeURIComponent(canvasId)}` : "/api/agent/sessions";
  return api(withProject(path, projectId));
}

/**
 * GET /api/agent/sessions/export?projectId=<screenId> — 界面全部会话的 sessions.json 原文，**不解析**：
 * 整份以 Blob 返回（大 JSON 不进主线程）；会话号走响应头 X-Session-Ids（与原文同一次读库）。
 */
export async function fetchAgentSessionsExport(screenId: string): Promise<{ blob: Blob; ids: string[] }> {
  const res = await api<Response>(withProject("/api/agent/sessions/export", screenId));
  const ids = (res.headers.get("X-Session-Ids") ?? "").split(",").filter(Boolean);
  return { blob: await res.blob(), ids };
}

export async function createAgentSession(
  projectId: string,
  body?: { title?: string; canvasId?: string }
): Promise<AgentSessionData> {
  return api(withProject("/api/agent/sessions", projectId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body ?? {}),
  });
}

/**
 * GET /api/agent/session?id=…[&since=&lastId=]
 * 带游标（cached 的条数+末条 id）时后端校验匹配则只回增量（reset=false），对不上/缺参回全量（reset=true）。
 * 响应不含 LlmLog（模型回放轨，前端永远不用）。
 */
export async function getAgentSession(
  projectId: string,
  sessionId: string,
  cursor?: { since: number; lastId: string }
): Promise<AgentSessionData> {
  const q = `id=${encodeURIComponent(sessionId)}${cursor ? `&since=${cursor.since}&lastId=${encodeURIComponent(cursor.lastId)}` : ""}`;
  return api(withProject(`/api/agent/session?${q}`, projectId));
}

export async function deleteAgentSession(projectId: string, sessionId: string): Promise<{ ok: boolean }> {
  return api(
    withProject(`/api/agent/session?id=${encodeURIComponent(sessionId)}`, projectId),
    { method: "DELETE" }
  );
}

export async function postAgentSessionMessage(
  projectId: string,
  sessionId: string,
  body: { role: string; text: string }
): Promise<{ ok: boolean; session?: AgentSessionData }> {
  return api(
    withProject(`/api/agent/session/message?sessionId=${encodeURIComponent(sessionId)}`, projectId),
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    }
  );
}

/** POST /api/agent/session/truncate?projectId=&sessionId=&messageId=&mode=after|from
 *  mode=after：保留 messageId 并删除其后所有消息（rerun）。
 *  mode=from：删除 messageId 及其后所有消息（re-edit）。
 */
export async function truncateAgentSession(
  projectId: string,
  sessionId: string,
  messageId: string,
  mode: "after" | "from"
): Promise<{ ok: boolean; session?: AgentSessionData }> {
  return api(
    withProject(
      `/api/agent/session/truncate?sessionId=${encodeURIComponent(sessionId)}&messageId=${encodeURIComponent(
        messageId
      )}&mode=${mode}`,
      projectId
    ),
    { method: "POST" }
  );
}

/** POST /api/agent/session/compact — 手动触发服务器压力压缩。客户端不传阈值、边界或模型。 */
export async function compactAgentSession(
  projectId: string,
  sessionId: string
): Promise<{
  ok: boolean;
  status: "compacted" | "nothing_to_compact" | "queued" | "running";
  shadowedMessages?: number;
  canCompact?: boolean;
  merged?: boolean;
}> {
  return api(
    withProject(`/api/agent/session/compact?sessionId=${encodeURIComponent(sessionId)}`, projectId),
    { method: "POST" }
  );
}

/**
 * 贴图 URL：/api/texture 需要 projectId（spec §3.7）。
 * 调用方传入当前 currentProjectId；没传时不带（旧 fallback，不应再走）。
 */
export function textureUrl(path: string, projectId?: string | null, width?: number): string {
  // 不加 Date.now()：避免 effect 重跑时强制刷空白；路径变了自然换 URL。
  const base = `/api/texture?path=${encodeURIComponent(path)}`;
  const withW = width && width > 0 ? `${base}&w=${width}` : base;
  return projectId ? `${withW}&projectId=${encodeURIComponent(projectId)}` : withW;
}

/** 本机绝对路径 / res:// 媒体流（支持大视频 Range）。 */
export function mediaUrl(path: string, projectId?: string | null, width?: number): string {
  const base = `/api/media?path=${encodeURIComponent(path)}`;
  const withW = width && width > 0 ? `${base}&w=${width}` : base;
  // 绝对路径不强制 projectId；res:// 需要
  if (/^[a-zA-Z]:[\\/]/.test(path) || path.startsWith("\\\\") || (path.startsWith("/") && !path.startsWith("/api/")))
    return withW;
  return projectId ? `${withW}&projectId=${encodeURIComponent(projectId)}` : withW;
}

/** 浏览器可直接当 img.src 的 URL（本地上传 blob、data URL、外链、已登记变体）。这些不能走 /api/texture。 */
export function isBrowserImageUrl(path: string): boolean {
  return /^(blob:|data:|https?:|\/api\/gen\b|\/api\/media\b)/i.test(path);
}

/**
 * 音频生成通道（棒5：统一进任务通道，编辑器侧不允许同步式生成）：
 * POST /api/audioGenerate?canvasId=…  body { action, text, contentId, lyrics?, isInstrumental?, voice?, speed?, durationSec?, providerId?, modelId? }
 * （棒4：projectId 由后端按 canvasId 反查，前端不传。）
 * - action "tts"   文本合成语音（text 可内嵌标记语言：<#> 停顿、() 语气词，后端转 SSML）
 * - action "music" 文字生音乐（text=风格描述，lyrics=歌词，isInstrumental=纯音乐）
 * 响应 { taskId }：提交即返；产物/终态经任务记录 + SSE 到达（与图片/视频同通道）。
 * 失败非 200 { error }（api() 抛 Error，message 即响应体 JSON 串，调用方自行解 error 字段）。
 */
export async function audioGenerate(
  canvasId: string,
  body: {
    action: "tts" | "music";
    text: string;
    contentId: string;
    lyrics?: string;
    isInstrumental?: boolean;
    voice?: string;
    speed?: number;
    durationSec?: number;
    providerId?: string;
    modelId?: string;
    /** 提交瞬间的 node 全参数快照；后端按 JSON 原样保存。 */
    nodeParameters?: Record<string, unknown>;
  }
): Promise<{ taskId: string }> {
  return api(withCanvas("/api/audioGenerate", canvasId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

export interface ImageMeta {
  width: number;
  height: number;
  bytes: number;
}

/**
 * GET /api/imagemeta?ref=…&projectId=…：原图尺寸/字节数。
 * 显示走的是缩略图档，img 元素 naturalWidth 是显示宽度不是原图——凡要"原图尺寸"必须走这里。
 * blob:/data:/http(s): 不需要（img natural 即真值，见 needsImageMeta）。
 * 失败/非 2xx 返回 null（调用方回落 img 元素 natural*）。
 */
export async function fetchImageMeta(
  ref: string,
  projectId: string | null | undefined
): Promise<ImageMeta | null> {
  if (!ref || !projectId) return null;
  try {
    const r = await api<ImageMeta>(
      `/api/imagemeta?ref=${encodeURIComponent(ref)}&projectId=${encodeURIComponent(projectId)}`
    );
    return r && r.width > 0 && r.height > 0 ? r : null;
  } catch {
    return null;
  }
}

/** 该路径的 img natural* 是否为真值：blob:/data:/http(s): 为真；/api/ 系与工程/变体引用都可能是缩略图档，要走 /api/imagemeta。 */
export function needsImageMeta(path: string): boolean {
  return !/^(blob:|data:|https?:)/i.test(path);
}

/**
 * 路径 → /api/imagemeta 的 ref 参数（与 imageSrcUrl 同口径的引用形式映射）：
 * /api/gen?id=… → 还原 variantId；variantId / res:// / 本机绝对路径原样传 ref。
 */
export function imageMetaRefOf(path: string): string {
  const m = /^\/api\/gen\b.*[?&]id=([^&]+)/i.exec(path);
  if (m) return decodeURIComponent(m[1]);
  return path;
}

/**
 * Image 节点真正的 src：
 * - blob:/data:/http(s): → 原样（会话内临时）
 * - /api/gen?id=… → 原样（已登记变体，刷新可恢复）
 * - 本机绝对路径 → /api/media?path=…
 * - res://… 等工程路径 → /api/texture?path=…&projectId=…
 */
export function imageSrcUrl(path: string, projectId?: string | null, width?: number): string {
  if (isBrowserImageUrl(path)) {
    // /api/gen 也支持 w 参数
    if (width && width > 0 && path.startsWith("/api/gen")) {
      const sep = path.includes("?") ? "&" : "?";
      return `${path}${sep}w=${width}`;
    }
    return path;
  }
  if (/^[a-zA-Z]:[\\/]/.test(path) || path.startsWith("\\\\") || (path.startsWith("/") && !path.startsWith("res:")))
    return mediaUrl(path, projectId, width);
  return textureUrl(path, projectId, width);
}

/** 音频智能切分·质量档：整曲 librosa 分析（真节拍网格+真停顿），后端不可用时回 503，调用方降级本地轻量档。 */
export interface AudioSmartCutsReport {
  durationMs: number;
  tempo: number;
  cuts: { atMs: number; reason: "pause" | "beat"; confidence: number }[];
}

export async function analyzeAudioSmartCuts(projectId: string, mediaRef: string): Promise<AudioSmartCutsReport> {
  return api<AudioSmartCutsReport>("/api/audioSplit/analyze", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ projectId, mediaRef }),
  });
}

/** 分镜切点检测·质量档：PySceneDetect AdaptiveDetector（导演台同款），后端不可用时回 503，调用方降级手动切分。 */
export interface VideoSplitAnalyzeReport {
  durationMs: number;
  fps: number;
  cutFrames: number[];
  cutTimesMs: number[];
  shotCount: number;
  method: string;
  warnings: string[];
}

export async function analyzeVideoSplit(
  projectId: string,
  mediaRef: string,
  sensitivity?: string,
  minShotFrames?: number
): Promise<VideoSplitAnalyzeReport> {
  return api<VideoSplitAnalyzeReport>("/api/videoSplit/analyze", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ projectId, mediaRef, sensitivity, minShotFrames }),
  });
}

/** videoSplit filmstrip 单帧缩略 URL（按秒抽样，ffmpeg 直读本地文件）。 */
export function videoSplitThumbUrl(projectId: string, mediaRef: string, tSec: number): string {
  return `/api/videoSplit/thumb?projectId=${encodeURIComponent(projectId)}&mediaRef=${encodeURIComponent(mediaRef)}&t=${tSec.toFixed(2)}`;
}

/** 歌词打轴：demucs 人声分离 + WhisperX 识别对齐（本地 GPU/CPU 推理），行级时间戳 + LRC。 */
export interface LyricsAlignLine {
  startMs: number;
  endMs: number;
  text: string;
}

export interface LyricsAlignReport {
  tier: "whisperx";
  language: string;
  durationMs: number;
  lines: LyricsAlignLine[];
  lrc: string;
}

export async function analyzeLyricsAlign(projectId: string, mediaRef: string, lang?: string): Promise<LyricsAlignReport> {
  return api<LyricsAlignReport>("/api/lyricsAlign/analyze", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ projectId, mediaRef, lang: lang || undefined }),
  });
}

/** LRCLIB 候选条目：交界面人工挑选，不做静默默认。synced=false 的条目只有纯文本、暂不能打轴。 */
export interface LyricsCandidate {
  id: number;
  trackName: string | null;
  artistName: string | null;
  albumName: string | null;
  durationSec: number | null;
  synced: boolean;
  syncedLrc: string | null;
  plain: string | null;
}

export async function lookupLyrics(track: string, artist: string, durationMs: number): Promise<{ candidates: LyricsCandidate[] }> {
  return api<{ candidates: LyricsCandidate[] }>("/api/lyricsAlign/lookup", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ track, artist: artist || undefined, durationMs }),
  });
}

// ---------------------------------------------------------------- 帧素材处理（一条工作流）

/**
 * 序列帧合并为视频：帧 PNG 按播放序编码成 mp4（后端 ffmpeg 任务），音轨沿用 audioSourceRef 指定的
 * 源视频（不给 = 无声视频）。contentId = 派生的视频节点 id，产物挂它的版本栈。
 */
export async function submitSequenceToVideo(
  canvasId: string,
  body: { contentId: string; frameVariantIds: string[]; fps?: number; frameBeats?: number[]; audioSourceRef?: string }
): Promise<{ taskId: string; frames: number }> {
  return api<{ taskId: string; frames: number }>(withCanvas("/api/sequence/video", canvasId), {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

/**
 * 序列帧 → sprite sheet PNG：后端纯拼接（不跑推理），返回 object URL 供下载。
 * columns=0 单行；帧数多时按每行 N 帧换行。
 */
export async function exportSequenceSheet(
  canvasId: string,
  body: { frameVariantIds: string[]; columns?: number }
): Promise<string> {
  const res = await fetch(withCanvas("/api/sequence/sheet", canvasId), {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-Requested-With": "XMLHttpRequest" },
    body: JSON.stringify({ frameVariantIds: body.frameVariantIds, columns: body.columns ?? 0 }),
  });
  if (!res.ok) await throwApiError(res);
  return URL.createObjectURL(await res.blob());
}

// ===== 版本草稿（归后端）与版本保存 =====
//
// 键一律走 query（与后端 `TryReadDraftKey` 同口径）：screenId / versionKey。
// 纯类型与引用形态转换在 `image/layerDraft.ts`，这里只做 HTTP。
// 保存走后端 `/api/layer-draft/save`（与拆 UI 收工/停止同一 ScreenVersionSaver 实现，§18）。

/**
 * 草稿 CAS 冲突：`stepLayerDraft` 撞别人的 revision 时抛这个。
 * `currentRevision` = 对方当前的 revision（信封里没有就是 null），调用方据此重取再合并重推。
 */
export class LayerDraftConflictError extends ApiError {
  currentRevision: number | null;
  constructor(message: string, currentRevision: number | null = null) {
    super(409, message);
    this.name = "LayerDraftConflictError";
    this.currentRevision = currentRevision;
  }
}

/** 一次草稿写入的结果：`changed=false` 表示这一步没改变文档（已是最新的同一步）。 */
export interface LayerDraftMutation {
  changed: boolean;
  draft: LayerDraftDto;
}

/** GET /api/layer-draft — 草稿 + 会话态（都没有则两者皆 null）。 */
export function fetchLayerDraft(scope: LayerDraftScope): Promise<LayerDraftGet> {
  return api<LayerDraftGet>(`/api/layer-draft?${draftScopeQuery(scope)}`);
}

/** POST /api/layer-draft/open — 打开草稿（没有则由后端按该版本的图层文档种子生成）。 */
export async function openLayerDraft(scope: LayerDraftScope): Promise<LayerDraftDto> {
  const r = await api<{ draft: LayerDraftDto }>(`/api/layer-draft/open?${draftScopeQuery(scope)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: "{}",
  });
  return r.draft;
}

/**
 * POST /api/layer-draft/step — 提交一步（CAS：`expectedRevision` 对不上后端返回 409）。
 * 只该经草稿生命周期调用：文档与像素块必须是一起落下的同一步。
 */
export async function stepLayerDraft(
  scope: LayerDraftScope,
  body: { expectedRevision: number; actor?: string; label?: string; docAfter: LayerDoc }
): Promise<LayerDraftMutation> {
  try {
    return await api<LayerDraftMutation>(`/api/layer-draft/step?${draftScopeQuery(scope)}`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
  } catch (err) {
    if (err instanceof ApiError && err.status === 409) {
      let currentRevision: number | null = null;
      try {
        const env = JSON.parse(err.rawBody) as { currentRevision?: unknown };
        if (typeof env.currentRevision === "number") currentRevision = env.currentRevision;
      } catch {
        /* 信封不是 JSON：只要 status=409 就按冲突处理 */
      }
      throw new LayerDraftConflictError(err.message, currentRevision);
    }
    throw err;
  }
}

/** POST /api/layer-draft/undo — 服务端操作栈回退一步。 */
export function undoLayerDraft(scope: LayerDraftScope): Promise<LayerDraftMutation> {
  return api<LayerDraftMutation>(`/api/layer-draft/undo?${draftScopeQuery(scope)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: "{}",
  });
}

/** POST /api/layer-draft/redo — 服务端操作栈前进一步。 */
export function redoLayerDraft(scope: LayerDraftScope): Promise<LayerDraftMutation> {
  return api<LayerDraftMutation>(`/api/layer-draft/redo?${draftScopeQuery(scope)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: "{}",
  });
}

/**
 * POST /api/layer-draft/view — 图层视图标记（显隐 / 锁定 / 蒙版开关）。无损操作：不进操作栈、不动游标，
 * 但会 bump revision 并落库（刷新、其它页签都能看到）。只该经草稿生命周期的 `view` 调用。
 */
export function setLayerDraftView(scope: LayerDraftScope, layers: ViewPatch): Promise<LayerDraftMutation> {
  return api<LayerDraftMutation>(`/api/layer-draft/view?${draftScopeQuery(scope)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ layers }),
  });
}

/** POST /api/layer-draft/session — 会话态（参考图/参考线）；不进操作栈、不改 revision。 */
export async function setLayerDraftSession(scope: LayerDraftScope, session: unknown): Promise<void> {
  await api(`/api/layer-draft/session?${draftScopeQuery(scope)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ session }),
  });
}

/** POST /api/layer-draft/blob — 上传像素块，返回可写进文档的 `draft-blob:<hash>` 引用（按 screenId 寻址）。 */
export async function putLayerDraftBlob(
  scope: Pick<LayerDraftScope, "screenId">,
  pngBase64: string
): Promise<string> {
  const q = new URLSearchParams({ screenId: scope.screenId });
  const r = await api<{ ref: string }>(`/api/layer-draft/blob?${q.toString()}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ pngBase64 }),
  });
  return r.ref;
}

/** DELETE /api/layer-draft — 丢弃草稿（挂在草稿上的拆 UI 作业一并作废）。 */
export async function deleteLayerDraft(scope: LayerDraftScope): Promise<boolean> {
  const r = await api<{ deleted: boolean }>(`/api/layer-draft?${draftScopeQuery(scope)}`, { method: "DELETE" });
  return r.deleted;
}

/** POST /api/layer-draft/save — 把当前版本的草稿落成新版本（与收工/停止同一保存入口）。 */
export function saveScreenVersion(
  scope: LayerDraftScope,
  body: { compositePngBase64?: string }
): Promise<ScreenVersionSaveResult> {
  return api<ScreenVersionSaveResult>(`/api/layer-draft/save?${draftScopeQuery(scope)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

/** 版本保存结果。`versionKey` 是新版本身份（草稿键与切版本都用它，**不是**图哈希）。 */
export interface ScreenVersionSaveResult {
  noChange: boolean;
  /** 保存出的新版本身份；noChange 时缺省。 */
  versionKey?: string;
  /** 那一版的塌陷图引用：预览/下游取图用，不当身份使。 */
  variantId?: string;
  registeredLayers?: number;
  reusedLayers?: number;
  newFiles?: number;
  draftDeleted?: boolean;
}

/** GET /api/cutout-prompts — 抠图预制词库（单源在后端 config，前端只装载不写死）。 */
export function fetchCutoutPrompts(): Promise<{
  targets: { id: string; label: string; hint: string; word: string; placeholder: boolean }[];
  keepTail: string;
  completeBody: string;
  nearRemoveTemplate: string;
  keepShadowBody: string;
}> {
  return api("/api/cutout-prompts");
}

// ---------------------------------------------------------------- 界面（screens，本产品的一等资源）

/** 一块界面：布局文档的权威态在后端（layoutJson），前端只读后端 + 经写入口改。 */
export interface ScreenRow {
  screenId: string;
  name: string;
  /** 当前指向的版本身份；还没有版本 = null。 */
  currentVersionId: string | null;
  layoutJson: LayoutDoc | string | null;
  createdAt: string;
  updatedAt: string;
}

/** GET /api/screens — 界面清单（新→旧）。后端直接返回数组（ScreenRow[]）。 */
export async function fetchScreens(): Promise<ScreenRow[]> {
  const r = await api<ScreenRow[]>("/api/screens");
  return Array.isArray(r) ? r : [];
}

/** POST /api/screens — 新建界面（body { name }），返回建好的行。 */
export async function createScreen(name: string): Promise<ScreenRow> {
  return api<ScreenRow>("/api/screens", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ name }),
  });
}

/** GET /api/screen?screenId= — 单块界面 + 它的版本栈（新→旧）。 */
export interface ScreenVersionRow {
  /** 版本身份（= 界面的 currentVersionId）。 */
  versionKey: string;
  screenId: string;
  /** 版本代表图（资产 id）。 */
  variantId: string;
  createdAt: string;
}

export async function fetchScreen(
  screenId: string
): Promise<{ screen: ScreenRow; versions: ScreenVersionRow[] }> {
  return api(`/api/screen?screenId=${encodeURIComponent(screenId)}`);
}

/** POST /api/screen/rename — 改界面名（body { screenId, name }）。 */
export async function renameScreen(screenId: string, name: string): Promise<ScreenRow> {
  return api<ScreenRow>("/api/screen/rename", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ screenId, name }),
  });
}

/**
 * POST /api/screen/layout — 写版面 JSON。
 * 请求体键是 **`layout`**（后端 `StudioApp` 的 /api/screen/layout 只认这个键，且必须是结构化 LayoutDoc 对象）；
 * 后端原样落进 `screens.layout_json` 并播 `scope=screens`，返回 `{ok:true}`（不是 ScreenRow）。
 */
export async function saveScreenLayout(screenId: string, layout: LayoutDoc): Promise<void> {
  await api("/api/screen/layout", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ screenId, layout }),
  });
}

/** POST /api/ui-split/canvasSize — 改画布尺寸（与 agent 的 ui_split_canvas_size 同一入口；宽高须 16 的倍数）。 */
export async function saveScreenCanvasSize(screenId: string, width: number, height: number): Promise<void> {
  await api("/api/ui-split/canvasSize", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ screenId, width, height, actor: "user" }),
  });
}

/** DELETE /api/screen?screenId= — 删界面（版本栈连带）。 */
export async function deleteScreen(screenId: string): Promise<void> {
  await api(`/api/screen?screenId=${encodeURIComponent(screenId)}`, { method: "DELETE" });
}

/** 生成履历的前端视图（后端 GenerateRecord 的子集，camelCase）。 */
export interface ScreenTaskRecord {
  taskId: string;
  screenId: string;
  /** pending / running / downloading / done / failed / cancelled */
  status: string;
  error: string | null;
  mediaKind: string;
  /** 任务角色：ui_generate（MOSS 版面出图）/ remove_split / editor_inpaint / editor_outpaint 等 */
  role?: string | null;
  /** 下载阶段已收字节（仅 downloading 态有意义）。 */
  downloadReceivedBytes?: number | null;
  /** 下载阶段总字节（无 Content-Length 时 null）。 */
  downloadTotalBytes?: number | null;
  createdAt?: string;
}

/** GET /api/tasks/active?screenId= — 还在跑的生成任务（新→旧）。 */
export async function fetchActiveScreenTasks(screenId: string): Promise<ScreenTaskRecord[]> {
  return api<ScreenTaskRecord[]>(`/api/tasks/active?screenId=${encodeURIComponent(screenId)}`);
}

/** GET /api/tasks/list?screenId= — 该界面全部生成记录（新→旧）。 */
export async function fetchScreenTaskList(screenId: string): Promise<ScreenTaskRecord[]> {
  return api<ScreenTaskRecord[]>(`/api/tasks/list?screenId=${encodeURIComponent(screenId)}`);
}

/** POST /api/screen/import 的返回：源版本与代表图。 */
export interface ScreenImportResult {
  screenId: string;
  /** 落成的源版本身份（编辑器草稿键用它）。 */
  versionKey: string;
  /** 源图变体（预览取图用）。 */
  variantId: string;
  width: number;
  height: number;
}

/**
 * POST /api/screen/import — 导入 UI 图为 screen 的源版本。
 * 二进制体（application/octet-stream）+ `X-File-Name` 原始文件名（URL 编码；后端只取扩展名判格式）。
 * 用户内容原样入库（§20 只搬运）；不可解码的图后端拒收并给原因。
 */
export async function importScreenImage(screenId: string, fileName: string, bytes: ArrayBuffer): Promise<ScreenImportResult> {
  const res = await fetch(`/api/screen/import?screenId=${encodeURIComponent(screenId)}`, {
    method: "POST",
    headers: {
      "Content-Type": "application/octet-stream",
      "X-File-Name": encodeURIComponent(fileName),
      "X-Requested-With": "XMLHttpRequest",
    },
    body: bytes,
  });
  if (!res.ok) await throwApiError(res);
  return (await res.json()) as ScreenImportResult;
}

// ---------------------------------------------------------------- 工程文件（下载 / 导入，.uisp.zip）

/** POST /api/project-file/import 的返回：恢复出来的身份与新建标记。 */
export interface ProjectFileImportResult {
  screenId: string;
  versionKey: string;
  name: string;
  width: number;
  height: number;
  screenCreated: boolean;
  versionCreated: boolean;
  layoutRestored: boolean;
  assetCount: number;
  draftHasChanges: boolean;
}

/**
 * GET /api/project-file?screenId=&versionKey= — 下载工程 zip（清单 + 图层文档 + 全部资产）。
 * 从 Content-Disposition 的 filename* 取后端给的文件名（含界面名），取不到按 screenId 兜底。
 */export async function downloadProjectFile(screenId: string, versionKey: string): Promise<{ fileName: string; blob: Blob }> {
  const q = new URLSearchParams({ screenId, versionKey });
  const res = await fetch(`/api/project-file?${q.toString()}`);
  if (!res.ok) await throwApiError(res);
  const disposition = res.headers.get("content-disposition") ?? "";
  const match = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
  const fileName = match
    ? decodeURIComponent(match[1])
    : `${screenId}.uisp.zip`;
  return { fileName, blob: await res.blob() };
}

/**
 * POST /api/project-file/import — 上传工程 zip（octet-stream + X-File-Name）。
 * 后端校验清单/schema/资产哈希后恢复界面、版本、草稿与资产；非法工程明确报错（不静默兼容）。
 */
export async function importProjectFile(fileName: string, bytes: ArrayBuffer): Promise<ProjectFileImportResult> {
  const res = await fetch("/api/project-file/import", {
    method: "POST",
    headers: {
      "Content-Type": "application/octet-stream",
      "X-File-Name": encodeURIComponent(fileName),
      "X-Requested-With": "XMLHttpRequest",
    },
    body: bytes,
  });
  if (!res.ok) await throwApiError(res);
  return (await res.json()) as ProjectFileImportResult;
}

export interface LoadDemoResult {
  screenId: string;
  versionKey: string;
  name: string;
  width: number;
  height: number;
  readOnly: boolean;
}

/** POST /api/demo/load — 加载内置演示项目（已登录克隆到当前租户，未登录返回公开只读演示）。 */
export async function loadDemoProject(): Promise<LoadDemoResult> {
  return api<LoadDemoResult>("/api/demo/load", { method: "POST" });
}

/* ===== 增量恢复（浏览器 IndexedDB → 后端）：check 只读 → 上传缺的字节 → commit 补缺的元数据件 ===== */

/** check 回执：后端缺哪些件（全部为空/false = 不需要做任何事）。 */
export interface RestoreCheckResult {
  screenMissing: boolean;
  /** 后端界面没有版面、而工程带了版面（版面只补空缺，不覆盖）。 */
  layoutMissing: boolean;
  versionMissing: boolean;
  draftMissing: boolean;
  /** 缺的资产引用（draft-blob:… / 变体 id / /api/gen?id=…）。 */
  missingAssets: string[];
  missingSessionIds: string[];
  /** 后端没有的拆 UI 作业号（作业原文由 commit 带回）。 */
  missingJobIds: string[];
}

/** GET /api/project-file/jobs — 当前版本的拆 UI 作业原文 + 作业引用的资产引用（快照用）。 */
export function fetchUiSplitJobExport(
  screenId: string,
  versionKey: string
): Promise<{ jobs: unknown[]; assetRefs: string[]; tasks: unknown[] }> {
  const q = new URLSearchParams({ screenId, versionKey });
  return api(`/api/project-file/jobs?${q.toString()}`);
}

/** POST /api/restore/check — 本地清单对照后端，只读。 */
export function restoreCheck(body: unknown): Promise<RestoreCheckResult> {
  return api<RestoreCheckResult>("/api/restore/check", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

/** POST /api/restore/asset?… — 上传一块缺的资产字节（后端按 sha256 校验后落盘）。 */
export function restoreUploadAsset(screenId: string, ref: string, sha256: string, kind: string, bytes: Blob): Promise<unknown> {
  const q = new URLSearchParams({ screenId, ref, sha256, kind });
  return api(`/api/restore/asset?${q.toString()}`, {
    method: "POST",
    headers: { "Content-Type": "application/octet-stream" },
    body: bytes,
  });
}

/** POST /api/restore/composite?… — 上传缺的代表图；返回后端登记后的 variantId。 */
export async function restoreUploadComposite(screenId: string, sha256: string, bytes: Blob): Promise<string> {
  const q = new URLSearchParams({ screenId, sha256 });
  const r = await api<{ variantId: string }>(`/api/restore/composite?${q.toString()}`, {
    method: "POST",
    headers: { "Content-Type": "application/octet-stream" },
    body: bytes,
  });
  return r.variantId;
}

/** POST /api/restore/sessions?screenId= — 会话原文整份上传（Blob 原样作 body，前端不解析）；后端按会话号幂等落库。 */
export function restoreUploadSessions(screenId: string, blob: Blob): Promise<unknown> {
  const q = new URLSearchParams({ screenId });
  return api(`/api/restore/sessions?${q.toString()}`, {
    method: "POST",
    headers: { "Content-Type": "application/octet-stream" },
    body: blob,
  });
}

/** POST /api/restore/commit — 补齐缺的元数据件（只带缺的那几件，其余为 null / 空；会话不走这里）。 */
export async function restoreCommit(body: unknown): Promise<void> {
  await api("/api/restore/commit", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
}

/**
 * POST /api/screen/export-package?screenId=&versionKey= — 下载素材包 zip。
 * 传了 psdBytes 则先把 PSD 上传（octet-stream + X-File-Name），后端把它和逐层 PNG + index.json 打成一个 zip；
 * 不传则只出 PNG + index.json。
 */
export async function downloadAssetPackage(
  screenId: string,
  versionKey: string,
  psd?: { bytes: Uint8Array; fileName: string }
): Promise<{ fileName: string; blob: Blob }> {
  const q = new URLSearchParams({ screenId, versionKey });
  const hasPsd = psd !== undefined;
  // Uint8Array（可能只是大 buffer 的视图）→ 独立 ArrayBuffer，作为 fetch body。
  const psdBody = psd
    ? (psd.bytes.buffer.slice(psd.bytes.byteOffset, psd.bytes.byteOffset + psd.bytes.byteLength) as ArrayBuffer)
    : null;
  const res = await fetch(`/api/screen/export-package?${q.toString()}`, {
    method: hasPsd ? "POST" : "GET",
    headers: {
      "X-Requested-With": "XMLHttpRequest",
      ...(psd
        ? {
            "Content-Type": "application/octet-stream",
            "X-File-Name": encodeURIComponent(psd.fileName),
          }
        : {}),
    },
    ...(psdBody ? { body: psdBody } : {}),
  });
  if (!res.ok) await throwApiError(res);
  const disposition = res.headers.get("content-disposition") ?? "";
  const match = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
  const fileName = match ? decodeURIComponent(match[1]) : `${screenId}.zip`;
  return { fileName, blob: await res.blob() };
}
