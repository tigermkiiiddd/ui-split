/**
 * 抠图预制提示词（前端消费侧）。
 * **数据单源在后端 config/cutout_prompt_presets.json**（规约 §13：前端不得写死第二份词库）——
 * 启动经 GET /api/cutout-prompts 装载缓存；本模块只保留「拼装/解析」的纯函数（它们操作的是词库数据，
 * 数据正确性在后端，这里只是把词拼成句子）。
 * 组合顺序（对齐教程四段结构）：①对象按钮（【】里的词）→ ②贴身移除（可选）→ ③「去除遮挡并补全」
 * 复选框 → ④「保留阴影光影」复选框 → 固定后缀。子句间逗号串接，固定后缀前落分号。
 */
import { fetchCutoutPrompts } from "../api";
import { msg } from "../i18n/messages";

export interface CutoutTarget {
  id: string;
  /** 界面显示 */
  label: string;
  /** 按钮悬停说明 */
  hint: string;
  /** 【】里的词（placeholder=true 时是占位，用户要替换） */
  word: string;
  placeholder: boolean;
}

export interface CutoutPromptCatalog {
  targets: CutoutTarget[];
  keepTail: string;
  completeBody: string;
  /** ②贴身移除子句模板（{item} 换成不要的东西名），自带前导逗号 */
  nearRemoveTemplate: string;
  /** ④保留阴影光影话术，自带句尾分号 */
  keepShadowBody: string;
}

let catalog: CutoutPromptCatalog | null = null;
let loadError: string | null = null;
let loading: Promise<void> | null = null;

/**
 * 启动时装载（幂等）。**失败不降级**：记下错误原因供界面显式提示，并清缓存以便下次重试。
 * 唯一的真相是后端 config/cutout_prompt_presets.json——装载不到就说明这条链断了，
 * 不能让弹窗继续用另一份词工作。
 */
export function loadCutoutPrompts(): Promise<void> {
  loading ??= fetchCutoutPrompts()
    .then((r) => {
      catalog = r;
      loadError = null;
    })
    .catch((e: unknown) => {
      const detail = String((e as { message?: unknown })?.message ?? e);
      loadError = detail;
      catalog = null;
      loading = null; // 允许重试
      console.error("cutout prompts load failed", detail);
    });
  return loading;
}

/**
 * 当前词库：**只认后端那一份**（单源 config/cutout_prompt_presets.json，§13）。
 *
 * 未装载 / 装载失败时**明确抛错**，不返回内置镜像——镜像会让「后端词库坏了」表现为
 * 「弹窗照常工作、但按钮词跟后端不一致」，错误藏进链路里谁也发现不了（§20 禁止兜底式补丁）。
 * 调用方（`AiRemoveSplitModal`）据此显示错误条并禁用提交。
 */
export function cutoutCatalog(): CutoutPromptCatalog {
  if (!catalog) throw new Error(msg().misc.image.cutoutPromptsNotLoaded);
  return catalog;
}

/** 词库是否已装载（弹窗据此决定渲染表单还是错误条）。 */
export function cutoutCatalogReady(): boolean {
  return catalog !== null;
}

/** 词库装载失败的原因（成功或还没开始 = null）。 */
export function cutoutCatalogError(): string | null {
  return loadError;
}

/** 拼装选项：②③④三个可选槽位，按①②③④顺序串进主句。 */
export interface CutoutComposeOptions {
  /** ②贴身移除词（填了按 nearRemoveTemplate 拼成「，移除XX」） */
  nearRemove?: string;
  /** ③去除遮挡并补全 */
  complete: boolean;
  /** ④保留主体周围阴影光影 */
  keepShadow?: boolean;
}

/** 组合一条抠图提示词（后端原样透传，不加触发词）。子句间逗号串接；固定后缀前落分号。 */
export function composeCutoutPrompt(word: string, opts: CutoutComposeOptions, cat: CutoutPromptCatalog = cutoutCatalog()): string {
  // i18n-exempt: 以下为拼装送给模型的抠图提示词（语法标记与正文，随模型语言口径，不随界面语言变）
  let s = `抠出【${word}】`;
  const near = opts.nearRemove?.trim();
  if (near) s += cat.nearRemoveTemplate.replace("{item}", near);
  if (opts.complete) s += (s.endsWith("；") ? "" : "，") + cat.completeBody; // i18n-exempt: 提示词子句拼接（送模型）
  if (opts.keepShadow) s += (s.endsWith("；") ? "" : "，") + cat.keepShadowBody; // i18n-exempt: 提示词子句拼接（送模型）
  return s + (s.endsWith("；") ? "" : "；") + cat.keepTail; // i18n-exempt: 提示词子句拼接（送模型）
}

