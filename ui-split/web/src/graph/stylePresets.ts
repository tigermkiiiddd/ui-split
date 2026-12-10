/**
 * 生图风格词库（image-node-style-presets spec）：
 * 类似 Stable Diffusion 的分类型提示词——界面显中文 label，提交用英文 prompt 关键词。
 * 单源在后端 config/style_presets.json：前端经 GET /api/style-presets 启动时装载，
 * Agent 经 list_style_presets 工具读同一份（禁止前端再写死第二份词库）。
 * 选中结果存 NodeState.styleTags（英文关键词），提交时由 useGenerateActions 拼进 prompt
 * （连线文本 + 角色形象卡 + 风格词 + 手输，combinePrompt 去重）。
 */
import { fetchStylePresets } from "../api";

export interface StyleTag {
  id: string;
  /** 界面显示（中文） */
  label: string;
  /** 提交进 prompt 的英文关键词 */
  prompt: string;
}

export interface StyleCategory {
  id: string;
  label: string;
  tags: StyleTag[];
}

let categories: StyleCategory[] = [];
let labelByPrompt = new Map<string, string>();
let loading: Promise<void> | null = null;
let loadError: string | null = null;

/**
 * 启动时装载词库（幂等）。**失败不降级、不留一份镜像**：记下错误原因并清缓存以便重试。
 * 单源在 config/style_presets.json（§13）；拉不到 = 这条链断了，ui-split 当前无风格词 UI 消费者，
 * 所以这里只如实记错误，不编造第二份词库。
 */
export function loadStylePresets(): Promise<void> {
  loading ??= fetchStylePresets()
    .then((r) => {
      categories = r.categories;
      labelByPrompt = new Map(
        categories.flatMap((c) => c.tags.map((t) => [t.prompt, t.label] as const))
      );
      loadError = null;
    })
    .catch((e: unknown) => {
      const detail = String((e as { message?: unknown })?.message ?? e);
      loadError = detail;
      categories = [];
      labelByPrompt = new Map();
      loading = null; // 允许重试
      console.error("style presets load failed", detail);
    });
  return loading;
}

/** 词库装载失败的原因（成功或还没开始 = null）。 */
export function stylePresetsError(): string | null {
  return loadError;
}

/** 已装载的分类；未装载时为空数组（词库菜单属用户交互，触发时启动装载早已完成）。 */
export function styleCategories(): StyleCategory[] {
  return categories;
}

/** 英文关键词 → 中文 label（已选标签排显示用；词库外的旧数据回退显示原文）。 */
export function styleLabelOf(prompt: string): string {
  return labelByPrompt.get(prompt) ?? prompt;
}
