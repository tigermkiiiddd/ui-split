/**
 * 图层的**不透明外接框**（alpha > 0 的像素包围盒）——自由变换（缩放）手柄的几何真相。
 *
 * 为什么不用整张位图的矩形：位图常带大片全透明留白（抠图、裁切后的补边），手柄若贴位图边，
 * 视觉上离内容很远。PS 自由变换框贴的是图层**实际非透明像素**，这里照此口径。
 *
 * 三件事各自的单源：
 * - `opaqueBoundsOfImageData`：纯函数扫描（可单测）。
 * - `opaqueBoundsOf`：按位图 canvas + 像素版本缓存（缓冲是原地改的，版本由编辑器的
 *   pixelVersion 提供；版本没变就不重扫，拖手柄时每帧不付整图扫描的代价）。
 * - `layerFrame` / `fullRectFromOpaque`：不透明框 ⇄ 图层矩形 的双向换算（手柄拖动后
 *   用它把"外接框的新矩形"反推回图层的 x/y/w/h，锚点 = 对侧手柄对应的不透明框边）。
 *
 * 全透明位图没有不透明像素：回退为整层矩形（框 = 层框，行为与旧版一致）。
 */

import type { Rect } from "./layerPixels";

/** 扫 RGBA 字节，求 alpha > 0 的最小外接矩形（像素坐标，右下开区间换成 w/h）。全透明 = null。 */
export function opaqueBoundsOfImageData(
  data: ArrayLike<number>,
  width: number,
  height: number
): Rect | null {
  const w = Math.max(0, Math.floor(width));
  const h = Math.max(0, Math.floor(height));
  if (w === 0 || h === 0) return null;
  let minX = w;
  let minY = h;
  let maxX = -1;
  let maxY = -1;
  for (let y = 0; y < h; y += 1) {
    const row = y * w * 4;
    // 整图逐像素扫一遍 O(w*h)；缓冲按版本缓存，拖动手柄时不会反复扫。
    for (let x = 0; x < w; x += 1) {
      if (data[row + x * 4 + 3] === 0) continue;
      if (x < minX) minX = x;
      if (x > maxX) maxX = x;
      if (y < minY) minY = y;
      maxY = y;
    }
  }
  if (maxX < 0) return null;
  return { x: minX, y: minY, w: maxX - minX + 1, h: maxY - minY + 1 };
}

/** 版本缓存：位图 canvas → (版本号, 外接框)。画布被回收后 WeakMap 自动释放，不泄漏。 */
const boundsCache = new WeakMap<HTMLCanvasElement, { version: number; box: Rect | null }>();

/**
 * 位图的不透明外接框（缓冲像素坐标），按 `version` 缓存。
 * `version` 取编辑器的像素版本计数：同一版本内重复调用只读缓存，版本变了才重扫。
 */
export function opaqueBoundsOf(buf: HTMLCanvasElement, version: number): Rect | null {
  const hit = boundsCache.get(buf);
  if (hit && hit.version === version) return hit.box;
  let box: Rect | null = null;
  const ctx = buf.getContext("2d", { willReadFrequently: true });
  if (ctx && buf.width > 0 && buf.height > 0) {
    const img = ctx.getImageData(0, 0, buf.width, buf.height);
    box = opaqueBoundsOfImageData(img.data, buf.width, buf.height);
  }
  boundsCache.set(buf, { version, box });
  return box;
}

/**
 * 一层的"手柄框"几何：
 * - `buf`：缓冲尺寸（像素）；无缓冲（未载入）时按层框估值，映射退化为恒等。
 * - `opaque`：不透明框（缓冲像素坐标）；全透明/无缓冲 = 整张缓冲。
 * - `canvas`：不透明框在**画布坐标**里的矩形（手柄画在它上面、命中也用它）。
 */
export interface LayerFrame {
  buf: { w: number; h: number };
  opaque: Rect;
  canvas: Rect;
}

/** 纯函数：给定层框、缓冲尺寸与不透明框（缓冲像素坐标），算出手柄几何。`opaque` 缺省 = 整张缓冲。 */
export function frameOf(
  layer: { x: number; y: number; w: number; h: number },
  bufSize: { w: number; h: number },
  opaque?: Rect | null
): LayerFrame {
  const bw = Math.max(1, bufSize.w);
  const bh = Math.max(1, bufSize.h);
  const box: Rect = opaque ?? { x: 0, y: 0, w: bw, h: bh };
  // 缓冲像素 → 画布坐标的系数 = 层框 / 缓冲尺寸（与导出合成、两级坐标换算同一口径）
  const sx = layer.w / bw;
  const sy = layer.h / bh;
  return {
    buf: { w: bw, h: bh },
    opaque: box,
    canvas: {
      x: layer.x + box.x * sx,
      y: layer.y + box.y * sy,
      w: box.w * sx,
      h: box.h * sy,
    },
  };
}

/**
 * 一层的手柄几何（编辑器用）：未载入的缓冲按层框估值（映射恒等），
 * 已载入的按版本缓存求不透明框；全透明 = 整层矩形。
 */
export function layerFrame(
  layer: { x: number; y: number; w: number; h: number },
  buf: HTMLCanvasElement | undefined,
  version: number
): LayerFrame {
  if (!buf) return frameOf(layer, { w: Math.max(1, layer.w), h: Math.max(1, layer.h) }, null);
  return frameOf(layer, { w: buf.width, h: buf.height }, opaqueBoundsOf(buf, version));
}

/**
 * 反推：把"不透明框的新画布矩形" N 换算回整层的 x/y/w/h（未取整）。
 *
 * 推导：设不透明框在缓冲里是 (ox, oy, ow, oh)，新画布矩形是 N，则每个缓冲像素在画布上
 * 占 s = N.w / ow（横向）、N.h / oh（纵向）。于是整张缓冲的画布宽 = bw * s，
 * 左上角 = N.x - ox * s。与旧层位置无关——锚点（对侧手柄）已经由 N 决定。
 */
export function fullRectFromOpaque(
  opaqueCanvas: Rect,
  frame: Pick<LayerFrame, "buf" | "opaque">
): Rect {
  const { x: nx, y: ny, w: nw, h: nh } = opaqueCanvas;
  const { buf, opaque } = frame;
  const sx = nw / Math.max(1e-9, opaque.w);
  const sy = nh / Math.max(1e-9, opaque.h);
  return {
    x: nx - opaque.x * sx,
    y: ny - opaque.y * sy,
    w: buf.w * sx,
    h: buf.h * sy,
  };
}