/** 弹窗打开时的默认提示词（= 主体 + 补全）。 */
export function defaultCutoutPrompt(cat: CutoutPromptCatalog = cutoutCatalog()): string {
  return composeCutoutPrompt(cat.targets[0]?.word ?? "主体", { complete: true }, cat); // i18n-exempt: 提示词兜底词（送模型）
}

/** 当前提示词【】里的词（取不到 = null）。 */
export function cutoutWordOf(prompt: string): string | null {
  const m = /抠出【([^】]*)】/.exec(prompt); // i18n-exempt: 与提示词模板匹配的正则（逻辑）
  return m ? m[1] : null;
}

/** 当前提示词是否勾选了补全（含补全话术即视为勾选）。 */
export function isCutoutComplete(prompt: string, cat: CutoutPromptCatalog = cutoutCatalog()): boolean {
  return prompt.includes(cat.completeBody);
}

/**
 * 当前提示词的②贴身移除词（「抠出【词】，移除XX」里的 XX；取不到 = null）。
 * 补全话术开头同样是「移除背景和…」——捕获段正好是它的开头时不算②（那是补全子句，不是贴身移除）。
 */
export function cutoutNearRemoveOf(prompt: string, cat: CutoutPromptCatalog = cutoutCatalog()): string | null {
  const m = /抠出【[^】]*】，移除([^，；【】]+)/.exec(prompt); // i18n-exempt: 与提示词模板匹配的正则（逻辑）
  if (!m) return null;
  if (cat.completeBody.startsWith(`移除${m[1]}`)) return null; // i18n-exempt: 与提示词模板比对（逻辑）
  return m[1];
}

/** 当前提示词是否勾选了保留阴影光影（含保留话术即视为勾选）。 */
export function isCutoutKeepShadow(prompt: string, cat: CutoutPromptCatalog = cutoutCatalog()): boolean {
  return prompt.includes(cat.keepShadowBody);
}

/**
 * 从现有提示词派生各槽位后重拼；patch 只覆盖点名的槽位，其余保持现状。
 * 对象按钮 / 三个复选框 / ②输入框共用这一个入口——【】里用户换过的词不丢。
 */
export function recomposeCutoutPrompt(
  prompt: string,
  patch: Partial<CutoutComposeOptions>,
  fallbackWord: string,
  cat: CutoutPromptCatalog = cutoutCatalog(),
): string {
  const word = cutoutWordOf(prompt) ?? fallbackWord;
  const nearRemove = patch.nearRemove !== undefined ? patch.nearRemove : (cutoutNearRemoveOf(prompt, cat) ?? "");
  const complete = patch.complete ?? isCutoutComplete(prompt, cat);
  const keepShadow = patch.keepShadow ?? isCutoutKeepShadow(prompt, cat);
  return composeCutoutPrompt(word, { nearRemove, complete, keepShadow }, cat);
}

/** 切换补全复选框：其余槽位保持现状；【】取不到时用 fallbackWord。 */
export function toggleCutoutComplete(prompt: string, complete: boolean, fallbackWord: string, cat: CutoutPromptCatalog = cutoutCatalog()): string {
  return recomposeCutoutPrompt(prompt, { complete }, fallbackWord, cat);
}

/** 切换保留阴影复选框：其余槽位保持现状；【】取不到时用 fallbackWord。 */
export function toggleCutoutKeepShadow(prompt: string, keepShadow: boolean, fallbackWord: string, cat: CutoutPromptCatalog = cutoutCatalog()): string {
  return recomposeCutoutPrompt(prompt, { keepShadow }, fallbackWord, cat);
}

/** 提示词里还留着没换掉的占位词时返回它（提交前拦下），否则 null。 */
export function unfilledCutoutPlaceholder(prompt: string, cat: CutoutPromptCatalog = cutoutCatalog()): string | null {
  for (const target of cat.targets) {
    if (target.placeholder && prompt.includes(`【${target.word}】`)) return target.word; // i18n-exempt: 与提示词文本匹配（逻辑）
  }
  return null;
}

/** 【】里是占位词时返回它在提示词里的选区范围（点按钮后自动选中，直接打字替换）；否则 null。 */
export function cutoutPlaceholderRange(prompt: string, cat: CutoutPromptCatalog = cutoutCatalog()): { start: number; end: number } | null {
  const m = /抠出【([^】]*)】/.exec(prompt); // i18n-exempt: 与提示词模板匹配的正则（逻辑）
  if (!m) return null;
  const isPlaceholder = cat.targets.some((t) => t.placeholder && t.word === m[1]);
  if (!isPlaceholder) return null;
  const start = m.index + "抠出【".length; // i18n-exempt: 提示词前缀长度（逻辑）
  return { start, end: start + m[1].length };
}
