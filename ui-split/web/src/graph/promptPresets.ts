/**
 * 图片节点提示词模板库（宫格生成/推演、角色/画面卡、场景/道具卡、NSFW 表情卡、重绘）：
 * 单源在后端 config/prompt_presets.json——前端「＋宫格/＋模板」菜单经 GET /api/prompt-presets
 * 启动时装载，Agent 经 assemble_prompt 的 template 枚举读同一份（禁止前端 TS 写死第二份模板库，
 * 否则 Agent 查不到模板——本文件替代旧 actionPresets.ts 的模板常量）。
 * 模板正文为固定版式约束；带主题时以「。画面主题：主题」追加（buildGridPrompt，与后端
 * assemble_prompt 的合成规则同一口径）。
 */
import { fetchPromptPresets } from "../api";
import { applyBackgroundToken } from "./backgroundPresets";

export interface PromptPreset {
  id: string;
  /** 界面显示（中文） */
  label: string;
  /** 固定版式模板全文 */
  template: string;
  referenceImage?: string;
  aspect?: string;
}

export interface PromptPresetFamily {
  id: string;
  label: string;
  presets: PromptPreset[];
}

let families: PromptPresetFamily[] = [];
let loading: Promise<void> | null = null;

/** 启动时装载模板库（幂等）。失败保留空目录并清缓存，下次调用可重试。 */
export function loadPromptPresets(): Promise<void> {
  loading ??= fetchPromptPresets()
    .then((r) => {
      families = r.families;
    })
    .catch((e) => {
      console.error("prompt presets load failed", e);
      loading = null;
    });
  return loading;
}

/** 已装载的族；未装载时为空数组（菜单属用户交互，触发时启动装载早已完成）。 */
export function promptPresetFamilies(): PromptPresetFamily[] {
  return families;
}

/** 按族 id 取模板清单（族未装载/未知返回空数组，菜单渲染安全）。 */
export function promptPresetsOf(familyId: string): PromptPreset[] {
  return families.find((f) => f.id === familyId)?.presets ?? [];
}

/** 跨族按模板 id 找一条（如提取色卡子节点孵化取 colorPalette）。 */
export function promptPresetOf(familyId: string, presetId: string): PromptPreset | undefined {
  return promptPresetsOf(familyId).find((p) => p.id === presetId);
}

/**
 * 合成宫格/卡片类提示词：模板 + 本节点 prompt（可选，追加为画面主题约束）。
 * 模板正文的 {background} 占位符按 backgroundId（源节点 background 字段）就地解析——
 * 本函数的产出是烘焙成型的 prompt，不再走提交组装解析。
 */
export function buildGridPrompt(preset: PromptPreset, basePrompt?: string, backgroundId?: string): string {
  const base = (basePrompt ?? "").trim();
  const composed = base ? `${preset.template}。画面主题：${base}` : preset.template; // i18n-exempt: 发给模型的生图提示词正文
  return applyBackgroundToken(composed, backgroundId);
}
