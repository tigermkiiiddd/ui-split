import { imageSrcUrl } from "../../../../api";
import { fmt } from "../../../../i18n/format";
import { msg } from "../../../../i18n/messages";
import type { UiSplitAttemptView, UiSplitElementView, UiSplitJobView } from "../../useUiSplitJob";

/**
 * 拆 UI 面板的纯函数（无 React、无请求）：状态 → 色调/图标依据、阶段推导、圆环弧段、裁切样式。
 * 面板只显示后端给的事实，这里不做"好不好"的判断；所有枚举口径与 UiSplitService.cs 对齐。
 */

/** 色调：面板里所有状态图形（外框 / 圆点 / 圆标 / 图标）只从这几档取色，取值在 app.css 的 --ui-split-* 令牌里。 */
export type Tone = "ok" | "wait" | "run" | "bad" | "idle" | "lock" | "discard" | "stop";

// ─── 阶段条 ───

export const STAGE_ORDER = ["list", "omission_check", "align", "layering", "cutout", "text", "finish"] as const;
export type StageKey = (typeof STAGE_ORDER)[number];

/** 阶段的界面名（随语言变，按调用时求值）。 */
export function stageLabel(key: StageKey): string {
  const s = msg().layerEditorPanels.uiSplit.stages;
  switch (key) {
    case "list":
      return s.list;
    case "omission_check":
      return s.omissionCheck;
    case "align":
      return s.align;
    case "layering":
      return s.layering;
    case "cutout":
      return s.cutout;
    case "text":
      return s.text;
    case "finish":
      return s.finish;
  }
}

export type StageStatus = "done" | "current" | "pending";

/** 某阶段的图形状态：已完成 / 当前（stage 指向它）/ 未到。 */
export function stageStatus(stage: string, stagesDone: readonly string[], key: string): StageStatus {
  if (stagesDone.includes(key)) return "done";
  if (stage === key) return "current";
  return "pending";
}

// ─── 尝试（每次抠图） ───

/** 后端 AttemptStateOf 的派生枚举（中文字面量，与后端一字不差）。 */
export const ATTEMPT_STATE = {
  running: "在抠", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
  failed: "失败", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
  adopted: "已采用", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
  replaced: "被新尝试替换", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
  rejected: "未采用", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
  waiting: "待判断", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
  /** 元素改过框/形状，这次抠图是按旧框切的，作废（后端 StaleReason 现算）。 */
  stale: "已失效", // i18n-exempt: 后端派生枚举字面量，比较用，与后端一字不差
} as const;

/** 尝试状态的界面文字（后端枚举值 → 当前语言）；不认识的值原样返回。 */
export function attemptStateText(state: string): string {
  const s = msg().layerEditorPanels.uiSplit.attemptState;
  switch (state) {
    case ATTEMPT_STATE.running:
      return s.running;
    case ATTEMPT_STATE.failed:
      return s.failed;
    case ATTEMPT_STATE.adopted:
      return s.adopted;
    case ATTEMPT_STATE.replaced:
      return s.replaced;
    case ATTEMPT_STATE.rejected:
      return s.rejected;
    case ATTEMPT_STATE.waiting:
      return s.waiting;
    case ATTEMPT_STATE.stale:
      return s.stale;
    default:
      return state;
  }
}

export function attemptTone(state: string): Tone {
  switch (state) {
    case ATTEMPT_STATE.running:
      return "run";
    case ATTEMPT_STATE.adopted:
      return "ok";
    case ATTEMPT_STATE.waiting:
      return "wait";
    case ATTEMPT_STATE.failed:
    case ATTEMPT_STATE.stale:
      return "bad";
    default:
      // 被新尝试替换 / 未采用 / 未知枚举：灰色，不冒充任何结论
      return "idle";
  }
}

export type AttemptIconKey = "check" | "eye" | "loader" | "x" | "circle";

/** 尝试状态对应的图标名（详情小方块与大图弹窗顶栏共用）。 */
export function attemptIconKey(state: string): AttemptIconKey {
  switch (state) {
    case ATTEMPT_STATE.adopted:
      return "check";
    case ATTEMPT_STATE.waiting:
      return "eye";
    case ATTEMPT_STATE.running:
      return "loader";
    case ATTEMPT_STATE.failed:
      return "x";
    default:
      return "circle";
  }
}

export function latestAttempt(attempts: readonly UiSplitAttemptView[]): UiSplitAttemptView | null {
  return attempts.length > 0 ? attempts[attempts.length - 1]! : null;
}

/**
 * 参照裁片的底图变体（行缩略图 / 展开第一格）：选中的尝试有输入记录 = 那次送进工作流的输入图（模型当时看到的样子）；
 * 否则 = 元素的 refVariantId（后端单源：有尝试取最近输入，无尝试取当前底图）。
 */
