/**
 * 铅笔/取色器的纯几何与像素数学（对齐 Photoshop 的快捷操作口径）。
 *
 * 这里只放**不碰 React、能脱离画布单测**的部分；手势状态机在 LayerEditor，
 * 撤销历史在 useEditorLoop（commitPixelEdit）。两个坐标系（画布 ↔ 图层缓冲）的
 * 换算铁律见 image/layerPixels.ts 的头注释——铅笔同样必须过 `canvasRectToBufferRect`
 * 同一套比例换算，绝不直接拿画布坐标写缓冲。
 */

import { maskApplies, type LayerDoc } from "./layerDoc";
import type { LayerBox, Rect, Size } from "./layerPixels";
import { clampRect, writeRegion } from "./layerPixels";
import { buildCurveLut } from "./curves";

// ---------------------------------------------------------------- Shift 约束（PS：按住 Shift 锁 45° 族）

/**
 * 按住 Shift 画笔时的落点约束：**相对笔画起点**锁到水平 / 垂直 / 45° 斜线。
 *
 * PS 口径：主导轴明显（≥2:1）时贴该轴并保留该轴上的原值；接近对角时贴 45°，
 * 半径取两轴的平均投影（round((|dx|+|dy|)/2)）。纯函数，有单测。
 */
export function constrainStroke45(
  start: { x: number; y: number },
  current: { x: number; y: number }
): { x: number; y: number } {
  const dx = current.x - start.x;
  const dy = current.y - start.y;
  const adx = Math.abs(dx);
  const ady = Math.abs(dy);
  if (adx >= 2 * ady) return { x: current.x, y: start.y };
  if (ady >= 2 * adx) return { x: start.x, y: current.y };
  const k = Math.round((adx + ady) / 2);
  return {
    x: start.x + Math.sign(dx) * k,
    y: start.y + Math.sign(dy) * k,
  };
}

// ---------------------------------------------------------------- 平铺模式：笔尖跨界绕回

/**
 * 平铺（无缝贴图）模式下的一次落墨：把画布坐标里的笔尖矩形**绕回主画布** [0,W)×[0,H)。
 *
 * 为什么是"拆块"而不是整体取模：笔刷跨过画布右缘时，左半应落在画布右侧、右半绕回落在
 * 左侧——整体取模会把整枚笔刷搬到错误的一侧，接缝处出现断口。拆块 = 按 W/H 的整数倍
 * 切开矩形，每块各自 `(x mod W+W) mod W`，最多 4 块（一笔同时跨横纵两缘）。
 * 完全在界内的矩形原样返回单块（快路）。纯函数，有单测。
 */
export function wrapStampToCanvas(rect: Rect, W: number, H: number): Rect[] {
  if (W <= 0 || H <= 0 || rect.w <= 0 || rect.h <= 0) return [];
  if (rect.x >= 0 && rect.x + rect.w <= W && rect.y >= 0 && rect.y + rect.h <= H) return [{ ...rect }];
  const out: Rect[] = [];
  // x 轴切块：把 [rect.x, rect.x+w) 按 W 的倍数切成若干段，各段映射回 [0,W)
  const cutsX: number[] = [rect.x, rect.x + rect.w];
  for (let k = Math.ceil(rect.x / W); k * W < rect.x + rect.w; k += 1) {
    const b = k * W;
    if (b > rect.x && b < rect.x + rect.w) cutsX.push(b);
  }
  const cutsY: number[] = [rect.y, rect.y + rect.h];
  for (let k = Math.ceil(rect.y / H); k * H < rect.y + rect.h; k += 1) {
    const b = k * H;
    if (b > rect.y && b < rect.y + rect.h) cutsY.push(b);
  }
  cutsX.sort((a, b) => a - b);
  cutsY.sort((a, b) => a - b);
  for (let i = 0; i < cutsX.length - 1; i += 1) {
    for (let j = 0; j < cutsY.length - 1; j += 1) {
      const w = cutsX[i + 1] - cutsX[i];
      const h = cutsY[j + 1] - cutsY[j];
      if (w <= 0 || h <= 0) continue;
      const wx = ((Math.round(cutsX[i]) % W) + W) % W;
      const wy = ((Math.round(cutsY[j]) % H) + H) % H;
      out.push({ x: wx, y: wy, w: Math.round(w), h: Math.round(h) });
    }
  }
  return out;
}

