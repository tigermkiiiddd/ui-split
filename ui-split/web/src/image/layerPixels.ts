/**
 * 图层像素操作：**两级坐标**的唯一换算处 + 区域级像素读写。
 *
 * 建这个模块的原因（也是它存在的全部意义）：像素编辑有两个坐标系，混用不会报错，
 * 只会静默改错地方或改不动——
 * - **画布坐标**：选区、浮动块、图层框都活在这里（用户看到的、拖鼠标的那个空间）；
 * - **图层缓冲坐标**：某一层自己的像素阵列（编辑真正发生的地方）。
 *
 * 两者的关系：缓冲像素经 `layer.x/y/w/h` 拉伸铺进画布。图层若被缩放过（w ≠ 缓冲宽），
 * 换算就必须按比例走——这正是纯几何、必须单测的部分。
 *
 * 约定：本模块所有矩形都是整数像素；调用方给缓冲用的矩形**必须已夹进缓冲边界**
 * （`canvasRectToBufferRect` 负责产出合法值，越界即返回 null）。
 */

import { drawResampled, modeForDraw, type ResampleMode } from "./resample";
import { msg } from "../i18n/messages";

export interface Rect {
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface Size {
  w: number;
  h: number;
}

/** 图层在画布上的矩形（= 它的变换）。 */
export interface LayerBox {
  x: number;
  y: number;
  w: number;
  h: number;
}

// ---------------------------------------------------------------- 矩形几何（纯函数）

/** 拖拽两点 → 整数矩形（任意方向都可，负宽高在这里就规整掉）。 */
export function normalizeDragRect(x0: number, y0: number, x1: number, y1: number): Rect {
  return {
    x: Math.round(Math.min(x0, x1)),
    y: Math.round(Math.min(y0, y1)),
    w: Math.round(Math.abs(x1 - x0)),
    h: Math.round(Math.abs(y1 - y0)),
  };
}

export function rectEmpty(r: Rect): boolean {
  return r.w <= 0 || r.h <= 0;
}

export function rectArea(r: Rect): number {
  return rectEmpty(r) ? 0 : r.w * r.h;
}

export function rectEquals(a: Rect, b: Rect): boolean {
  return a.x === b.x && a.y === b.y && a.w === b.w && a.h === b.h;
}

/** 点是否落在矩形内（含边界）。 */
export function rectContains(r: Rect, x: number, y: number): boolean {
  return x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h;
}

export function unionRect(a: Rect, b: Rect): Rect {
  const x0 = Math.min(a.x, b.x);
  const y0 = Math.min(a.y, b.y);
  const x1 = Math.max(a.x + a.w, b.x + b.w);
  const y1 = Math.max(a.y + a.h, b.y + b.h);
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}

/** 交集；无交集返回 null（调用方据此判断"这块不在该层上"）。 */
export function intersectRect(a: Rect, b: Rect): Rect | null {
  const x0 = Math.max(a.x, b.x);
  const y0 = Math.max(a.y, b.y);
  const x1 = Math.min(a.x + a.w, b.x + b.w);
  const y1 = Math.min(a.y + a.h, b.y + b.h);
  if (x1 <= x0 || y1 <= y0) return null;
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}

/** 夹进 [0,size] 框内；夹完为空返回 null。 */
export function clampRect(r: Rect, size: Size): Rect | null {
  const x0 = Math.max(0, Math.min(size.w, Math.round(r.x)));
  const y0 = Math.max(0, Math.min(size.h, Math.round(r.y)));
  const x1 = Math.max(0, Math.min(size.w, Math.round(r.x + r.w)));
  const y1 = Math.max(0, Math.min(size.h, Math.round(r.y + r.h)));
  if (x1 <= x0 || y1 <= y0) return null;
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}

// ---------------------------------------------------------------- 画布 ↔ 图层缓冲

/** 图层在画布上的矩形（= 文档里的 x/y/w/h）。 */
export function boxOf(layer: LayerBox): LayerBox {
  return { x: layer.x, y: layer.y, w: layer.w, h: layer.h };
}

export function boxContains(box: LayerBox, x: number, y: number): boolean {
  return rectContains(box, x, y);
}

/**
 * 外部内容（粘贴 / 取图）落进画布的位置：**原像素 1:1 居中**，绝不缩放。
 *
 * 三条口径，都是踩过坑才定下来的：
 *
 * 1. **原像素，不缩放**。粘贴要把像素原样放进来——缩一次就重采样一次，丢的是真像素。
 *    曾经写成"装不下就等比缩小到画布内"，那与"图层允许出画布"直接矛盾（下面第 2 条），
 *    而且用户看到的正是"粘贴进来怎么变小了"。想改大小是**显式操作**（缩放工具拖手柄）。
 * 2. **可以超出画布**。内容比画布大就让它超出、居中摆着——图层本来就允许出画布
 *    （出界部分导出时自然被裁），用户可以把图层拖到想看的位置。
 *    这也是"绝不裁剪目标矩形"的同一口径：裁一刀会改比例（`clampRect` 只切单边）。
 * 3. **与选区无关**。粘贴就是"把像素贴进画布"，不是"填满某个框"。
 */
export function pastePlacement(content: Size, canvas: Size): Rect {
  const w = Math.max(1, Math.round(content.w));
  const h = Math.max(1, Math.round(content.h));
  return { x: Math.round((canvas.w - w) / 2), y: Math.round((canvas.h - h) / 2), w, h };
}

/** 矩形四个量全部取整（层框/浮动块框是整数画布像素；手势里的指针位移是浮点，落进文档前必须过这一道）。 */
export function roundRectInts(r: Rect): Rect {
  return { x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.w), h: Math.round(r.h) };
}

