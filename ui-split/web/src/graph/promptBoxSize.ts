import { PROMPT_CARD } from "../config/settings";

function visiblePromptText(text: string): string {
  return text.replace(/\[@([^\]]*)\]\(#ref:[^)\s]+\)/g, "@$1");
}

/** 合并连线文本 + 手输，供宽高估算（空段跳过）。 */
export function promptSizingText(prompt: string, linkedPrompt?: string): string {
  return [linkedPrompt, visiblePromptText(prompt)].filter((s) => (s ?? "").length > 0).join("\n");
}

/**
 * 长提示词自动加宽：取「总字数加宽」与「最长行加宽」的较大值，夹在 min/max。
 * 数值真相源 = settings.json → promptCard。
 */
export function promptPanelWidthPx(prompt: string, linkedPrompt?: string): number {
  const cfg = PROMPT_CARD;
  const text = promptSizingText(prompt, linkedPrompt);
  if (!text) return cfg.minWidthPx;
  const chars = text.length;
  let longest = 0;
  for (const line of text.split("\n")) {
    if (line.length > longest) longest = line.length;
  }
  const fromChars = cfg.minWidthPx + Math.max(0, chars - cfg.expandAtChars) * cfg.widthPerExtraCharPx;
  const fromLine = cfg.minWidthPx + Math.max(0, longest - cfg.expandAtLineChars) * cfg.widthPerLineCharPx;
  return Math.round(Math.min(cfg.maxWidthPx, Math.max(cfg.minWidthPx, fromChars, fromLine)));
}

/**
 * 面板最终宽度：取「按文本估算」与「底栏实测自然宽（封顶 actionMaxWidthPx）」的较大值，再夹 max。
 * 底栏封顶是关键——动作行控件随模型 capabilities 增减，不封顶则按钮越加越多、卡片被一路撑到 maxWidthPx。
 * 数值真相源 = settings.json → promptCard。
 */
export function promptPanelWidth(textWidthPx: number, footerWidthPx: number): number {
  const cfg = PROMPT_CARD;
  const footer = Math.min(Math.max(0, footerWidthPx), cfg.actionMaxWidthPx);
  return Math.min(cfg.maxWidthPx, Math.max(cfg.minWidthPx, textWidthPx, footer));
}

/** 行高与纵向内边距（px），按元素实际计算样式取值——胶囊框与 textarea 字号不同也能各自算准。 */
function promptBoxLineMetrics(el: HTMLElement): { linePx: number; padY: number } {
  const cs = getComputedStyle(el);
  const fontSize = parseFloat(cs.fontSize) || 13;
  const lineHeight = cs.lineHeight === "normal" ? fontSize * 1.55 : parseFloat(cs.lineHeight) || fontSize * 1.55;
  const padY = (parseFloat(cs.paddingTop) || 0) + (parseFloat(cs.paddingBottom) || 0);
  return { linePx: lineHeight, padY };
}

/**
 * 按内容撑高提示词框（textarea / 引用胶囊 contentEditable 通用）：
 * 夹在 settings promptCard 的 minLines..maxLines 行内动态适应，超过上限后框内滚动。
 */
export function fitPromptBoxHeight(el: HTMLElement): void {
  const { minLines, maxLines } = PROMPT_CARD;
  const { linePx, padY } = promptBoxLineMetrics(el);
  const minPx = Math.ceil(minLines * linePx + padY);
  const maxPx = Math.ceil(maxLines * linePx + padY);
  el.style.height = "0px";
  const needed = el.scrollHeight;
  el.style.height = `${Math.min(maxPx, Math.max(minPx, needed))}px`;
  el.style.overflowY = needed > maxPx ? "auto" : "hidden";
}