// ---------------------------------------------------------------- 直线路径（Shift+点击 = 从上一点连直线；笔画补间）

/** Bresenham 整数直线：两端含。笔画各采样点之间用它补间，慢移不糊、快移不断线。 */
export function bresenhamLine(x0: number, y0: number, x1: number, y1: number): { x: number; y: number }[] {
  let x = Math.round(x0);
  let y = Math.round(y0);
  const ex = Math.round(x1);
  const ey = Math.round(y1);
  const dx = Math.abs(ex - x);
  const dy = Math.abs(ey - y);
  const sx = x < ex ? 1 : -1;
  const sy = y < ey ? 1 : -1;
  let err = dx - dy;
  const out: { x: number; y: number }[] = [];
  for (;;) {
    out.push({ x, y });
    if (x === ex && y === ey) break;
    const e2 = 2 * err;
    if (e2 > -dy) {
      err -= dy;
      x += sx;
    }
    if (e2 < dx) {
      err += dx;
      y += sy;
    }
  }
  return out;
}

/**
 * 笔刷落点 → 整数方形，**原点向下取整**（落点 = 方形左上附近的锚）。
 *
 * 为什么是 floor 不是 round：取色器按 floor 取"指针所在的像素"，铅笔 1px 必须同一口径——
 * round 会把"指针在一个像素右半边"的落墨画到隔壁格（像素画最显眼的毛病，实测踩到）。
 * 网格吸附的格心是 x.5 半整数（奇数格距），floor 让奇数格距的笔刷正好铺满一格不多一像素。
 */
export function stampRectFor(cx: number, cy: number, size: number): Rect {
  const s = Math.max(1, Math.round(size));
  const half = Math.floor(s / 2);
  return { x: Math.floor(cx) - half, y: Math.floor(cy) - half, w: s, h: s };
}

/**
 * 画布矩形 → 图层缓冲矩形（铅笔专用；与选区换算同一条比例口径，向外取整不漏边）。
 * 完全落在层外 → null（那一笔不产生任何写入）。
 */
export function canvasRectToBufferRectLoose(box: LayerBox, buf: Size, rect: Rect): Rect | null {
  if (buf.w <= 0 || buf.h <= 0 || box.w <= 0 || box.h <= 0) return null;
  const sx = buf.w / box.w;
  const sy = buf.h / box.h;
  const x0 = Math.floor((rect.x - box.x) * sx);
  const y0 = Math.floor((rect.y - box.y) * sy);
  const x1 = Math.ceil((rect.x + rect.w - box.x) * sx);
  const y1 = Math.ceil((rect.y + rect.h - box.y) * sy);
  return clampRect({ x: x0, y: y0, w: x1 - x0, h: y1 - y0 }, buf);
}

/**
 * 铅笔笔画补间的单源：网格吸附开 = **在格子索引里走 Bresenham**，每个补间点都是格心；
 * 没开 = 像素级 `bresenhamLine`。
 *
 * 为什么吸附开着不能用像素级补间（踩过）：格心是 x.5 半整数（奇数格距），`bresenhamLine`
 * 开头的 `Math.round` 把它推到 +1，整笔相对网格漂一个画布像素；而且两格心之间每个像素都落一笔，
 * 笔刷 = 格距时中间点不在格上，涂出半格错位的块。纯函数，有单测。
 */
