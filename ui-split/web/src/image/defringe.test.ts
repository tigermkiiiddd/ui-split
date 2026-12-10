import { describe, expect, it } from "vitest";
import { DEFRINGE_BAND_PX, defringeBand, defringeBandGrid, featherRingAlpha } from "./defringe";

/** 构造 rect.w×rect.h 的 RGBA 缓冲。px(r,g,b,a)。 */
function buf(w: number, h: number, fill: (x: number, y: number) => [number, number, number, number]): Uint8ClampedArray {
  const data = new Uint8ClampedArray(w * h * 4);
  for (let y = 0; y < h; y += 1) {
    for (let x = 0; x < w; x += 1) {
      const [r, g, b, a] = fill(x, y);
      const i = (y * w + x) * 4;
      data[i] = r;
      data[i + 1] = g;
      data[i + 2] = b;
      data[i + 3] = a;
    }
  }
  return data;
}

function pxAt(data: Uint8ClampedArray, w: number, x: number, y: number) {
  const i = (y * w + x) * 4;
  return [data[i], data[i + 1], data[i + 2], data[i + 3]] as const;
}

describe("defringeBand 去污染重着色", () => {
  it("半透明染色像素被重着色为邻近不透明主体色，alpha 不动", () => {
    // 主体绿色（α=255）在左侧，右边一枚被旧底色污染的半透明像素（α=128，RGB 混了蓝底）
    const data = buf(3, 1, (x) => (x === 0 ? [0, 200, 80, 255] : x === 1 ? [10, 20, 220, 128] : [0, 0, 0, 0]));
    const band = new Uint8Array([0, 1, 0]);
    defringeBand(data, 3, 1, band, { x: 0, y: 0, w: 3, h: 1 });
    const [r, g, b, a] = pxAt(data, 3, 1, 0);
    // 唯一 6 步内可及的不透明像素 = (0,0) 绿色 → RGB 重着色为它，alpha 保持 128
    expect([r, g, b]).toEqual([0, 200, 80]);
    expect(a).toBe(128);
  });

  it("不透明像素与全透明像素不参与重着色", () => {
    const data = buf(3, 1, (x) => (x === 0 ? [0, 200, 80, 255] : x === 1 ? [10, 20, 220, 255] : [10, 20, 220, 0]));
    const band = new Uint8Array([1, 1, 1]);
    defringeBand(data, 3, 1, band, { x: 0, y: 0, w: 3, h: 1 });
    // α=255：原样；α=0：颜色无意义但不在重着色区间
    expect(pxAt(data, 3, 0, 0)).toEqual([0, 200, 80, 255]);
    expect(pxAt(data, 3, 1, 0)).toEqual([10, 20, 220, 255]);
    expect(pxAt(data, 3, 2, 0)[3]).toBe(0);
  });

  it("8 方向取均值；6 步外的不透明像素不算", () => {
    // 横向：x=0 主体绿，x=1..6 全透明，x=7 半透明染色 → 距离 7 > 6 步，搜不到 → 保持原色
    const data = buf(8, 1, (x) => (x === 0 ? [0, 200, 80, 255] : x === 7 ? [10, 20, 220, 128] : [0, 0, 0, 0]));
    const band = new Uint8Array(8);
    band[7] = 1;
    defringeBand(data, 8, 1, band, { x: 0, y: 0, w: 8, h: 1 });
    expect(pxAt(data, 8, 7, 0)).toEqual([10, 20, 220, 128]);

    // 两侧各有一枚不同色的不透明主体 → 均值
    const data2 = buf(3, 1, (x) => (x === 0 ? [0, 0, 0, 255] : x === 1 ? [100, 100, 100, 64] : [200, 200, 200, 255]));
    const band2 = new Uint8Array([0, 1, 0]);
    defringeBand(data2, 3, 1, band2, { x: 0, y: 0, w: 3, h: 1 });
    expect(pxAt(data2, 3, 1, 0)).toEqual([100, 100, 100, 64]);
  });

  it("band 外的半透明像素一律不碰", () => {
    const data = buf(2, 1, () => [10, 20, 220, 128]);
    const band = new Uint8Array([0, 0]);
    defringeBand(data, 2, 1, band, { x: 0, y: 0, w: 2, h: 1 });
    expect(pxAt(data, 2, 0, 0)).toEqual([10, 20, 220, 128]);
    expect(pxAt(data, 2, 1, 0)).toEqual([10, 20, 220, 128]);
  });
});

