/**
 * 尺寸相关的纯数学：像素 / 百分比换算、约束比例、画布与图层矩形的等比缩放、
 * 以及「图像大小」的像素烘焙。
 *
 * 两类操作的边界（PS 同口径）：
 * - **画布大小**（canvasSize.ts）：只改画布、按锚点平移图层，不碰像素。
 * - **图像大小**（本文件）：画布与全部内容一起等比缩放。每个像素层的缓冲（以及蒙版）
 *   按所选重采样模式真正重画到新尺寸——结果是真实像素，不是只拉伸矩形。
 *
 * 取整口径：边的两端各自四舍五入，宽高由两端差得出，相邻层之间不会因为取整漂开。
 * 画布本身的新尺寸就是用户给定的整数，不再二次取整。
 */

import type { EditorLayer, LayerDoc } from "./layerDoc";
import type { Guide } from "./guides";
import { msg } from "../i18n/messages";
import { fmt } from "../i18n/format";
import { createBuffer } from "./layerPixels";
import { drawResampled, modeForDraw, type ResampleMode } from "./resample";

export type SizeUnit = "px" | "percent";

/** 百分比 → 像素：current × pct / 100，四舍五入，至少 1。界面下限/上限由调用方另行校验。 */
export function percentToPx(current: number, pct: number): number {
  return Math.max(1, Math.round((current * pct) / 100));
}

/** 像素 → 百分比，保留一位小数（PS 显示精度）。 */
export function pxToPercent(current: number, px: number): number {
  if (current <= 0) return 0;
  return Math.round((px / current) * 1000) / 10;
}

/**
 * 约束比例：改了一边，另一边按原宽高比算出，四舍五入到整数（至少 1）。
 * which = 被改的是哪一边；value 是它的新像素值。
 */
export function lockedOtherPx(which: "w" | "h", value: number, cur: { w: number; h: number }): number {
  if (which === "w") return Math.max(1, Math.round((value * cur.h) / Math.max(1, cur.w)));
  return Math.max(1, Math.round((value * cur.w) / Math.max(1, cur.h)));
}

/**
 * 单字段草稿文本 → 像素值；不合法返回 null。
 * - px 模式：必须是整数，且落在 [min, max]。
 * - percent 模式：必须是正数，换算成像素后落在 [min, max]。
 * 草稿是字符串，只在这里（确定时）解析，逐键夹取会把 "1024" 打成 "16"（旧顶栏输入框的 bug）。
 */
export function draftToPx(
  text: string,
  unit: SizeUnit,
  current: number,
  min: number,
  max: number
): number | null {
  const t = text.trim();
  if (t === "") return null;
  const n = Number(t);
  if (!Number.isFinite(n)) return null;
  let px: number;
  if (unit === "px") {
    if (!Number.isInteger(n)) return null;
    px = n;
  } else {
    if (n <= 0) return null;
    px = percentToPx(current, n);
  }
  return px >= min && px <= max ? px : null;
}

/** 像素值 → 草稿文本（切换单位、约束比例回填时用）。 */
export function pxToDraft(px: number, unit: SizeUnit, current: number): string {
  return unit === "px" ? String(px) : String(pxToPercent(current, px));
}

/** 一条轴向区间（起点 + 长度）按比例缩放：两端各自取整，长度 = 两端差（至少 1）。 */
export function scaleEdges(start: number, length: number, s: number): { start: number; length: number } {
  const a = Math.round(start * s);
  const b = Math.round((start + length) * s);
  return { start: a, length: Math.max(1, b - a) };
}

/** 图层矩形按 sx / sy 等比缩放（位置与尺寸都按两端取整）。 */
export function scaleLayerRect(
  rect: { x: number; y: number; w: number; h: number },
  sx: number,
  sy: number
): { x: number; y: number; w: number; h: number } {
  const ex = scaleEdges(rect.x, rect.w, sx);
  const ey = scaleEdges(rect.y, rect.h, sy);
  return { x: ex.start, y: ey.start, w: ex.length, h: ey.length };
}

