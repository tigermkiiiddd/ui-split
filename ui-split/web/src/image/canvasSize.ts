/**
 * 画布大小（PS「图像 > 画布大小」）的纯数学：改画布边长 + 按锚点平移内容。
 *
 * 口径（与 PS 一致，也与 `layerDoc.ts` 的"画布 = 输出范围、图层 = 内容"分离相容）：
 * - **不重采样**：图层像素与位置都不变，只整体平移（平移量 = 边长差 × 锚点系数，整数像素）。
 * - 扩大 = 新增透明区（画布底色照常铺）；缩小 = 超出部分被裁掉。裁掉的像素不删，
 *   图层仍在文档里、只是落在画布外——与 doc 模型"图层允许出界、导出时裁"同一口径，无需钳制。
 * - 锚点 = 旧内容在新画布里"钉"在哪：左上 = 不动左上角；居中 = 左右/上下各分一半。
 * - 曲线层没有像素、作用范围恒为整幅画布，所以直接重置为新画布整幅（不参与平移）。
 * - 参考线是画布坐标，随内容平移；移出新画布的参考线丢弃（同"拖出画布删除"口径）。
 */

import type { EditorCanvas, LayerDoc } from "./layerDoc";
import { MAX_CANVAS_SIDE } from "./layerDoc";
import type { Guide } from "./guides";

/** 锚点的一个轴：起点 / 居中 / 终点。 */
export type AnchorPos = "start" | "center" | "end";

/** 9 宫格锚点 = 横纵两轴各取一个位置。 */
export interface CanvasAnchor {
  x: AnchorPos;
  y: AnchorPos;
}

/** 默认居中（PS 同款）。 */
export const DEFAULT_CANVAS_ANCHOR: CanvasAnchor = { x: "center", y: "center" };

/** 9 宫格的排布（行优先，上→下、左→右），界面按它渲染。 */
export const CANVAS_ANCHOR_GRID: CanvasAnchor[] = (["start", "center", "end"] as const).flatMap((y) =>
  (["start", "center", "end"] as const).map((x) => ({ x, y }))
);

/** 轴上的系数：起点 0、居中 0.5、终点 1（边长差乘它 = 内容平移量）。 */
export function anchorFactor(pos: AnchorPos): number {
  if (pos === "start") return 0;
  if (pos === "end") return 1;
  return 0.5;
}

/**
 * 单轴平移量（整数像素）。居中时奇数差取 floor——向负方向取整，结果确定、不依赖舍入方向约定。
 * 例：旧 10 → 新 7（缩 3）居中 = floor(-1.5) = -2，即左侧裁 2、右侧裁 1。
 */
export function anchorOffset(oldSide: number, newSide: number, pos: AnchorPos): number {
  const v = Math.floor((newSide - oldSide) * anchorFactor(pos));
  return v === 0 ? 0 : v; // 归一 -0（0 × 负数），免得写进图层坐标后比较/序列化怪异
}

/** 新旧画布边长 + 锚点 → 图层整体平移量 {dx, dy}（画布坐标，加到每层的 x/y 上）。 */
export function canvasResizeOffset(
  oldCanvas: { w: number; h: number },
  newW: number,
  newH: number,
  anchor: CanvasAnchor
): { dx: number; dy: number } {
  return {
    dx: anchorOffset(oldCanvas.w, newW, anchor.x),
    dy: anchorOffset(oldCanvas.h, newH, anchor.y),
  };
}

/** 画布边长夹取到 [1, MAX_CANVAS_SIDE] 的整数（界面上的下限 minCanvasSidePx 由对话框另管）。 */
export function clampCanvasSide(v: number): number {
  const n = Math.round(Number.isFinite(v) ? v : 1);
  return Math.min(MAX_CANVAS_SIDE, Math.max(1, n));
}

/**
 * 改画布尺寸并按锚点平移全部图层（返回新文档，原文档不动）。
 * 像素缓冲、蒙版缓冲不在文档里、也不需要动（不重采样，缓冲尺寸不变）。
 */
export function resizeCanvasDoc(doc: LayerDoc, newW: number, newH: number, anchor: CanvasAnchor): LayerDoc {
  const w = clampCanvasSide(newW);
  const h = clampCanvasSide(newH);
  const { dx, dy } = canvasResizeOffset(doc.canvas, w, h, anchor);
  const layers = doc.layers.map((l) =>
    (l.kind ?? "pixel") === "curve"
      ? { ...l, x: 0, y: 0, w, h }
      : { ...l, x: l.x + dx, y: l.y + dy }
  );
  const canvas: EditorCanvas = { ...doc.canvas, w, h };
  return { ...doc, canvas, layers };
}

/**
 * 参考线随画布平移：水平线按 dy、垂直线按 dx 平移；移到新画布之外的丢弃。
 * 注意：参考线不进撤销栈（它不在 LayerDoc 里），撤销画布大小时参考线不会自动还原。
 */
export function shiftGuides(guides: readonly Guide[], dx: number, dy: number, newW: number, newH: number): Guide[] {
  const out: Guide[] = [];
  for (const g of guides) {
    const pos = g.axis === "h" ? g.pos + dy : g.pos + dx;
    const bound = g.axis === "h" ? newH : newW;
    if (pos < 0 || pos > bound) continue;
    out.push({ ...g, pos });
  }
  return out;
}