export function strokePath(
  a: { x: number; y: number },
  b: { x: number; y: number },
  grid: PixelGrid | null
): { x: number; y: number }[] {
  if (!grid || !grid.enabled || !(grid.cell >= 1)) return bresenhamLine(a.x, a.y, b.x, b.y);
  const idx = (v: number, o: number) => Math.floor((v - o) / grid.cell);
  const centre = (i: number, o: number) => o + i * grid.cell + grid.cell / 2;
  return bresenhamLine(idx(a.x, grid.ox), idx(a.y, grid.oy), idx(b.x, grid.ox), idx(b.y, grid.oy)).map((q) => ({
    x: centre(q.x, grid.ox),
    y: centre(q.y, grid.oy),
  }));
}

// ---------------------------------------------------------------- 笔画的撤销快照（增量捕 before）

/**
 * 一次笔画 = 一条撤销记录（PS 同口径：一拖一笔）。缓冲是**原地边画边改**的，
 * 没法在收笔时补拍"画之前"，所以 before 快照必须随 bbox 扩张**增量捕获**：
 * 只把新扩进来的边条从缓冲抄进 before 画布，旧区域绝不被二次覆盖。
 */
export class StrokeCapture {
  private before: HTMLCanvasElement | null = null;
  private bbox: Rect | null = null;

  /** 通知"即将画到 rect"：把 bbox 扩到包含它，并补抄新扩区域的画前像素。 */
  ensure(rect: Rect, buf: HTMLCanvasElement): void {
    if (!this.before) {
      this.before = document.createElement("canvas");
      this.before.width = rect.w;
      this.before.height = rect.h;
      this.before.getContext("2d")?.drawImage(buf, rect.x, rect.y, rect.w, rect.h, 0, 0, rect.w, rect.h);
      this.bbox = { ...rect };
      return;
    }
    const old = this.bbox as Rect;
    const next = unionInt(old, rect);
    // bbox 没变大（笔画内部来回涂）：什么都不做——曾每落一点都重分配画布并整块复制，
    // 大图上来回涂越涂越卡（实测定位）。
    if (next.x === old.x && next.y === old.y && next.w === old.w && next.h === old.h) return;
    // 先扩容：旧内容原位搬进新画布，再补抄四条新边条的画前像素（顺序反了边条会被旧画布边界裁掉）
    const grown = document.createElement("canvas");
    grown.width = next.w;
    grown.height = next.h;
    const bctx = grown.getContext("2d");
    if (!bctx) return;
    bctx.drawImage(this.before, old.x - next.x, old.y - next.y);
    const strips: Rect[] = [];
    if (next.x < old.x) strips.push({ x: next.x, y: old.y, w: old.x - next.x, h: old.h });
    if (next.x + next.w > old.x + old.w) {
      strips.push({ x: old.x + old.w, y: old.y, w: next.x + next.w - (old.x + old.w), h: old.h });
    }
    if (next.y < old.y) strips.push({ x: next.x, y: next.y, w: next.w, h: old.y - next.y });
    if (next.y + next.h > old.y + old.h) {
      strips.push({ x: next.x, y: old.y + old.h, w: next.w, h: next.y + next.h - (old.y + old.h) });
    }
    for (const s of strips) {
      if (s.w <= 0 || s.h <= 0) continue;
      bctx.drawImage(buf, s.x, s.y, s.w, s.h, s.x - next.x, s.y - next.y, s.w, s.h);
    }
    this.before = grown;
    this.bbox = next;
  }

  /** 当前已捕获的 bbox；一笔都没落 = null（草稿层预览复位要用它圈范围）。 */
  currentRect(): Rect | null {
    return this.bbox ? { ...this.bbox } : null;
  }

  /** 把 bbox 内的"画之前"像素写回缓冲（草稿层预览的复位步：先复位、再按不透明度叠草稿层）。 */
  restoreTo(buf: HTMLCanvasElement): void {
    if (!this.before || !this.bbox) return;
    const ctx2d = this.before.getContext("2d");
    if (!ctx2d) return;
    writeRegion(buf, this.bbox, ctx2d.getImageData(0, 0, this.bbox.w, this.bbox.h));
  }

