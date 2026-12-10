import { describe, expect, it } from "vitest";
import { brushTipAlpha } from "./pencil";
import { makeMask, type EditorSelection } from "./selection";
import { roundStampBufferRect, roundTipCanvasRect, stampRoundInto } from "./brushStamp";

/**
 * 圆刷盖章的纯几何与合成回归。画布坐标 ↔ 图层缓冲坐标的换算错了不报错，
 * 只表现为"粗细不对 / 选区没限定住 / 笔迹画到了选区外"——所以全部钉在单测里。
 * 纯 Uint8ClampedArray，不需要 canvas。
 */

const LAYER = { x: 0, y: 0, w: 100, h: 100 };

/** touched 区域的 RGBA（全透明起步，模拟草稿层）。 */
function emptyData(w: number, h: number): Uint8ClampedArray {
  return new Uint8ClampedArray(w * h * 4);
}

function alphaAt(data: Uint8ClampedArray, w: number, px: number, py: number): number {
  return data[(py * w + px) * 4 + 3];
}

describe("roundTipCanvasRect：笔尖外接方形（画布坐标）", () => {
  it("整数直径：以圆心为中心取方形", () => {
    expect(roundTipCanvasRect(50, 50, 10)).toEqual({ x: 45, y: 45, w: 10, h: 10 });
  });

  it("直径非法（<1）夹到 1", () => {
    expect(roundTipCanvasRect(10, 10, 0)).toEqual({ x: 10, y: 10, w: 1, h: 1 });
  });
});

describe("roundStampBufferRect：笔尖 → 缓冲矩形（向外取整 + 比例换算）", () => {
  it("1:1 缓冲：与笔尖画布矩形相同", () => {
    expect(roundStampBufferRect(LAYER, { w: 100, h: 100 }, 50, 50, 10)).toEqual({ x: 45, y: 45, w: 10, h: 10 });
  });

  it("缓冲是图层 2 倍：尺寸也翻倍", () => {
    expect(roundStampBufferRect(LAYER, { w: 200, h: 200 }, 50, 50, 10)).toEqual({ x: 90, y: 90, w: 20, h: 20 });
  });

  it("缓冲是图层一半：尺寸减半（取一个边界对齐的圆心，避开 .5 边界）", () => {
    expect(roundStampBufferRect(LAYER, { w: 50, h: 50 }, 49, 49, 10)).toEqual({ x: 22, y: 22, w: 5, h: 5 });
  });

  it("非等比缓冲（200×100）：宽高各按自己的比例换算", () => {
    expect(roundStampBufferRect(LAYER, { w: 200, h: 100 }, 50, 50, 10)).toEqual({ x: 90, y: 45, w: 20, h: 10 });
  });

  it("笔尖完全在层外 → null", () => {
    expect(roundStampBufferRect(LAYER, { w: 100, h: 100 }, -50, -50, 10)).toBeNull();
  });
});