export function refCropVariantId(e: UiSplitElementView, attempt: UiSplitAttemptView | null): string | null {
  return attempt?.sourceVariantId ?? e.refVariantId;
}

/** 最近一次有抠图产物的尝试（行缩略图用）；没有 = null。 */
export function latestCutoutAttempt(attempts: readonly UiSplitAttemptView[]): UiSplitAttemptView | null {
  for (let i = attempts.length - 1; i >= 0; i -= 1) {
    if (attempts[i]!.variantId) return attempts[i]!;
  }
  return null;
}

// ─── 元素（一行一个） ───

export type ElementVisual = "done" | "wait" | "running" | "abandoned" | "locked" | "todo" | "stale";

/**
 * 元素行的图形态（优先级：放弃 > 已失效 > 完成 > 在抠 > 待判断 > 被压着 > 未做）。
 * 「已失效」= 元素改过 bbox/shape，之前按旧框切出的抠图作废、必须重抠（后端 StaleReason 现算）：
 * 已采用的元素也算在内——它的落层按旧框切的，不收工就过不去，所以压在「完成」前面显示。
 */
export function elementVisual(e: UiSplitElementView): ElementVisual {
  if (e.liveState === "abandoned") return "abandoned";
  if (e.staleAcceptedReason) return "stale";
  if (latestAttempt(e.attempts)?.state === ATTEMPT_STATE.stale) return "stale";
  if (e.liveState === "done") return "done";
  if (e.liveState === "running") return "running";
  if (latestAttempt(e.attempts)?.state === ATTEMPT_STATE.waiting) return "wait";
  if (e.blockedBy.length > 0) return "locked";
  return "todo";
}

/** 已失效的原因（元素级优先：已采用的落层按旧框切；否则取最近一次尝试的）。没有 = null。 */
export function staleNote(e: UiSplitElementView): string | null {
  return e.staleAcceptedReason ?? latestAttempt(e.attempts)?.staleReason ?? null;
}

export function visualTone(v: ElementVisual): Tone {
  switch (v) {
    case "done":
      return "ok";
    case "wait":
      return "wait";
    case "running":
      return "run";
    case "abandoned":
      return "bad";
    case "stale":
      return "bad";
    case "locked":
      return "lock";
    case "todo":
      return "idle";
  }
}

export function countVisuals(elements: readonly UiSplitElementView[]): Record<ElementVisual, number> {
  const out: Record<ElementVisual, number> = {
    done: 0,
    wait: 0,
    running: 0,
    abandoned: 0,
    locked: 0,
    todo: 0,
    stale: 0,
  };
  for (const e of elements) out[elementVisual(e)] += 1;
  return out;
}

/** 文字类元素（行尾加「T」图标）：纯文本 / 艺术字 / 动态文本 / 动态数值。 */
const TEXT_CATEGORIES: ReadonlySet<string> = new Set(["text", "art_text", "dynamic_text", "dynamic_number"]);

export function isTextElement(category: string): boolean {
  return TEXT_CATEGORIES.has(category);
}

/** 被抹提示（角标悬停文字）：列出把它所在区域覆盖掉的已采用元素；没有 = null。 */
export function erasedNote(e: UiSplitElementView): string | null {
  if (e.erasedBy.length === 0) return null;
  const m = msg().layerEditorPanels.uiSplit;
  const list = e.erasedBy.map((r) => fmt(m.extractForm.elementRef, { id: r.elementId, name: r.name })).join(m.listSeparator);
  return fmt(m.viewModel.erasedBy, { list });
}

// ─── 列表筛选 / 排序 ───

export type PanelFilter = "all" | "todo" | "inflight" | "done" | "abandoned" | "stale";

/** 筛选项（顺序即显示顺序）；界面名由 layerEditorPanels.uiSplit.filter 按 key 取。 */
export const PANEL_FILTERS: readonly { key: PanelFilter }[] = [
  { key: "all" },
  { key: "todo" },
  { key: "inflight" },
  { key: "stale" },
  { key: "done" },
  { key: "abandoned" },
];

/** 上层在上（z 降序）。返回新数组，不改入参。 */
export function sortTopFirst(list: readonly UiSplitElementView[]): UiSplitElementView[] {
  return [...list].sort((a, b) => b.z - a.z);
}

export function filterElements(list: readonly UiSplitElementView[], filter: PanelFilter): UiSplitElementView[] {
  if (filter === "all") return [...list];
  if (filter === "inflight") return list.filter((e) => e.liveState === "running");
  if (filter === "stale") return list.filter((e) => elementVisual(e) === "stale");
  return list.filter((e) => e.state === filter);
}

// ─── 顶栏：圆环 / 作业状态 / 线路 ───