// ---------------------------------------------------------------- 吸附到画布

/** 可参与吸附的矩形特征边（起始边 / 中线 / 结束边）。 */
export type SnapEdge = "start" | "center" | "end";

export interface SnapResult {
  rect: Rect;
  /** 命中的竖直参考线（画布坐标 x，供画参考线用） */
  guidesX: number[];
  /** 命中的水平参考线（画布坐标 y） */
  guidesY: number[];
}

const ALL_EDGES: readonly SnapEdge[] = ["start", "center", "end"];

/** 吸附目标：竖直参考线的 x 集合 + 水平参考线的 y 集合（画布坐标）。 */
export interface SnapTargets {
  x: number[];
  y: number[];
}

/** 画布参考线：左/右/上/下四条边 + 横纵中线（画布退化时为空，不产出参考线）。 */
export function canvasSnapTargets(canvas: Size): SnapTargets {
  if (canvas.w <= 0 || canvas.h <= 0) return { x: [], y: [] };
  return { x: [0, canvas.w / 2, canvas.w], y: [0, canvas.h / 2, canvas.h] };
}

/**
 * 其它图层的参考线：每个**可见**图层的 起始边 / 中线 / 结束边（横纵各三条）。
 * `excludeId` 是正在被拖的层——自己不能吸自己。
 * `boxFor` 给出该层**参与吸附的框**（默认整个层框；编辑器传"不透明内容框"——空像素不算边）。
 */
export function layerSnapTargets<L extends LayerBox & { id: string; visible: boolean }>(
  layers: readonly L[],
  excludeId: string | null,
  boxFor: (layer: L) => Rect = (l) => l
): SnapTargets {
  const x: number[] = [];
  const y: number[] = [];
  for (const l of layers) {
    if (l.id === excludeId || !l.visible) continue;
    const b = boxFor(l);
    x.push(b.x, b.x + b.w / 2, b.x + b.w);
    y.push(b.y, b.y + b.h / 2, b.y + b.h);
  }
  return { x, y };
}

/**
 * 像素阵列里**有内容（alpha > 0）的最小外接矩形**（缓冲坐标）；整块全透明 → null。
 * 吸附要对齐的是"看得见的边"，而不是带着大片透明留白的图层框。
 */
export function opaqueBounds(img: { width: number; height: number; data: ArrayLike<number> }): Rect | null {
  const { width: w, height: h, data } = img;
  let minX = w;
  let minY = h;
  let maxX = -1;
  let maxY = -1;
  for (let y = 0; y < h; y += 1) {
    const row = y * w * 4;
    for (let x = 0; x < w; x += 1) {
      if (data[row + x * 4 + 3] > 0) {
        if (x < minX) minX = x;
        if (x > maxX) maxX = x;
        if (y < minY) minY = y;
        maxY = y;
      }
    }
  }
  return maxX < 0 ? null : { x: minX, y: minY, w: maxX - minX + 1, h: maxY - minY + 1 };
}

/** 缓冲内的内容框 → 画布坐标（图层被缩放过时按 `层框 ÷ 缓冲` 比例换算）。 */
export function contentBoxOnCanvas(box: LayerBox, buf: Size, content: Rect): Rect {
  const sx = buf.w > 0 ? box.w / buf.w : 1;
  const sy = buf.h > 0 ? box.h / buf.h : 1;
  return { x: box.x + content.x * sx, y: box.y + content.y * sy, w: content.w * sx, h: content.h * sy };
}

/** 合并两组吸附目标。 */
export function mergeSnapTargets(a: SnapTargets, b: SnapTargets): SnapTargets {
  return { x: [...a.x, ...b.x], y: [...a.y, ...b.y] };
}

