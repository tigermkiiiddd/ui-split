/**
 * 圆刷「盖一枚」的纯几何与合成（画笔/橡皮共用，无 React、无 DOM）。
 *
 * 一条路径同时处理 无选区 / 矩形选区 / 掩码选区：选中率按选区类型算出，再乘笔尖剖面。
 * 两套坐标在这里各走一次换算，且只在这里做：
 * - 笔尖（粗细、圆心）是**画布坐标**——用户看到的光标圈就是它；
 * - 写入的 data 是**缓冲坐标**的 touched 区域——图层被缩放过时两者比例不为 1。
 */

import type { Rect, Size, LayerBox } from "./layerPixels";
import type { EditorSelection } from "./selection";
import { maskAt } from "./selection";
import { brushTipAlpha, canvasRectToBufferRectLoose } from "./pencil";

/** 圆刷笔尖在画布上的外接方形（画布坐标，整数原点）。 */
export function roundTipCanvasRect(cx: number, cy: number, size: number): Rect {
  const s = Math.max(1, Math.round(size));
  return { x: Math.round(cx - s / 2), y: Math.round(cy - s / 2), w: s, h: s };
}

/** 这一枚笔尖会碰到的缓冲矩形（缓冲坐标，向外取整并夹进缓冲）；完全在层外 = null。 */
export function roundStampBufferRect(layer: LayerBox, buf: Size, cx: number, cy: number, size: number): Rect | null {
  return canvasRectToBufferRectLoose(layer, buf, roundTipCanvasRect(cx, cy, size));
}

/**
 * 往草稿层的一块区域盖一枚圆刷。data 是 touched 这块区域的 RGBA（长度 touched.w*touched.h*4），就地改。
 * 规则：对 touched 里的每个缓冲像素，取它中心点对应的画布坐标
 *   X = layer.x + (touched.x + px + 0.5) * (layer.w / buf.w)
 *   Y = layer.y + (touched.y + py + 0.5) * (layer.h / buf.h)
 * 笔尖内坐标 tx = Math.floor(X - tip.x)，ty = Math.floor(Y - tip.y)；出了 [0, s) 就跳过。
 * 选中率：无选区 = 1；矩形选区 = 点在矩形内（左闭右开）为 1 否则 0；掩码选区 = maskAt / 255。
 * a = round(剖面 × 选中率)；a 不大于现有 alpha 就不写（一笔内 max 合成，不叠加）。
 * color 非 null（画笔）写入 rgb；null（橡皮）只写 alpha。
 */
export function stampRoundInto(args: {
  data: Uint8ClampedArray;
  touched: Rect;
  layer: LayerBox;
  buf: Size;
  cx: number;
  cy: number;
  size: number;
  /** 0..1 */
  hardness: number;
  color: { r: number; g: number; b: number } | null;
  selection: EditorSelection | null;
}): void {
  const { data, touched, layer, buf, cx, cy, size, hardness, color, selection } = args;
  const tip = roundTipCanvasRect(cx, cy, size);
  const s = tip.w;
  const profile = brushTipAlpha(size, hardness);
  const sx = layer.w / buf.w;
  const sy = layer.h / buf.h;

  for (let py = 0; py < touched.h; py += 1) {
    const Y = layer.y + (touched.y + py + 0.5) * sy;
    const ty = Math.floor(Y - tip.y);
    if (ty < 0 || ty >= s) continue;
    for (let px = 0; px < touched.w; px += 1) {
      const X = layer.x + (touched.x + px + 0.5) * sx;
      const tx = Math.floor(X - tip.x);
      if (tx < 0 || tx >= s) continue;

      let rate: number;
      if (!selection) {
        rate = 1;
      } else if (selection.kind === "rect") {
        const r = selection.rect;
        rate = X >= r.x && X < r.x + r.w && Y >= r.y && Y < r.y + r.h ? 1 : 0;
      } else {
        rate = maskAt(selection.mask, X, Y) / 255;
      }
      if (rate <= 0) continue;

      const a = Math.round(profile[ty * s + tx] * rate);
      if (a <= 0) continue;
      const i = (py * touched.w + px) * 4;
      if (a > data[i + 3]) {
        if (color) {
          data[i] = color.r;
          data[i + 1] = color.g;
          data[i + 2] = color.b;
        }
        data[i + 3] = a;
      }
    }
  }
}