describe("stampRoundInto：圆刷盖一枚到草稿层", () => {
  it("1:1 无选区：alpha 逐像素等于笔尖剖面", () => {
    const touched = { x: 45, y: 45, w: 10, h: 10 };
    const data = emptyData(10, 10);
    stampRoundInto({
      data, touched, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: { r: 255, g: 0, b: 0 }, selection: null,
    });
    const profile = brushTipAlpha(10, 1);
    for (let py = 0; py < 10; py += 1) {
      for (let px = 0; px < 10; px += 1) {
        expect(alphaAt(data, 10, px, py)).toBe(profile[py * 10 + px]);
      }
    }
  });

  it("缓冲是图层 2 倍：同一支笔中间一行有 alpha 的列数是 1:1 时的 2 倍", () => {
    const d1 = emptyData(10, 10);
    stampRoundInto({
      data: d1, touched: { x: 45, y: 45, w: 10, h: 10 }, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: null, selection: null,
    });
    const t2 = roundStampBufferRect(LAYER, { w: 200, h: 200 }, 50, 50, 10);
    expect(t2).not.toBeNull();
    const touched2 = t2!;
    const d2 = emptyData(touched2.w, touched2.h);
    stampRoundInto({
      data: d2, touched: touched2, layer: LAYER, buf: { w: 200, h: 200 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: null, selection: null,
    });
    const count = (data: Uint8ClampedArray, w: number, row: number) => {
      let n = 0;
      for (let px = 0; px < w; px += 1) if (alphaAt(data, w, px, row) > 0) n += 1;
      return n;
    };
    const oneToOne = count(d1, 10, 5);
    const twice = count(d2, touched2.w, 10);
    expect(oneToOne).toBeGreaterThan(0);
    expect(twice).toBe(oneToOne * 2);
  });

  it("图层有偏移：touched 随图层平移，笔迹仍落在圆心处", () => {
    const layer = { x: 30, y: 20, w: 100, h: 100 };
    const touched = roundStampBufferRect(layer, { w: 100, h: 100 }, 80, 70, 10);
    expect(touched).toEqual({ x: 45, y: 45, w: 10, h: 10 });
    const data = emptyData(10, 10);
    stampRoundInto({
      data, touched: touched!, layer, buf: { w: 100, h: 100 },
      cx: 80, cy: 70, size: 10, hardness: 1, color: null, selection: null,
    });
    const profile = brushTipAlpha(10, 1);
    expect(alphaAt(data, 10, 5, 5)).toBe(profile[5 * 10 + 5]);
  });

  it("矩形选区：只盖住选区内的左半，右半 alpha 保持 0", () => {
    const touched = { x: 45, y: 45, w: 10, h: 10 };
    const data = emptyData(10, 10);
    const selection: EditorSelection = { kind: "rect", rect: { x: 0, y: 0, w: 50, h: 100 } };
    stampRoundInto({
      data, touched, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: null, selection,
    });
    const profile = brushTipAlpha(10, 1);
    for (let py = 0; py < 10; py += 1) {
      for (let px = 0; px < 10; px += 1) {
        if (px <= 4) expect(alphaAt(data, 10, px, py)).toBe(profile[py * 10 + px]);
        else expect(alphaAt(data, 10, px, py)).toBe(0);
      }
    }
  });

  it("掩码选区 + 2 倍缓冲：只画掩码选中的画布区域（x<50），缓冲 x>=100 不被画", () => {
    const touched = roundStampBufferRect(LAYER, { w: 200, h: 200 }, 50, 50, 10)!;
    const data = emptyData(touched.w, touched.h);
    const mask = makeMask(100, 100);
    for (let y = 0; y < 100; y += 1) for (let x = 0; x < 50; x += 1) mask.data[y * 100 + x] = 255;
    stampRoundInto({
      data, touched, layer: LAYER, buf: { w: 200, h: 200 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: null, selection: { kind: "mask", mask },
    });
    let leftSum = 0;
    for (let py = 0; py < touched.h; py += 1) {
      for (let px = 0; px < touched.w; px += 1) {
        const bufX = touched.x + px;
        const a = alphaAt(data, touched.w, px, py);
        if (bufX >= 100) expect(a).toBe(0);
        else leftSum += a;
      }
    }
    expect(leftSum).toBeGreaterThan(0);
  });

  it("半透明掩码（128）：写入 alpha ≈ 剖面 × 128/255", () => {
    const touched = { x: 45, y: 45, w: 10, h: 10 };
    const data = emptyData(10, 10);
    const mask = makeMask(100, 100);
    mask.data.fill(128);
    stampRoundInto({
      data, touched, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: null, selection: { kind: "mask", mask },
    });
    const profile = brushTipAlpha(10, 1);
    for (let py = 0; py < 10; py += 1) {
      for (let px = 0; px < 10; px += 1) {
        expect(Math.abs(alphaAt(data, 10, px, py) - profile[py * 10 + px] * (128 / 255))).toBeLessThanOrEqual(1);
      }
    }
    expect(alphaAt(data, 10, 4, 4)).toBeGreaterThan(0);
    expect(alphaAt(data, 10, 4, 4)).toBeLessThan(128 + 1);
  });

  it("橡皮（color=null）：rgb 不动，只写 alpha", () => {
    const touched = { x: 45, y: 45, w: 10, h: 10 };
    const data = emptyData(10, 10);
    for (let i = 0; i < data.length; i += 4) {
      data[i] = 10;
      data[i + 1] = 20;
      data[i + 2] = 30;
    }
    stampRoundInto({
      data, touched, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: null, selection: null,
    });
    const profile = brushTipAlpha(10, 1);
    for (let py = 0; py < 10; py += 1) {
      for (let px = 0; px < 10; px += 1) {
        const i = (py * 10 + px) * 4;
        expect(data[i]).toBe(10);
        expect(data[i + 1]).toBe(20);
        expect(data[i + 2]).toBe(30);
        expect(data[i + 3]).toBe(profile[py * 10 + px]);
      }
    }
  });

  it("画笔（color 非 null）：alpha 不为 0 的像素写入笔尖色", () => {
    const touched = { x: 45, y: 45, w: 10, h: 10 };
    const data = emptyData(10, 10);
    stampRoundInto({
      data, touched, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 1, color: { r: 255, g: 0, b: 0 }, selection: null,
    });
    const i = (5 * 10 + 5) * 4;
    expect(data[i]).toBe(255);
    expect(data[i + 1]).toBe(0);
    expect(data[i + 2]).toBe(0);
    expect(data[i + 3]).toBeGreaterThan(0);
  });

  it("同一位置盖两次：结果与盖一次相同（max 合成，不叠加加深）", () => {
    const touched = { x: 45, y: 45, w: 10, h: 10 };
    const args = {
      touched, layer: LAYER, buf: { w: 100, h: 100 },
      cx: 50, cy: 50, size: 10, hardness: 0.5, color: { r: 0, g: 0, b: 255 }, selection: null,
    };
    const once = emptyData(10, 10);
    stampRoundInto({ data: once, ...args });
    const twice = emptyData(10, 10);
    stampRoundInto({ data: twice, ...args });
    stampRoundInto({ data: twice, ...args });
    expect(Array.from(twice)).toEqual(Array.from(once));
  });
});
