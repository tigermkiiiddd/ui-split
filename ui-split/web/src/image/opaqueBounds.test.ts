import { describe, expect, it } from "vitest";
import { frameOf, fullRectFromOpaque, opaqueBoundsOfImageData } from "./opaqueBounds";

/** 造一块 w×h 的 RGBA 字节，全透明；opaque 给出的坐标涂成不透明。 */
function rgba(w: number, h: number, opaque: [number, number][]): Uint8ClampedArray {
  const data = new Uint8ClampedArray(w * h * 4);
  for (const [x, y] of opaque) data[(y * w + x) * 4 + 3] = 255;
  return data;
}

describe("opaqueBoundsOfImageData（alpha > 0 的外接框）", () => {
  it("全透明位图没有不透明框 → null（调用方回退整层）", () => {
    expect(opaqueBoundsOfImageData(rgba(5, 4, []), 5, 4)).toBeNull();
  });

  it("单个不透明像素 → 1×1 框，位置精确", () => {
    expect(opaqueBoundsOfImageData(rgba(5, 4, [[2, 1]]), 5, 4)).toEqual({ x: 2, y: 1, w: 1, h: 1 });
  });

  it("多点 → 最小外接矩形（横纵各取极值）", () => {
    const box = opaqueBoundsOfImageData(rgba(8, 8, [[1, 6], [5, 2], [3, 3]]), 8, 8);
    expect(box).toEqual({ x: 1, y: 2, w: 5, h: 5 });
  });

  it("alpha = 0 的像素即便颜色非零也不算内容", () => {
    const data = new Uint8ClampedArray(4 * 4 * 4);
    data[(1 * 4 + 1) * 4] = 200; // 红色通道有值，alpha 仍为 0
    expect(opaqueBoundsOfImageData(data, 4, 4)).toBeNull();
  });

  it("半透明（alpha 1）同样算内容", () => {
    const data = new Uint8ClampedArray(3 * 3 * 4);
    data[(2 * 3 + 0) * 4 + 3] = 1;
    expect(opaqueBoundsOfImageData(data, 3, 3)).toEqual({ x: 0, y: 2, w: 1, h: 1 });
  });

  it("零尺寸 → null", () => {
    expect(opaqueBoundsOfImageData(new Uint8ClampedArray(0), 0, 0)).toBeNull();
  });
});

describe("frameOf / fullRectFromOpaque（手柄框 ⇄ 整层矩形）", () => {
  // 层框 40×30 放在 (10,20)，缓冲 20×10，不透明内容在缓冲 (5,2) 起、10×6。
  const layer = { x: 10, y: 20, w: 40, h: 30 };
  const buf = { w: 20, h: 10 };
  const opaque = { x: 5, y: 2, w: 10, h: 6 };

  it("手柄框落在不透明内容上，而不是整张缓冲上", () => {
    const f = frameOf(layer, buf, opaque);
    // 缩放系数 横 2、纵 3：左上 = 10 + 5*2, 20 + 2*3
    expect(f.canvas).toEqual({ x: 20, y: 26, w: 20, h: 18 });
  });

  it("无不透明框（全透明回退）→ 手柄框就是整层矩形", () => {
    const f = frameOf(layer, buf, null);
    expect(f.canvas).toEqual({ x: 10, y: 20, w: 40, h: 30 });
  });

  it("不改框时反推回原整层矩形（往返不漂移）", () => {
    const f = frameOf(layer, buf, opaque);
    expect(fullRectFromOpaque(f.canvas, f)).toEqual({ x: 10, y: 20, w: 40, h: 30 });
  });

  it("拖右边缘把外接框加宽：锚点是左边（内容左缘不动），整层按比例放大", () => {
    const f = frameOf(layer, buf, opaque);
    // 外接框右缘从 40 拖到 60（左缘 20 不动）：新外接框宽 40，原来 10 个缓冲像素占 20 → 每缓冲像素变 4
    // 于是整层宽 = 缓冲宽 20 × 4 = 80，整层左缘 = 内容左缘 20 - 5 × 4 = 0
    const next = { x: 20, y: 26, w: 40, h: 18 };
    const full = fullRectFromOpaque(next, f);
    expect(full.w).toBeCloseTo(80, 6);
    expect(full.x).toBeCloseTo(0, 6);
    // 锚点验证：内容左缘仍在 20
    expect(full.x + opaque.x * (full.w / buf.w)).toBeCloseTo(20, 6);
  });

  it("拖上边缘收窄高度：内容下缘保持不动", () => {
    const f = frameOf(layer, buf, opaque);
    const bottom = f.canvas.y + f.canvas.h; // 44
    const next = { x: f.canvas.x, y: 30, w: f.canvas.w, h: bottom - 30 }; // 高 14
    const full = fullRectFromOpaque(next, f);
    expect(full.y + (opaque.y + opaque.h) * (full.h / buf.h)).toBeCloseTo(bottom, 6);
  });
});