/**
 * 整份文档等比缩放到新画布尺寸（纯数据，不碰像素）。
 * - 画布 = 新尺寸；所有像素层矩形按比例缩放，srcW/srcH 同步为新矩形尺寸（烘焙后缓冲即此尺寸）。
 * - 曲线层作用于整幅画布 → 重置为新画布整幅。
 */
export function scaleDocToSize(doc: LayerDoc, newW: number, newH: number): LayerDoc {
  const w = Math.max(1, Math.round(newW));
  const h = Math.max(1, Math.round(newH));
  const sx = w / Math.max(1, doc.canvas.w);
  const sy = h / Math.max(1, doc.canvas.h);
  const layers: EditorLayer[] = doc.layers.map((l) => {
    if ((l.kind ?? "pixel") === "curve") return { ...l, x: 0, y: 0, w, h };
    const r = scaleLayerRect(l, sx, sy);
    return { ...l, x: r.x, y: r.y, w: r.w, h: r.h, srcW: r.w, srcH: r.h };
  });
  return { ...doc, canvas: { ...doc.canvas, w, h }, layers };
}

/** 参考线随画布等比缩放（位置按轴向比例取整，移出新画布的丢弃）。 */
export function scaleGuides(
  guides: readonly Guide[],
  oldW: number,
  oldH: number,
  newW: number,
  newH: number
): Guide[] {
  const sx = newW / Math.max(1, oldW);
  const sy = newH / Math.max(1, oldH);
  const out: Guide[] = [];
  for (const g of guides) {
    const pos = Math.round(g.pos * (g.axis === "h" ? sy : sx));
    const bound = g.axis === "h" ? newH : newW;
    if (pos < 0 || pos > bound) continue;
    out.push({ ...g, pos });
  }
  return out;
}

/** 把一块缓冲按模式重画到 w×h（新缓冲，原缓冲不动——撤销快照要靠它）。 */
export function bakeBuffer(src: HTMLCanvasElement, w: number, h: number, mode: ResampleMode): HTMLCanvasElement {
  const out = createBuffer(w, h);
  const ctx = out.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  drawResampled(
    ctx,
    src,
    0,
    0,
    src.width,
    src.height,
    0,
    0,
    out.width,
    out.height,
    modeForDraw(mode, src.width, src.height, out.width, out.height)
  );
  return out;
}

export type ImageBakeResult =
  | { ok: true; doc: LayerDoc; buffers: Map<string, HTMLCanvasElement>; masks: Map<string, HTMLCanvasElement> }
  | { ok: false; error: string };

/**
 * 图像大小的完整落地：文档等比缩放 + 每个像素层的位图与蒙版按模式烘焙到新矩形尺寸。
 * 任一像素层还没载入 → 拒绝（不能丢层，也不能只缩矩形留下旧像素）。
 * 返回的缓冲都是新对象；调用方的旧缓冲保持不动，撤销快照引用它们。
 */
export function bakeImageDoc(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks: ReadonlyMap<string, HTMLCanvasElement>,
  newW: number,
  newH: number,
  mode: ResampleMode
): ImageBakeResult {
  for (const l of doc.layers) {
    if ((l.kind ?? "pixel") === "curve") continue;
    if (!buffers.has(l.id)) return { ok: false, error: fmt(msg().misc.image.resizeLayerLoading, { name: l.name }) };
  }
  const next = scaleDocToSize(doc, newW, newH);
  const nextBuffers = new Map<string, HTMLCanvasElement>();
  const nextMasks = new Map<string, HTMLCanvasElement>();
  const layers = next.layers.map((l) => {
    if ((l.kind ?? "pixel") === "curve") return l;
    const src = buffers.get(l.id);
    if (!src) return l;
    nextBuffers.set(l.id, bakeBuffer(src, l.w, l.h, mode));
    const mask = l.hasMask ? masks.get(l.id) : undefined;
    if (mask) nextMasks.set(l.id, bakeBuffer(mask, l.w, l.h, mode));
    return { ...l, edited: true };
  });
  return { ok: true, doc: { ...next, layers }, buffers: nextBuffers, masks: nextMasks };
}