  /** 一笔都没落下（点在层外/被选区挡全）→ null，不产生撤销记录。 */
  finish(buf: HTMLCanvasElement): { rect: Rect; before: ImageData; after: ImageData } | null {
    if (!this.before || !this.bbox) return null;
    const ctx2d = this.before.getContext("2d");
    const src = buf.getContext("2d", { willReadFrequently: true });
    if (!ctx2d || !src) return null;
    return {
      rect: this.bbox,
      before: ctx2d.getImageData(0, 0, this.bbox.w, this.bbox.h),
      after: src.getImageData(this.bbox.x, this.bbox.y, this.bbox.w, this.bbox.h),
    };
  }
}

function unionInt(a: Rect, b: Rect): Rect {
  const x0 = Math.min(a.x, b.x);
  const y0 = Math.min(a.y, b.y);
  const x1 = Math.max(a.x + a.w, b.x + b.w);
  const y1 = Math.max(a.y + a.h, b.y + b.h);
  return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
}

// ---------------------------------------------------------------- 取色（PS：吸管吸的是合成画面）

export interface Rgba {
  r: number;
  g: number;
  b: number;
  a: number;
}

/** 单像素 alpha-over 合成（dst 在下、src 在上，src 先乘自身不透明度）。纯函数，有单测。 */
export function compositeOver(dst: Rgba, src: Rgba, opacity: number): Rgba {
  const sa = Math.min(1, Math.max(0, opacity)) * (src.a / 255);
  const da = dst.a / 255;
  const outA = sa + da * (1 - sa);
  if (outA <= 0) return { r: 0, g: 0, b: 0, a: 0 };
  const mix = (sc: number, dc: number) => Math.round((sc * sa + dc * da * (1 - sa)) / outA);
  return {
    r: mix(src.r, dst.r),
    g: mix(src.g, dst.g),
    b: mix(src.b, dst.b),
    a: Math.round(outA * 255),
  };
}

/** #rrggbb → Rgba（不透明）；非法输入返回 null。 */
export function hexToRgba(hex: string): Rgba | null {
  const m = /^#([0-9a-f]{6})$/i.exec(hex.trim());
  if (!m) return null;
  const n = parseInt(m[1], 16);
  return { r: (n >> 16) & 255, g: (n >> 8) & 255, b: n & 255, a: 255 };
}

/** Rgba → #rrggbb（全透明时返回 null，吸到"没有颜色"不换色）。 */
export function rgbaToHex(c: Rgba): string | null {
  if (c.a === 0) return null;
  const to = (v: number) => Math.min(255, Math.max(0, Math.round(v))).toString(16).padStart(2, "0");
  return `#${to(c.r)}${to(c.g)}${to(c.b)}`;
}

/**
 * 画布上某点的合成颜色（吸管口径 = **用户看到的**：底色 + 各可见层按顺序 alpha-over，
 * 蒙版启用着的层按蒙版 alpha 衰减，曲线层把已累积的颜色过一遍 LUT——与合成预览同一语义）。
 * 坐标是画布像素；层被缩放时按比例取对应缓冲像素。全透明 → null。
 * 每层一次 1×1 getImageData，开销可忽略。
 */
