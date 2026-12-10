import type { Rect } from "./layerPixels";
import type { Rgba } from "./pencil";

/**
 * 渐变涂色的纯数学：拖轴投影 → 颜色插值 → 逐像素 alpha-over 落墨。
 *
 * 口径（PS 渐变同款简化）：
 * - **线性渐变**：拖拽两点定轴，t = 点在轴上的投影比例（钳到 0..1），t=0 端 = 起点色、
 *   t=1 端 = 终点色。零长度拖拽没有方向，调用方直接跳过（不落墨）。
 * - **每笔不透明度**：与画笔同一条语义——整笔一次性 alpha-over（渐变内部不逐像素叠加），
 *   掩码选区选中率再乘上去（半透明选区灌出半透明）。
 * - **蒙版模式（fade）**：不做双色插值，用单一色随 t 渐隐（白→透明 = 渐隐显露）——
 *   蒙版是 alpha 口径，"从色 A 渐变到色 B"在蒙版上没有意义，渐隐才是有用的形状。
 */

/** 轴上投影比例：点 p 在 p0→p1 轴上的 t（0..1，钳制；零长度轴返回 NaN 由调用方判）。 */
export function gradientTAt(
  p0: { x: number; y: number },
  p1: { x: number; y: number },
  x: number,
  y: number
): number {
  const dx = p1.x - p0.x;
  const dy = p1.y - p0.y;
  const len2 = dx * dx + dy * dy;
  if (len2 <= 0) return Number.NaN;
  const t = ((x - p0.x) * dx + (y - p0.y) * dy) / len2;
  return t < 0 ? 0 : t > 1 ? 1 : t;
}

/** 颜色线性插值（各通道含 alpha）。 */
export function lerpRgba(a: Rgba, b: Rgba, t: number): Rgba {
  return {
    r: Math.round(a.r + (b.r - a.r) * t),
    g: Math.round(a.g + (b.g - a.g) * t),
    b: Math.round(a.b + (b.b - a.b) * t),
    a: Math.round(a.a + (b.a - a.a) * t),
  };
}

export interface GradientFillOptions {
  /** 拖轴两端（画布坐标）。 */
  p0: { x: number; y: number };
  p1: { x: number; y: number };
  /** t=0 端色 / t=1 端色。 */
  from: Rgba;
  to: Rgba;
  /** 每笔不透明度 0..1。 */
  opacity: number;
  /**
   * 蒙版模式：不做 from→to 插值，用 `from` 色随 t 渐隐（蒙版 alpha 口径的"渐隐显露"）。
   */
  fade?: boolean;
  /** 掩码选区选中率（0..1，可省）：再乘到落墨 alpha 上。 */
  rateAt?: (bx: number, by: number) => number;
  /** 缓冲像素 → 画布坐标（层被缩放/偏移时的比例换算，两级坐标铁律的唯一入口）。 */
  mapToCanvas: (bx: number, by: number) => { x: number; y: number };
}

/**
 * 把渐变灌进一块 ImageData 的指定矩形（矩形是缓冲坐标，须已夹进边界）。
 * 逐像素 alpha-over：`outA = sa + da·(1-sa)`，与油漆桶同一合成式。
 */
export function fillGradient(
  img: { data: Uint8ClampedArray; width: number; height: number },
  rect: Rect,
  opts: GradientFillOptions
): void {
  const { p0, p1, from, to, opacity, fade, rateAt, mapToCanvas } = opts;
  const len2 = (p1.x - p0.x) ** 2 + (p1.y - p0.y) ** 2;
  if (!(len2 > 0)) return;
  const dx = p1.x - p0.x;
  const dy = p1.y - p0.y;
  const op = Math.min(1, Math.max(0, opacity));
  for (let by = 0; by < rect.h; by += 1) {
    for (let bx = 0; bx < rect.w; bx += 1) {
      const px = rect.x + bx;
      const py = rect.y + by;
      const canvas = mapToCanvas(px, py);
      let t = ((canvas.x - p0.x) * dx + (canvas.y - p0.y) * dy) / len2;
      t = t < 0 ? 0 : t > 1 ? 1 : t;
      let sa = op;
      if (fade) sa *= 1 - t;
      if (rateAt) sa *= rateAt(px, py);
      if (sa <= 0) continue;
      const c = fade ? from : lerpRgba(from, to, t);
      const i = (py * img.width + px) * 4;
      const da = img.data[i + 3] / 255;
      const outA = sa + da * (1 - sa);
      img.data[i] = Math.round((c.r * sa + img.data[i] * da * (1 - sa)) / (outA || 1));
      img.data[i + 1] = Math.round((c.g * sa + img.data[i + 1] * da * (1 - sa)) / (outA || 1));
      img.data[i + 2] = Math.round((c.b * sa + img.data[i + 2] * da * (1 - sa)) / (outA || 1));
      img.data[i + 3] = Math.round(outA * 255);
    }
  }
}