export interface RingArc {
  tone: Tone;
  /** stroke-dasharray 的值（"弧长 间隙"）。 */
  dash: string;
  /** stroke-dashoffset：让本段接在前面各段之后。 */
  offset: number;
}

/**
 * 圆环弧段：按 parts 顺序依次排布，分母 = total（不是各段之和，未完成的留空）。
 * 段计数为 0 或 total ≤ 0 时跳过。
 */
export function ringArcs(
  total: number,
  parts: readonly { tone: Tone; count: number }[],
  circumference: number
): RingArc[] {
  const arcs: RingArc[] = [];
  if (total <= 0) return arcs;
  let acc = 0;
  for (const p of parts) {
    if (p.count <= 0) continue;
    const len = Math.min(circumference, (p.count / total) * circumference);
    arcs.push({ tone: p.tone, dash: `${len} ${circumference - len}`, offset: -acc });
    acc += len;
  }
  return arcs;
}

export type JobStatusKey = "running" | "done" | "stopped" | "discarded" | "idle" | "unknown";

export function jobStatusInfo(status: string): { key: JobStatusKey; label: string; tone: Tone } {
  const s = msg().layerEditorPanels.uiSplit.viewModel.jobStatus;
  switch (status) {
    case "running":
      return { key: "running", label: s.running, tone: "run" };
    case "done":
      return { key: "done", label: s.done, tone: "ok" };
    case "stopped":
      return { key: "stopped", label: s.stopped, tone: "stop" };
    case "discarded":
      return { key: "discarded", label: s.discarded, tone: "discard" };
    case "idle":
      return { key: "idle", label: s.idle, tone: "idle" };
    default:
      return { key: "unknown", label: s.unknown, tone: "idle" };
  }
}

export interface RouteInfo {
  tone: Tone;
  /** 悬停文字：起点 · 引擎。 */
  title: string;
}

export function routeInfo(route: UiSplitJobView["route"]): RouteInfo {
  const m = msg().layerEditorPanels.uiSplit.viewModel;
  const startLabel = route.start === "generated" ? m.routeStart.generated : m.routeStart.existing;
  return { tone: "ok", title: `${startLabel} · ${m.routeEngine.local}` };
}

// ─── 裁切 / 图片地址 ───

export interface Bbox {
  x: number;
  y: number;
  w: number;
  h: number;
}

/**
 * 按 bbox 在一个 boxPx 见方的容器里裁出原图（CSS background）：
 * 缩放按 bbox 长边铺满容器，不足的一边居中。image 为整图的像素宽高。
 */
export function cropBackgroundStyle(
  bbox: Bbox,
  image: { width: number; height: number },
  boxPx: number
): { backgroundSize: string; backgroundPosition: string; backgroundRepeat: string } {
  const side = Math.max(bbox.w, bbox.h, 1);
  const scale = boxPx / side;
  const offX = (boxPx - bbox.w * scale) / 2;
  const offY = (boxPx - bbox.h * scale) / 2;
  return {
    backgroundSize: `${image.width * scale}px ${image.height * scale}px`,
    backgroundPosition: `${offX - bbox.x * scale}px ${offY - bbox.y * scale}px`,
    backgroundRepeat: "no-repeat",
  };
}

/**
 * 大图对比弹窗的裁切框：在 bbox 四周按同比例各留 marginRatio 余量（默认 15%），并夹在整图边界内。
 * 参照裁片与移除后底图共用同一个裁切框，保证 1:1 像素对齐，便于看清边缘、投影与光晕。
 */
export function paddedCropRect(
  bbox: Bbox,
  image: { width: number; height: number },
  marginRatio = 0.15
): Bbox {
  const bw = Math.max(1, bbox.w);
  const bh = Math.max(1, bbox.h);
  const padX = Math.max(0, Math.round(bw * marginRatio));
  const padY = Math.max(0, Math.round(bh * marginRatio));
  if (image.width <= 0 || image.height <= 0) {
    return { x: bbox.x - padX, y: bbox.y - padY, w: bw + padX * 2, h: bh + padY * 2 };
  }
  const x1 = Math.max(0, Math.floor(bbox.x - padX));
  const y1 = Math.max(0, Math.floor(bbox.y - padY));
  const x2 = Math.min(image.width, Math.ceil(bbox.x + bw + padX));
  const y2 = Math.min(image.height, Math.ceil(bbox.y + bh + padY));
  return { x: x1, y: y1, w: Math.max(1, x2 - x1), h: Math.max(1, y2 - y1) };
}

/** 变体图片地址（/api/gen，缩略档位经 imageSrcUrl 的 w 参数；不走 projectId）。 */
export function variantImageUrl(variantId: string, width?: number): string {
  return imageSrcUrl(`/api/gen?id=${encodeURIComponent(variantId)}`, null, width);
}
