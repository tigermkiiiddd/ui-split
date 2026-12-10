/**
 * 卡片背景词库（白/黑/洋红/纯绿/绿幕/蓝幕/无影棚系）：单源在后端 config/background_presets.json——
 * 前端「背景 ▾」选择菜单经 GET /api/background-presets 启动时装载，Agent 经 set_node_state 的
 * background 枚举写同一份（禁止前端 TS 写死第二份词库）。
 * 卡片类模板正文中的 {background} 占位符在提交组装/烘焙时按节点 background 字段解析
 * （applyBackgroundToken，与后端 AgentNodeSubmit 同口径）；后端已按条目附「禁止环境色污染主体」，
 * 前端只消费解析后的 text，不做二次组装。
 */
import { fetchBackgroundPresets } from "../api";

export interface BackgroundPreset {
  id: string;
  /** 界面显示（中文） */
  label: string;
  /** 解析后的完整背景段（后端已组装污染禁令），提交组装时替换模板占位符用 */
  text: string;
}

/** 模板正文中的背景占位符（与后端 BackgroundPresetCatalog.Token 同串） */
export const BACKGROUND_TOKEN = "{background}";
/** 词库未装载时的兜底解析文本（白色 + 污染禁令，与后端 FallbackText 同文案） */
const FALLBACK_TEXT =
  "纯白色背景，背景纯净、无杂物、无投影，禁止环境色污染主体（背景颜色不得反射、渗透或晕染到画面主体上，主体保持自身本色）"; // i18n-exempt: 发给模型的背景提示词正文（与后端 FallbackText 同文）

let backgrounds: BackgroundPreset[] = [];
let defaultId = "white";
let loading: Promise<void> | null = null;

/** 启动时装载背景词库（幂等）。失败保留空目录并清缓存，下次调用可重试。 */
export function loadBackgroundPresets(): Promise<void> {
  loading ??= fetchBackgroundPresets()
    .then((r) => {
      backgrounds = r.backgrounds;
      defaultId = r.defaultId || "white";
    })
    .catch((e) => {
      console.error("background presets load failed", e);
      loading = null;
    });
  return loading;
}

/** 已装载的背景清单；未装载时为空数组（菜单属用户交互，触发时启动装载早已完成）。 */
export function backgroundPresets(): BackgroundPreset[] {
  return backgrounds;
}

/** 按 id 取一条（未装载/未知返回 undefined）。 */
export function backgroundOf(id: string | undefined): BackgroundPreset | undefined {
  if (!id) return undefined;
  return backgrounds.find((b) => b.id === id);
}

/** 缺省背景 id（词库未装载时回落 white）。 */
export function defaultBackgroundId(): string {
  return defaultId;
}

/** 节点当前生效的背景 id（未写 = 缺省）。 */
export function effectiveBackgroundId(background: string | undefined): string {
  return background || defaultId;
}

/**
 * 把 text 中的 {background} 占位符按 backgroundId 解析成背景段（未装载/未知回落缺省条目，
 * 目录为空回落内置白色兜底文案）。提交组装与模板烘焙的统一出口：占位符永不裸漏给生成模型。
 */
export function applyBackgroundToken(text: string, backgroundId: string | undefined): string {
  if (!text.includes(BACKGROUND_TOKEN)) return text;
  const bg = backgroundOf(backgroundId) ?? backgroundOf(defaultId);
  return text.split(BACKGROUND_TOKEN).join(bg?.text ?? FALLBACK_TEXT);
}