export function sampleCompositePixel(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  x: number,
  y: number,
  masks?: ReadonlyMap<string, HTMLCanvasElement>
): string | null {
  let acc: Rgba = doc.canvas.bg ? (hexToRgba(doc.canvas.bg) ?? { r: 0, g: 0, b: 0, a: 0 }) : { r: 0, g: 0, b: 0, a: 0 };
  for (const layer of doc.layers) {
    if (!layer.visible || layer.w <= 0 || layer.h <= 0) continue;
    if ((layer.kind ?? "pixel") === "curve") {
      if (!layer.curvePoints || layer.curvePoints.length < 2) continue;
      const lut = buildCurveLut(layer.curvePoints);
      acc = { r: lut[acc.r], g: lut[acc.g], b: lut[acc.b], a: acc.a };
      continue;
    }
    const buf = buffers.get(layer.id);
    if (!buf) continue;
    const bx = Math.floor((x - layer.x) * (buf.width / layer.w));
    const by = Math.floor((y - layer.y) * (buf.height / layer.h));
    if (bx < 0 || by < 0 || bx >= buf.width || by >= buf.height) continue;
    const d = buf.getContext("2d", { willReadFrequently: true })?.getImageData(bx, by, 1, 1).data;
    if (!d) continue;
    let alpha = d[3];
    const mask = maskApplies(layer) ? masks?.get(layer.id) : undefined;
    if (mask && mask.width && mask.height) {
      const mx = Math.floor((x - layer.x) * (mask.width / layer.w));
      const my = Math.floor((y - layer.y) * (mask.height / layer.h));
      if (mx < 0 || my < 0 || mx >= mask.width || my >= mask.height) continue;
      const m = mask.getContext("2d", { willReadFrequently: true })?.getImageData(mx, my, 1, 1).data;
      if (!m) continue;
      alpha = Math.round(alpha * (m[3] / 255));
    }
    acc = compositeOver(acc, { r: d[0], g: d[1], b: d[2], a: alpha }, layer.opacity);
  }
  return rgbaToHex(acc);
}

// ---------------------------------------------------------------- 调色板（localStorage 常驻；PS 色板面板口径）

const PALETTE_KEY = "sprite-pipeline.le-palette.v1";