/**
 * 把矩形吸附到**参考线**（画布边缘/中线，移动时还有其它图层的边与中线，由调用方组装 `targets`）。
 *
 * 为什么单独成函数并且要测：吸附是"差一点点就贴上去"的交互，算错的后果是
 * 用户明明看到贴齐了、实际差 1-2px（导出后才发现内容在图外面），或者吸附太黏导致挪不动。
 *
 * 口径：
 * - **三档特征**：起始边 / 中线 / 结束边各去找最近的参考线，取**距离最近**的那个生效
 *   （不是先到先得——先到先得会让"中线刚好也在附近"时贴错边）。
 * - **横纵各自独立**：两轴分别判定，`xEdges`/`yEdges` 可分别限定（缩放时纵向边集与横向不同）。
 * - **容差按屏幕算**（调用方用 `snapScreenPx / zoom` 换算），放大后手感不变。
 * - **只挪不缩**：吸附改的是位置，绝不改尺寸。
 */
export function snapRectToGuides(
  rect: Rect,
  targets: SnapTargets,
  tol: number,
  edges?: { x?: readonly SnapEdge[]; y?: readonly SnapEdge[] }
): SnapResult {
  if (!(tol > 0)) {
    return { rect, guidesX: [], guidesY: [] };
  }
  const xEdges = edges?.x ?? ALL_EDGES;
  const yEdges = edges?.y ?? ALL_EDGES;

  const axis = (
    start: number,
    size: number,
    targets: number[],
    allow: readonly SnapEdge[]
  ): { delta: number; guide: number } | null => {
    const valueOf = (e: SnapEdge) => (e === "start" ? start : e === "center" ? start + size / 2 : start + size);
    let best: { delta: number; guide: number; dist: number } | null = null;
    for (const e of allow) {
      const v = valueOf(e);
      for (const t of targets) {
        const dist = Math.abs(t - v);
        if (dist > tol) continue;
        if (!best || dist < best.dist) best = { delta: t - v, guide: t, dist };
      }
    }
    return best ? { delta: best.delta, guide: best.guide } : null;
  };

  const ax = axis(rect.x, rect.w, targets.x, xEdges);
  const ay = axis(rect.y, rect.h, targets.y, yEdges);
  if (!ax && !ay) return { rect, guidesX: [], guidesY: [] };

  return {
    rect: {
      x: Math.round(rect.x + (ax?.delta ?? 0)),
      y: Math.round(rect.y + (ay?.delta ?? 0)),
      w: rect.w,
      h: rect.h,
    },
    guidesX: ax ? [ax.guide] : [],
    guidesY: ay ? [ay.guide] : [],
  };
}

/**
 * 把**一个点**吸附到参考线（拉选区起点/形状端点这类没有"矩形边"可言的手势用）。
 * 横纵独立判定：某轴没命中就原样带回（`hitX`/`hitY` 让调用方决定是否拿网格兜底——
 * 与矩形吸附"参考线优先于网格"同一优先级口径）。
 */
export function snapPointToTargets(
  p: { x: number; y: number },
  targets: SnapTargets,
  tol: number
): { x: number; y: number; hitX: boolean; hitY: boolean } {
  if (!(tol > 0)) return { x: p.x, y: p.y, hitX: false, hitY: false };
  const near = (v: number, list: number[]): { v: number; hit: boolean } | null => {
    let best: { v: number; dist: number } | null = null;
    for (const t of list) {
      const dist = Math.abs(t - v);
      if (dist > tol) continue;
      if (!best || dist < best.dist) best = { v: t, dist };
    }
    return best ? { v: best.v, hit: true } : null;
  };
  const nx = near(p.x, targets.x);
  const ny = near(p.y, targets.y);
  return { x: nx ? nx.v : p.x, y: ny ? ny.v : p.y, hitX: !!nx, hitY: !!ny };
}

/**
 * 缩放手柄拖动时的吸附：只吸**被拖的那条边**。
 *
 * 与移动的差别就在边集：缩放时若让中线也参与，拖角手柄会被中线抢走、手感变成"甩不掉"；
 * 只吸被拖的边才符合"我在拉这条边、它对齐了"的直觉。
 */
export function snapEdgesForHandle(
  handle: "nw" | "n" | "ne" | "e" | "se" | "s" | "sw" | "w" | "move"
): { x: readonly SnapEdge[]; y: readonly SnapEdge[] } {
  if (handle === "move") return { x: ALL_EDGES, y: ALL_EDGES };
  const x: SnapEdge[] = [];
  const y: SnapEdge[] = [];
  if (handle.includes("w")) x.push("start");
  if (handle.includes("e")) x.push("end");
  if (handle.includes("n")) y.push("start");
  if (handle.includes("s")) y.push("end");
  return { x, y };
}

