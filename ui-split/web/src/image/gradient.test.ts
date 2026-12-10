import { describe, expect, it } from "vitest";
import { fillGradient, gradientTAt, lerpRgba } from "./gradient";
import type { Rgba } from "./pencil";

/**
 * 渐变涂色的回归：拖轴投影钳制、双色插值、整笔一次性 alpha-over——
 * 任何一条破掉，用户拉出来的就是"过冲出界/叠加发黑"的鬼渐变。
 */

const opaque = (r: number, g: number, b: number): Rgba => ({ r, g, b, a: 255 });

describe("gradientTAt 轴上投影", () => {
  it("水平轴：起点 0、终点 1、中点 0.5", () => {
    const p0 = { x: 0, y: 0 };
    const p1 = { x: 100, y: 0 };
    expect(gradientTAt(p0, p1, 0, 50)).toBe(0);
    expect(gradientTAt(p0, p1, 100, -30)).toBe(1);
    expect(gradientTAt(p0, p1, 50, 7)).toBe(0.5);
  });

  it("起点之前/终点之后钳进 0..1（PS 渐变同款：轴外延续端点色）", () => {
    const p0 = { x: 0, y: 0 };
    const p1 = { x: 100, y: 0 };
    expect(gradientTAt(p0, p1, -40, 0)).toBe(0);
    expect(gradientTAt(p0, p1, 180, 0)).toBe(1);
  });

  it("零长度轴返回 NaN（调用方据此跳过整笔）", () => {
    expect(Number.isNaN(gradientTAt({ x: 5, y: 5 }, { x: 5, y: 5 }, 0, 0))).toBe(true);
  });
});

describe("lerpRgba 双色插值", () => {
  it("t=0/1 取两端，中点取平均（含 alpha）", () => {
    const a = opaque(0, 0, 0);
    const b = opaque(100, 200, 255);
    expect(lerpRgba(a, b, 0)).toEqual(a);
    expect(lerpRgba(a, b, 1)).toEqual(b);
    expect(lerpRgba(a, b, 0.5)).toEqual(opaque(50, 100, 128));
  });
});

describe("fillGradient 逐像素落墨", () => {
  /** 4×1 的测试图（缓冲坐标 = 画布坐标 1:1），辅助断言。 */
  const img4 = () => ({ data: new Uint8ClampedArray(4 * 1 * 4), width: 4, height: 1 });

  it("沿拖轴从起点色过渡到终点色（不透明度 100%）", () => {
    const img = img4();
    fillGradient(img, { x: 0, y: 0, w: 4, h: 1 }, {
      p0: { x: 0, y: 0 },
      p1: { x: 3, y: 0 },
      from: opaque(255, 0, 0),
      to: opaque(0, 0, 255),
      opacity: 1,
      mapToCanvas: (bx) => ({ x: bx, y: 0 }),
    });
    const px = (i: number) => [img.data[i * 4], img.data[i * 4 + 1], img.data[i * 4 + 2], img.data[i * 4 + 3]];
    expect(px(0)).toEqual([255, 0, 0, 255]);
    expect(px(3)).toEqual([0, 0, 255, 255]);
    expect(px(1)[0]).toBeGreaterThan(px(2)[0]); // 红分量沿轴递减
  });

  it("半透明笔一次性 alpha-over：不透明像素混色、透明像素留半透明（不是二次叠加）", () => {
    const img = img4();
    // 预置一个不透明黑像素和一个 alpha=128 的灰像素
    img.data.set([0, 0, 0, 255], 0);
    img.data.set([128, 128, 128, 128], 4);
    fillGradient(img, { x: 0, y: 0, w: 2, h: 1 }, {
      p0: { x: 0, y: 0 },
      p1: { x: 10, y: 0 },
      from: opaque(255, 0, 0),
      to: opaque(255, 0, 0),
      opacity: 0.5,
      mapToCanvas: (bx) => ({ x: bx, y: 0 }),
    });
    // 不透明底：50% 红盖上去 = 半红
    expect(img.data[0]).toBe(128);
    expect(img.data[3]).toBe(255);
    // 半透明底（da=128/255）：outA = 0.5 + 0.5·0.502 ≈ 0.75
    expect(img.data[7]).toBeGreaterThan(160);
    expect(img.data[7]).toBeLessThan(220);
  });

  it("fade 渐隐（蒙版模式）：单一色随 t 衰减 alpha，色相不变", () => {
    const img = img4();
    fillGradient(img, { x: 0, y: 0, w: 4, h: 1 }, {
      p0: { x: 0, y: 0 },
      p1: { x: 3, y: 0 },
      from: opaque(255, 255, 255),
      to: opaque(0, 0, 0),
      opacity: 1,
      fade: true,
      mapToCanvas: (bx) => ({ x: bx, y: 0 }),
    });
    // t=0：全白全显；t=1：sa=0，像素一个都不动（保持透明）
    expect([img.data[0], img.data[1], img.data[2], img.data[3]]).toEqual([255, 255, 255, 255]);
    expect(img.data[15]).toBe(0);
    // 中间点：白色但半透明
    expect(img.data[8]).toBe(255);
    expect(img.data[11]).toBeGreaterThan(0);
    expect(img.data[11]).toBeLessThan(255);
  });

  it("rateAt（掩码选区选中率）乘进落墨 alpha：率 0 处一个字节都不动", () => {
    const img = img4();
    img.data.set([10, 20, 30, 255], 8); // 第 3 像素预置底色
    fillGradient(img, { x: 0, y: 0, w: 4, h: 1 }, {
      p0: { x: 0, y: 0 },
      p1: { x: 4, y: 0 },
      from: opaque(255, 0, 0),
      to: opaque(255, 0, 0),
      opacity: 1,
      rateAt: (bx) => (bx === 2 ? 0 : 1),
      mapToCanvas: (bx) => ({ x: bx, y: 0 }),
    });
    expect([img.data[8], img.data[9], img.data[10], img.data[11]]).toEqual([10, 20, 30, 255]);
  });
});
