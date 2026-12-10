import { describe, expect, it } from "vitest";
import {
  applyCurveToImageData,
  buildCurveLut,
  identityCurvePoints,
  isIdentityLut,
  sanitizeCurvePoints,
  sampleCurveY,
} from "./curves";

/**
 * 曲线调整的回归：LUT 单调不减、端点钳制、恒等曲线零损——任何一条破掉，
 * 用户拉曲线就会得到"高光反而变灰/输出越界"的鬼画面。
 */

describe("sanitizeCurvePoints 清洗控制点", () => {
  it("按 x 升序、钳进 0..1", () => {
    const out = sanitizeCurvePoints([
      { x: 0.8, y: 1.5 },
      { x: 0.2, y: -0.3 },
    ]);
    expect(out).toHaveLength(2);
    expect(out[0].x).toBeLessThan(out[1].x);
    expect(out[0].y).toBe(0);
    expect(out[1].y).toBe(1);
  });

  it("少于两点回退恒等曲线", () => {
    expect(sanitizeCurvePoints([{ x: 0.5, y: 0.5 }])).toEqual([
      { x: 0, y: 0 },
      { x: 1, y: 1 },
    ]);
  });
});

describe("buildCurveLut", () => {
  it("恒等曲线 → LUT 全等（isIdentityLut 为真）", () => {
    const lut = buildCurveLut(identityCurvePoints());
    expect(isIdentityLut(lut)).toBe(true);
    for (let v = 0; v < 256; v += 1) expect(lut[v]).toBe(v);
  });

  it("LUT 单调不减（拉陡 S 曲线也不过冲回退）", () => {
    const lut = buildCurveLut([
      { x: 0, y: 0 },
      { x: 0.25, y: 0.7 },
      { x: 0.5, y: 0.75 },
      { x: 0.75, y: 0.8 },
      { x: 1, y: 1 },
    ]);
    for (let v = 1; v < 256; v += 1) {
      expect(lut[v]).toBeGreaterThanOrEqual(lut[v - 1]);
    }
  });

  it("端点钳制：0→0、255→255，中间提亮曲线整体高于恒等", () => {
    const lut = buildCurveLut([
      { x: 0, y: 0 },
      { x: 0.5, y: 0.7 },
      { x: 1, y: 1 },
    ]);
    expect(lut[0]).toBe(0);
    expect(lut[255]).toBe(255);
    expect(lut[128]).toBeGreaterThan(128);
  });

  it("压暗曲线整体低于恒等", () => {
    const y = sampleCurveY(
      [
        { x: 0, y: 0 },
        { x: 0.5, y: 0.3 },
        { x: 1, y: 1 },
      ],
      0.5
    );
    expect(y).toBeLessThan(0.5);
  });
});

describe("applyCurveToImageData", () => {
  it("RGB 三通道查表、alpha 不动", () => {
    const lut = new Uint8Array(256).map((_, v) => Math.min(255, v + 10));
    const data = new Uint8ClampedArray([100, 0, 255, 200, 50, 60, 70, 0]);
    applyCurveToImageData({ data }, lut);
    expect(Array.from(data)).toEqual([110, 10, 255, 200, 60, 70, 80, 0]);
  });
});
