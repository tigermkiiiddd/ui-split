/**
 * 魔棒（PS Magic Wand）：点一下，按**容差**把颜色相近的区域自动变成选区。
 *
 * 三个口径（对齐 PS）：
 * - **容差**：与种子色的最大通道差（RGBA 各通道 Chebyshev，含 alpha——透明区域同样参与比较）；
 *   0 = 只选一模一样的像素，255 = 几乎全选。
 * - **连续**：开着 = 只选与种子连成一片的区域（洪填充）；关掉 = 全图所有相似像素都选上。
 * - **半透明边（反锯齿）**：开着 = 容差边界附近的像素按"接近程度"给部分选中率，
 *   拷贝/删除时边缘像素带部分 alpha；关掉 = 硬边（非选即不选）。
 *
 * 洪填充跑在**图层缓冲坐标**（像素真相所在），产出的掩码按两级坐标口径升到画布坐标
 * （图层被缩放过时按比例映射）。全部是纯数组运算，脱离 canvas 可单测。
 */

import type { EditorLayer } from "./layerDoc";
import type { SelectionMask } from "./selection";
import { makeMask, maskAt } from "./selection";

/** RGBA 像素源（一层缓冲的 getImageData 产物）。 */
export interface WandSource {
  w: number;
  h: number;
  data: Uint8ClampedArray;
}

export interface WandOptions {
  /** 容差 0..255（与种子色的最大通道差上限）。 */
  tolerance: number;
  /** 只选连片区域（PS 的"连续"）。 */
  contiguous: boolean;
  /** 半透明软边（PS 的"反锯齿"）：边界像素按接近度给部分选中率。 */
  soft: boolean;
}

interface Rgba {
  r: number;
  g: number;
  b: number;
  a: number;
}

function pixelAt(src: WandSource, x: number, y: number): Rgba {
  const i = (y * src.w + x) * 4;
  return { r: src.data[i], g: src.data[i + 1], b: src.data[i + 2], a: src.data[i + 3] };
}

/** 与种子的最大通道差（0..255）。 */
function colorDistance(p: Rgba, seed: Rgba): number {
  return Math.max(Math.abs(p.r - seed.r), Math.abs(p.g - seed.g), Math.abs(p.b - seed.b), Math.abs(p.a - seed.a));
}

function pixelDist(src: WandSource, idx: number, seed: Rgba): number {
  const p = idx * 4;
  return colorDistance({ r: src.data[p], g: src.data[p + 1], b: src.data[p + 2], a: src.data[p + 3] }, seed);
}

/**
 * 缓冲坐标的魔棒掩码（纯函数）。种子出界 → null。
 * 软边的"接近度"分两档：距离 ≤ 容差 70% 全选；到容差线性降到 0。
 * （边缘的半透明渐变不走掩码——删除时在选区外强行扩一圈做特殊处理，见 image/defringe。）
 */
export function wandMaskInBuffer(
  src: WandSource,
  seedX: number,
  seedY: number,
  opts: WandOptions
): Uint8Array | null {
  const sx = Math.floor(seedX);
  const sy = Math.floor(seedY);
  if (sx < 0 || sy < 0 || sx >= src.w || sy >= src.h) return null;
  const tol = Math.max(0, Math.min(255, Math.round(opts.tolerance)));
  const lo = opts.soft ? tol * 0.7 : tol;
  // 硬边：≤ 容差全选。软边：≤ 70% 容差全选，容差线归零，中间线性衰减（PS 反锯齿口径）。
  const membership = (d: number): number => {
    if (!opts.soft) return d <= tol ? 255 : 0;
    if (d <= lo) return 255;
    if (d >= tol) return 0;
    return Math.round(255 * (1 - (d - lo) / (tol - lo)));
  };

  const seed = pixelAt(src, sx, sy);
  const alpha = new Uint8Array(src.w * src.h);

  if (!opts.contiguous) {
    // 非连续全图扫描：逐像素内联算距离，不产生临时对象（4K 图 1600 万像素，逐点建对象会把 GC 打爆）
    for (let i = 0, p = 0; i < alpha.length; i += 1, p += 4) {
      const d = Math.max(
        Math.abs(src.data[p] - seed.r),
        Math.abs(src.data[p + 1] - seed.g),
        Math.abs(src.data[p + 2] - seed.b),
        Math.abs(src.data[p + 3] - seed.a)
      );
      alpha[i] = membership(d);
    }
    return alpha;
  }

  // 洪填充（4 邻 BFS）。种子必入选；邻居按与**种子色**的距离判定（PS 口径：比的是种子，不是邻居）。
  const stack: number[] = [sy * src.w + sx];
  const seen = new Uint8Array(src.w * src.h);
  seen[sy * src.w + sx] = 1;
  while (stack.length > 0) {
    const idx = stack.pop() as number;
    const x = idx % src.w;
    const y = (idx - x) / src.w;
    const m = membership(pixelDist(src, idx, seed));
    if (m === 0) continue;
    alpha[idx] = m;
    // 软边像素（0<m<255）不再向外扩散：边界带止于半选像素，否则软边会一直"渗"过容差线
    if (m < 255) continue;
    if (x > 0 && !seen[idx - 1]) { seen[idx - 1] = 1; stack.push(idx - 1); }
    if (x < src.w - 1 && !seen[idx + 1]) { seen[idx + 1] = 1; stack.push(idx + 1); }
    if (y > 0 && !seen[idx - src.w]) { seen[idx - src.w] = 1; stack.push(idx - src.w); }
    if (y < src.h - 1 && !seen[idx + src.w]) { seen[idx + src.w] = 1; stack.push(idx + src.w); }
  }
  return alpha;
}