/**
 * 画布矩形 → 该层缓冲矩形。
 *
 * 两条容易错的点：
 * 1. **按比例换算**：图层被缩放过时 `缓冲像素数 ÷ 画布上的尺寸` 才是系数；
 * 2. **向外取整**：左/上向下取整、右/下向上取整，保证编辑覆盖整个被选中的视觉区域
 *    （向内取整会留下 1px 没被改到的边）。
 * 夹进缓冲后为空 → null（选区完全不在这一层上）。
 */
export function canvasRectToBufferRect(box: LayerBox, buf: Size, rect: Rect): Rect | null {
  if (buf.w <= 0 || buf.h <= 0 || box.w <= 0 || box.h <= 0) return null;
  const sx = buf.w / box.w;
  const sy = buf.h / box.h;
  const x0 = Math.floor((rect.x - box.x) * sx);
  const y0 = Math.floor((rect.y - box.y) * sy);
  const x1 = Math.ceil((rect.x + rect.w - box.x) * sx);
  const y1 = Math.ceil((rect.y + rect.h - box.y) * sy);
  return clampRect({ x: x0, y: y0, w: x1 - x0, h: y1 - y0 }, buf);
}

/** 缓冲矩形 → 画布矩形（canvasRectToBufferRect 的逆；用于浮动块落点回写选区）。 */
export function bufferRectToCanvasRect(box: LayerBox, buf: Size, rect: Rect): Rect {
  if (buf.w <= 0 || buf.h <= 0) return { x: box.x, y: box.y, w: 0, h: 0 };
  const sx = box.w / buf.w;
  const sy = box.h / buf.h;
  return {
    x: Math.round(box.x + rect.x * sx),
    y: Math.round(box.y + rect.y * sy),
    w: Math.round(rect.w * sx),
    h: Math.round(rect.h * sy),
  };
}

// ---------------------------------------------------------------- 缓冲像素读写（需 canvas）

/** 建一块透明缓冲。 */
export function createBuffer(w: number, h: number): HTMLCanvasElement {
  const canvas = document.createElement("canvas");
  canvas.width = Math.max(1, Math.round(w));
  canvas.height = Math.max(1, Math.round(h));
  return canvas;
}

function ctx2d(canvas: HTMLCanvasElement, readFrequently = false): CanvasRenderingContext2D {
  const ctx = canvas.getContext("2d", readFrequently ? { willReadFrequently: true } : undefined);
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  return ctx;
}

/** 读一块像素（撤销快照用）。 */
export function readRegion(canvas: HTMLCanvasElement, rect: Rect): ImageData {
  return ctx2d(canvas, true).getImageData(rect.x, rect.y, rect.w, rect.h);
}

/** 写回一块像素（撤销/重做）。 */
export function writeRegion(canvas: HTMLCanvasElement, rect: Rect, data: ImageData): void {
  ctx2d(canvas).putImageData(data, rect.x, rect.y);
}

/** 抠出一块像素成独立缓冲（复制/提起用；调用方保证 rect 合法）。 */
export function copyRegion(src: HTMLCanvasElement, rect: Rect): HTMLCanvasElement {
  const out = createBuffer(rect.w, rect.h);
  ctx2d(out).drawImage(src, rect.x, rect.y, rect.w, rect.h, 0, 0, rect.w, rect.h);
  return out;
}

/** 把一块区域清成透明（移动的"抠起"、删除都走它）。 */
export function clearRegion(canvas: HTMLCanvasElement, rect: Rect): void {
  ctx2d(canvas).clearRect(rect.x, rect.y, rect.w, rect.h);
}

/**
 * 把内容盖到缓冲的指定矩形上（浮动块落定 / 粘贴）。
 *
 * 重采样由调用方给的 `mode` 决定（PS「图像插值」口径，单源 image/resample.ts）：
 * 默认邻近（保留硬边）；只有真的发生缩放（落点尺寸 ≠ 源尺寸）时才用所选插值，等大直接贴。
 */
export function stampBuffer(
  dst: HTMLCanvasElement,
  src: CanvasImageSource,
  destBufRect: Rect,
  srcSize: Size,
  mode: ResampleMode
): void {
  const ctx = ctx2d(dst);
  const m = modeForDraw(mode, srcSize.w, srcSize.h, destBufRect.w, destBufRect.h);
  drawResampled(ctx, src, 0, 0, srcSize.w, srcSize.h, destBufRect.x, destBufRect.y, destBufRect.w, destBufRect.h, m);
  ctx.imageSmoothingEnabled = false;
}

/** 缓冲 → PNG 字节（保存时把改动过的层登记回资产）。 */
export async function toPngBytes(canvas: HTMLCanvasElement): Promise<ArrayBuffer> {
  const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().misc.image.layerEncodeFailed);
  return blob.arrayBuffer();
}
