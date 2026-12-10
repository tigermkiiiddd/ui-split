import { resizeRectByHandle, type CropHandle, type CropRect } from "../../../image/crop";

/** 元素框的原图像素尺寸（位置与大小都夹在其中）。 */
export interface BoundsSize {
  w: number;
  h: number;
}

/** 平移：大小不变，位置夹在原图内（框比原图大时贴左上）。 */
export function moveBoxRect(base: CropRect, dx: number, dy: number, bounds: BoundsSize): CropRect {
  const x = Math.max(0, Math.min(Math.round(base.x + dx), bounds.w - base.w));
  const y = Math.max(0, Math.min(Math.round(base.y + dy), bounds.h - base.h));
  return { x, y, w: base.w, h: base.h };
}

/**
 * 缩放：拖动的那几条边动，对边锚定（与裁剪框手柄同一套几何）；结果夹在原图内、且不小于 minSize。
 * 左/上边被拖出图外 → 贴 0；右/下边拖出图外 → 贴原图边。
 */
export function resizeBoxRect(
  base: CropRect,
  handle: Exclude<CropHandle, "move">,
  dx: number,
  dy: number,
  bounds: BoundsSize,
  minSize: number
): CropRect {
  const r = resizeRectByHandle(base, handle, dx, dy, null, minSize);
  const x0 = Math.min(Math.max(0, Math.round(r.x)), bounds.w - minSize);
  const y0 = Math.min(Math.max(0, Math.round(r.y)), bounds.h - minSize);
  const x1 = Math.min(bounds.w, Math.max(x0 + minSize, Math.round(r.x + r.w)));
  const y1 = Math.min(bounds.h, Math.max(y0 + minSize, Math.round(r.y + r.h)));
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}

export function sameBoxRect(a: CropRect, b: CropRect): boolean {
  return a.x === b.x && a.y === b.y && a.w === b.w && a.h === b.h;
}