/**
 * 对一个图层跑魔棒，产出**画布坐标**的选区掩码。
 * 种子是画布坐标；内部一次性读层缓冲，洪填充在缓冲坐标跑，再按层比例升到画布。
 * 种子出层/缓冲未就绪 → null（调用方给提示）。
 */
export function wandMaskOnLayer(
  layer: EditorLayer,
  buf: HTMLCanvasElement,
  canvasW: number,
  canvasH: number,
  seedCanvasX: number,
  seedCanvasY: number,
  opts: WandOptions
): SelectionMask | null {
  if (buf.width <= 0 || buf.height <= 0 || layer.w <= 0 || layer.h <= 0) return null;
  const ctx = buf.getContext("2d", { willReadFrequently: true });
  if (!ctx) return null;
  const src: WandSource = { w: buf.width, h: buf.height, data: ctx.getImageData(0, 0, buf.width, buf.height).data };
  const bx = (seedCanvasX - layer.x) * (buf.width / layer.w);
  const by = (seedCanvasY - layer.y) * (buf.height / layer.h);
  const inner = wandMaskInBuffer(src, bx, by, opts);
  if (!inner) return null;

  // 缓冲掩码 → 画布掩码：每个画布像素反查它对应的缓冲像素（与取色同一套比例换算）
  const out = makeMask(canvasW, canvasH);
  const sx = buf.width / layer.w;
  const sy = buf.height / layer.h;
  for (let cy = 0; cy < canvasH; cy += 1) {
    const byi = Math.floor((cy - layer.y) * sy);
    if (byi < 0 || byi >= buf.height) continue;
    for (let cx = 0; cx < canvasW; cx += 1) {
      const bxi = Math.floor((cx - layer.x) * sx);
      if (bxi < 0 || bxi >= buf.width) continue;
      out.data[cy * canvasW + cx] = inner[byi * buf.width + bxi];
    }
  }
  return out;
}

/**
 * 油漆桶（PS Paint Bucket）：在缓冲坐标对点中的**连通相似区域**填色。
 * 复用魔棒的容差口径（与种子色的最大通道差）+ 洪填充；`maskLimit`（画布坐标掩码，可选）
 * 限住可填范围——有选区时只在选区内灌（PS 同款），掩码外像素照常参与相似判定但不填。
 * 返回要填的缓冲像素列表（a = 0..1 覆盖率，半透明选区按率填）。
 */
export function bucketFillInBuffer(
  src: WandSource,
  seedX: number,
  seedY: number,
  tolerance: number,
  maskLimit?: { mask: SelectionMask; bufferToCanvasX: (bx: number) => number; bufferToCanvasY: (by: number) => number } | null
): { x: number; y: number; a: number }[] {
  const sx = Math.floor(seedX);
  const sy = Math.floor(seedY);
  if (sx < 0 || sy < 0 || sx >= src.w || sy >= src.h) return [];
  // 洪填充收集连通相似区域（魔棒同口径、硬边），掩码再限住填充范围
  const alpha = wandMaskInBuffer(src, sx, sy, { tolerance: Math.max(0, Math.min(255, Math.round(tolerance))), contiguous: true, soft: false });
  if (!alpha) return [];
  const out: { x: number; y: number; a: number }[] = [];
  for (let by = 0; by < src.h; by += 1) {
    for (let bx = 0; bx < src.w; bx += 1) {
      if (alpha[by * src.w + bx] === 0) continue;
      if (maskLimit) {
        const rate = maskAt(maskLimit.mask, maskLimit.bufferToCanvasX(bx), maskLimit.bufferToCanvasY(by)) / 255;
        if (rate <= 0) continue;
        out.push({ x: bx, y: by, a: rate });
      } else {
        out.push({ x: bx, y: by, a: 1 });
      }
    }
  }
  return out;
}

/** 魔棒偏好存取（localStorage 常驻，同调色板/网格口径）。软边/换色是删除时外扩圈的两个独立开关。 */
export interface WandPrefs extends WandOptions {
  /** 软边：删除/剪切掩码选区时，选区外扩 1 圈按掺背景比例压成半透明（只动 alpha）。 */
  softRing: boolean;
  /** 换色（去污染）：只把外扩这一圈的 RGB 洗成邻近前景本色（只动 RGB）。 */
  defringe: boolean;
}

const WAND_KEY = "sprite-pipeline.le-wand.v1";

export function defaultWandPrefs(): WandPrefs {
  return { tolerance: 32, contiguous: true, soft: true, softRing: true, defringe: true };
}

export function loadWandPrefs(): WandPrefs {
  try {
    const raw = window.localStorage.getItem(WAND_KEY);
    if (!raw) return defaultWandPrefs();
    const v = JSON.parse(raw) as Partial<WandPrefs> | null;
    if (!v || typeof v !== "object") return defaultWandPrefs();
    return {
      tolerance: typeof v.tolerance === "number" ? Math.max(0, Math.min(255, Math.round(v.tolerance))) : 32,
      contiguous: v.contiguous !== false,
      soft: v.soft !== false,
      softRing: v.softRing !== false,
      defringe: v.defringe !== false,
    };
  } catch {
    return defaultWandPrefs();
  }
}

export function saveWandPrefs(p: WandPrefs): void {
  try {
    window.localStorage.setItem(WAND_KEY, JSON.stringify(p));
  } catch {
    /* 存不进就只留会话内 */
  }
}