/** 调色板存取：坏数据当空处理（localStorage 可能被手改/满）。 */
export function loadPalette(): string[] {
  try {
    const raw = window.localStorage.getItem(PALETTE_KEY);
    if (!raw) return [];
    const arr = JSON.parse(raw);
    if (!Array.isArray(arr)) return [];
    return arr.filter((c): c is string => typeof c === "string" && /^#[0-9a-f]{6}$/i.test(c));
  } catch {
    return [];
  }
}

export function savePalette(colors: string[]): void {
  try {
    window.localStorage.setItem(PALETTE_KEY, JSON.stringify(colors));
  } catch {
    /* 存不进就只留会话内 */
  }
}

/** 加一色：已存在的不重复、置顶不加入；超上限挤掉最旧的（PS 色板同款"新色在前"）。 */
export function paletteAdd(colors: string[], hex: string, max: number): string[] {
  const next = [hex, ...colors.filter((c) => c !== hex)];
  return next.slice(0, Math.max(1, max));
}

// ---------------------------------------------------------------- 画笔 / 橡皮擦（圆刷动态）

export interface PaintPrefs {
  /** 笔刷直径（画布像素）。 */
  size: number;
  /** 每笔不透明度 0..100（同一笔内反复涂抹不叠加，抬笔才结算——PS 口径）。 */
  opacity: number;
  /** 边缘硬度 0..100（100 = 硬边，越低越羽化）。 */
  hardness: number;
}

export function defaultBrushPrefs(): PaintPrefs {
  return { size: 16, opacity: 100, hardness: 80 };
}

export function defaultEraserPrefs(): PaintPrefs {
  return { size: 24, opacity: 100, hardness: 60 };
}

const PAINT_KEY = "sprite-pipeline.le-paint.v1";

export interface PaintPrefsBundle {
  brush: PaintPrefs;
  eraser: PaintPrefs;
}

function sanitizePaint(v: Partial<PaintPrefs> | undefined, fallback: PaintPrefs): PaintPrefs {
  if (!v || typeof v !== "object") return { ...fallback };
  const clamp = (n: unknown, lo: number, hi: number, d: number) =>
    typeof n === "number" && Number.isFinite(n) ? Math.max(lo, Math.min(hi, Math.round(n))) : d;
  return {
    size: clamp(v.size, 1, 4096, fallback.size),
    opacity: clamp(v.opacity, 1, 100, fallback.opacity),
    hardness: clamp(v.hardness, 0, 100, fallback.hardness),
  };
}

export function loadPaintPrefs(): PaintPrefsBundle {
  const fallback = { brush: defaultBrushPrefs(), eraser: defaultEraserPrefs() };
  try {
    const raw = window.localStorage.getItem(PAINT_KEY);
    if (!raw) return fallback;
    const v = JSON.parse(raw) as Partial<PaintPrefsBundle> | null;
    if (!v || typeof v !== "object") return fallback;
    return { brush: sanitizePaint(v.brush, fallback.brush), eraser: sanitizePaint(v.eraser, fallback.eraser) };
  } catch {
    return fallback;
  }
}

export function savePaintPrefs(b: PaintPrefsBundle): void {
  try {
    window.localStorage.setItem(PAINT_KEY, JSON.stringify(b));
  } catch {
    /* 存不进就只留会话内 */
  }
}

/**
 * 圆刷 alpha 剖面（size×size，行主序 0..255）。
 *
 * 硬度 h（0..1）：实心半径 = R·h，从实心半径到外缘 R **smoothstep 衰减**（比线性顺眼）；
 * h=1 时退化为 1 像素反锯齿边（纯硬边在缩放下会锯齿）。外接方形四角必然 0。
 * 纯函数，有单测。
 */
export function brushTipAlpha(size: number, hardness: number): Uint8Array {
  const s = Math.max(1, Math.round(size));
  const out = new Uint8Array(s * s);
  const r = s / 2;
  const h = Math.max(0, Math.min(1, hardness));
  const inner = r * h;
  const band = Math.max(0.5, r - inner);
  for (let y = 0; y < s; y += 1) {
    for (let x = 0; x < s; x += 1) {
      const d = Math.hypot(x + 0.5 - r, y + 0.5 - r);
      if (d >= r) continue;
      const t = Math.max(0, Math.min(1, (d - inner) / band));
      const smooth = t * t * (3 - 2 * t);
      out[y * s + x] = Math.round(255 * (1 - smooth));
    }
  }
  return out;
}

// ---------------------------------------------------------------- 网格吸附（像素画用）

export interface PixelGrid {
  enabled: boolean;
  /** 格距（画布像素/格，正方形格）。 */
  cell: number;
  /** 网格起点偏移：格线在 x = ox + k·cell / y = oy + k·cell——
   *  像素画的网格不一定从 (0,0) 对齐，偏移单独可设。 */
  ox: number;
  oy: number;
}

export function defaultGridPrefs(): PixelGrid {
  return { enabled: false, cell: 16, ox: 0, oy: 0 };
}

/**
 * 吸附：把点吸进**它所在格的中心**（点哪格画哪格）。输入吃原始浮点（先取整会窜格），
 * 输出是 x.5 半整数——调用方交给 `stampRectFor` 的 floor 落回整数格（笔刷=格距时正好铺满整格）。
 * 未启用 / 格距非法 → 原样返回。纯函数，有单测。
 */
export function snapToGrid(p: { x: number; y: number }, grid: PixelGrid | null): { x: number; y: number } {
  if (!grid || !grid.enabled || !(grid.cell >= 1)) return p;
  const ix = Math.floor((p.x - grid.ox) / grid.cell);
  const iy = Math.floor((p.y - grid.oy) / grid.cell);
  return { x: grid.ox + ix * grid.cell + grid.cell / 2, y: grid.oy + iy * grid.cell + grid.cell / 2 };
}

/**
 * 通用网格吸附（搬东西用）：把点吸到**最近的格线交点**——与铅笔的"格中心"语义不同，
 * 移动层/挪选区/形状端点要对齐的是格线本身。未启用 / 格距非法 → 原样返回。纯函数，有单测。
 */
export function snapPointToGrid(p: { x: number; y: number }, grid: PixelGrid | null): { x: number; y: number } {
  if (!grid || !grid.enabled || !(grid.cell >= 1)) return p;
  return {
    x: grid.ox + Math.round((p.x - grid.ox) / grid.cell) * grid.cell,
    y: grid.oy + Math.round((p.y - grid.oy) / grid.cell) * grid.cell,
  };
}

/** 通用网格吸附（矩形版）：只把原点吸到最近格线交点，宽高不动（搬层/搬选区框不改变大小）。 */
export function snapRectOriginToGrid(
  rect: { x: number; y: number; w: number; h: number },
  grid: PixelGrid | null
): { x: number; y: number; w: number; h: number } {
  const p = snapPointToGrid({ x: rect.x, y: rect.y }, grid);
  return { ...rect, x: p.x, y: p.y };
}

/** 网格线坐标（单轴）：夹在 [0, size] 内的所有格线位置（偏移可为任意整数，含负方向格）。 */
export function gridLineCoords(size: number, cell: number, origin: number): number[] {
  if (!(cell >= 1) || size <= 0) return [];
  const k0 = Math.ceil((0 - origin) / cell);
  const k1 = Math.floor((size - origin) / cell);
  const out: number[] = [];
  for (let k = k0; k <= k1; k += 1) out.push(origin + k * cell);
  return out;
}

const GRID_KEY = "sprite-pipeline.le-grid.v1";

const PENCIL_SIZE_KEY = "sprite-pipeline.le-pencil-size.v1";

/** 铅笔笔刷边长存取（localStorage 常驻；无存档/坏数据返回 0 = 调用方用默认值）。 */
export function loadPencilSize(): number {
  try {
    const v = JSON.parse(window.localStorage.getItem(PENCIL_SIZE_KEY) ?? "") as unknown;
    return typeof v === "number" && v >= 1 ? Math.round(v) : 0;
  } catch {
    return 0;
  }
}

export function savePencilSize(size: number): void {
  try {
    window.localStorage.setItem(PENCIL_SIZE_KEY, JSON.stringify(Math.round(size)));
  } catch {
    /* 存不上就存不上，不阻塞 */
  }
}

export interface FgBgPrefs {
  fg: string;
  bg: string;
}

const FGBG_KEY = "sprite-pipeline.le-fgbg.v1";

const isHexColor = (v: unknown): v is string => typeof v === "string" && /^#[0-9a-f]{6}$/i.test(v);

/** 前景/背景色存取（localStorage 常驻，PS 口径：工具色跨文档跟随用户）。 */
export function loadFgBgPrefs(): FgBgPrefs {
  try {
    const v = JSON.parse(window.localStorage.getItem(FGBG_KEY) ?? "") as Partial<FgBgPrefs>;
    if (isHexColor(v.fg) && isHexColor(v.bg)) return { fg: v.fg, bg: v.bg };
  } catch {
    /* 忽略 */
  }
  return { fg: "#000000", bg: "#ffffff" };
}

export function saveFgBgPrefs(p: FgBgPrefs): void {
  try {
    window.localStorage.setItem(FGBG_KEY, JSON.stringify(p));
  } catch {
    /* 忽略 */
  }
}

/** 网格偏好存取（localStorage 常驻，同调色板口径；坏数据回默认）。 */
export function loadGridPrefs(): PixelGrid {
  try {
    const raw = window.localStorage.getItem(GRID_KEY);
    if (!raw) return defaultGridPrefs();
    const v = JSON.parse(raw) as Partial<PixelGrid> | null;
    if (!v || typeof v !== "object") return defaultGridPrefs();
    return {
      enabled: v.enabled === true,
      cell: typeof v.cell === "number" && v.cell >= 1 ? Math.round(v.cell) : 16,
      ox: typeof v.ox === "number" ? Math.round(v.ox) : 0,
      oy: typeof v.oy === "number" ? Math.round(v.oy) : 0,
    };
  } catch {
    return defaultGridPrefs();
  }
}

export function saveGridPrefs(g: PixelGrid): void {
  try {
    window.localStorage.setItem(GRID_KEY, JSON.stringify(g));
  } catch {
    /* 存不进就只留会话内 */
  }
}
