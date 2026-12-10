import type { SnapTargets } from "./layerPixels";

/**
 * 用户参考线（PS「参考线 Guides」同概念）：从标尺拖出的对齐辅助线。
 *
 * 与 `layerPixels.snapRectToGuides` 里的 "guides"（吸附命中指示线，纯临时反馈）不是一个东西——
 * 参考线是用户显式摆放、随草稿持久化（不进 LayerDoc，因为它们不是像素，导出合成不参与）的文档级辅助。
 */
export interface Guide {
  id: string;
  /** "h" = 水平线（从上标尺拖出，pos 是画布 y）；"v" = 垂直线（从左标尺拖出，pos 是画布 x）。 */
  axis: "h" | "v";
  /** 线在画布坐标系里的位置（画布像素，恒在 [0, 画布边长] 内——创建时夹取）。 */
  pos: number;
}

let guideSeq = 0;

export function newGuideId(): string {
  guideSeq += 1;
  return `G${Date.now().toString(36)}-${guideSeq}`;
}

/** 参考线 → 吸附目标（垂直线进 x 集、水平线进 y 集），与画布边/图层边同吃一张 snapRectToGuides 表。 */
export function guideTargetsOf(guides: readonly Guide[]): SnapTargets {
  const x: number[] = [];
  const y: number[] = [];
  for (const g of guides) {
    (g.axis === "v" ? x : y).push(g.pos);
  }
  return { x, y };
}

/** 把参考线位置夹进画布（创建时用；画布缩小时已有线不自动动，拖动时再夹）。 */
export function clampGuidePos(axis: "h" | "v", pos: number, canvas: { w: number; h: number }): number {
  const bound = axis === "v" ? canvas.w : canvas.h;
  return Math.min(bound, Math.max(0, pos));
}

/** 画布坐标 → 屏幕坐标的最小结构（与 useEditorLoop.EditorView 同形，避免反向依赖组件层）。 */
interface ViewLike {
  cx: number;
  cy: number;
  zoom: number;
}

/**
 * 指针（舞台屏幕坐标）命中的参考线：两条轴各自找最近线，跨轴再取更近者。
 * 容差 `hitPx` 是**屏幕像素**（PS 口径：抓参考线的手感不随缩放变）。
 * 画布退化（zoom<=0）返回 null。可见性由调用方把关（隐藏的参考线不可抓，PS 同口径）。
 */
export function guideHitScreen(
  guides: readonly Guide[],
  view: ViewLike,
  stage: { w: number; h: number },
  sx: number,
  sy: number,
  hitPx: number
): Guide | null {
  if (!(hitPx > 0) || view.zoom <= 0 || guides.length === 0) return null;
  let best: { guide: Guide; dist: number } | null = null;
  for (const g of guides) {
    const s = g.axis === "v" ? (g.pos - view.cx) * view.zoom + stage.w / 2 : (g.pos - view.cy) * view.zoom + stage.h / 2;
    const dist = Math.abs((g.axis === "v" ? sx : sy) - s);
    if (dist > hitPx) continue;
    if (!best || dist < best.dist) best = { guide: g, dist };
  }
  return best?.guide ?? null;
}

/**
 * 标尺主刻度步长：1-2-5 阶梯里取「步长 × 缩放 ≥ minScreenPx」的最小档。
 * 与 PS 标尺同款手感：放大刻度变密、缩小时自动跳大档，标签永远摆得下。
 */
export function rulerMajorStep(zoom: number, minScreenPx: number): number {
  if (!(zoom > 0) || !(minScreenPx > 0)) return 100;
  let unit = 1;
  for (;;) {
    for (const m of [1, 2, 5]) {
      const step = m * unit;
      if (step * zoom >= minScreenPx) return step;
    }
    unit *= 10;
  }
}

/* ===== 显隐偏好（localStorage 常驻，与网格/调色板同口径：工具状态跨文档跟随用户） ===== */

export interface GuideViewPrefs {
  rulerVisible: boolean;
  guidesVisible: boolean;
}

const GUIDE_VIEW_KEY = "sprite-pipeline.le-guide-view.v1";

export function loadGuideViewPrefs(): GuideViewPrefs {
  try {
    const raw = window.localStorage.getItem(GUIDE_VIEW_KEY);
    if (!raw) return { rulerVisible: true, guidesVisible: true };
    const v = JSON.parse(raw) as Partial<GuideViewPrefs> | null;
    return {
      // 标尺默认开：从标尺拖参考线是唯一的创建入口，藏起来就没人发现它了
      rulerVisible: v?.rulerVisible !== false,
      guidesVisible: v?.guidesVisible !== false,
    };
  } catch {
    return { rulerVisible: true, guidesVisible: true };
  }
}

export function saveGuideViewPrefs(p: GuideViewPrefs): void {
  try {
    window.localStorage.setItem(GUIDE_VIEW_KEY, JSON.stringify(p));
  } catch {
    /* 存不进就只留会话内 */
  }
}