describe("defringeBandGrid 外扩圈 = 选区外贴边一圈（不含选区本身）", () => {
  it("选区外 1px 入圈；选区像素与更远的不入", () => {
    const rect = { w: 6, h: 1 };
    const sel = new Uint8Array([1, 0, 0, 0, 0, 0]);
    const band = defringeBandGrid(sel, rect);
    expect([...band]).toEqual([0, 1, 0, 0, 0, 0]); // 只有 x1（选区外贴边）；x2 距离 2 不入
    expect(DEFRINGE_BAND_PX).toBe(1);
  });

  it("软边带（rate>0）也算选区，圈从它外面起", () => {
    const sel = new Uint8Array([1, 1, 0]);
    const band = defringeBandGrid(sel, { w: 3, h: 1 });
    expect([...band]).toEqual([0, 0, 1]);
  });
});

describe("featherRingAlpha 外扩圈压 alpha（掺背景越多越透明）", () => {
  it("前景占比 t = |P−B|/|F−B|，alpha ×= t", () => {
    // 布局（1 行）：x0 已删空（背景），x1 圈像素 P=灰（B 黑→F 白的中点），x2.. 前景白不透明
    const data = new Uint8ClampedArray([
      0, 0, 0, 0,
      100, 100, 100, 255,
      200, 200, 200, 255,
      200, 200, 200, 255,
    ]);
    const ring = new Uint8Array([0, 1, 0, 0]);
    featherRingAlpha(data, 4, 1, ring, { x: 0, y: 0, w: 4, h: 1 }, { r: 0, g: 0, b: 0 });
    // t = 100/200 = 0.5 → alpha 255 → 128；RGB 不动（洗色归 defringeBand）
    expect([data[4], data[5], data[6], data[7]]).toEqual([100, 100, 100, 128]);
    expect(data[11]).toBe(255); // 前景不动
  });

  it("纯前景色（t≥1）与已透明像素不动", () => {
    const data = new Uint8ClampedArray([
      0, 0, 0, 0,
      200, 200, 200, 255, // 圈像素 = 纯前景色 → t=1
      200, 200, 200, 255, // 前景（不透明，非圈）
      0, 0, 0, 0, // 圈内已透明 → 不动
    ]);
    const ring = new Uint8Array([0, 1, 0, 1]);
    featherRingAlpha(data, 4, 1, ring, { x: 0, y: 0, w: 4, h: 1 }, { r: 0, g: 0, b: 0 });
    expect(data[7]).toBe(255);
    expect(data[15]).toBe(0);
  });

  it("周围 6 步内没有不透明前景：保持原样不瞎猜", () => {
    // 1×9 全透明，仅 x4 是圈像素（α=128）：左右 6 步内无不透明像素
    const data = new Uint8ClampedArray(9 * 4);
    data[4 * 4 + 0] = 50;
    data[4 * 4 + 1] = 50;
    data[4 * 4 + 2] = 50;
    data[4 * 4 + 3] = 128;
    const ring = new Uint8Array(9);
    ring[4] = 1;
    featherRingAlpha(data, 9, 1, ring, { x: 0, y: 0, w: 9, h: 1 }, { r: 0, g: 0, b: 0 });
    expect(data[4 * 4 + 3]).toBe(128);
  });

  it("前景色与背景色相同（dF=0）：解混无意义，保持原样", () => {
    const data = new Uint8ClampedArray([0, 0, 0, 0, 0, 0, 0, 255, 0, 0, 0, 255]);
    const ring = new Uint8Array([0, 1, 0]);
    featherRingAlpha(data, 3, 1, ring, { x: 0, y: 0, w: 3, h: 1 }, { r: 0, g: 0, b: 0 });
    expect(data[7]).toBe(255);
  });
});
