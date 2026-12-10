import { describe, expect, it } from "vitest";
import { bucketFillInBuffer, wandMaskInBuffer, type WandSource } from "./magicWand";

/**
 * 魔棒核心回归：容差比的是**种子色**的最大通道差（含 alpha）；连续 = 洪填充；
 * 半透明边 = 容差边界带按接近度给部分选中率，且软边像素不再向外扩散。
 * （边缘半透明渐变不走掩码——删除时在选区外强行扩一圈单独处理，见 image/defringe。）
 */

function src(w: number, h: number, fill: (x: number, y: number) => [number, number, number, number]): WandSource {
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
  return { w, h, data };
}

describe("wandMaskInBuffer：容差与连续性", () => {
  // 左半红块、右半蓝块（4×2）
  const twoBlocks = src(4, 2, (x) => (x < 2 ? [255, 0, 0, 255] : [0, 0, 255, 255]));

  it("点红块只选中红块（连续模式不跨色）", () => {
    const m = wandMaskInBuffer(twoBlocks, 0, 0, { tolerance: 16, contiguous: true, soft: false });
    expect(m).not.toBeNull();
    expect(m?.[0]).toBe(255); // (0,0) 红
    expect(m?.[1]).toBe(255); // (1,0) 红
    expect(m?.[2]).toBe(0); // (2,0) 蓝
    expect(m?.[6]).toBe(0); // (2,1) 蓝
  });

  it("关掉连续：全图相似像素都选上", () => {
    const m = wandMaskInBuffer(twoBlocks, 0, 0, { tolerance: 16, contiguous: false, soft: false });
    expect(m?.[0]).toBe(255);
    expect(m?.[2]).toBe(0); // 蓝色仍不相似
  });

  it("容差内相近色并入：梯度图低容差只取局部、高容差全选", () => {
    const grad = src(4, 1, (x) => [100 + x * 10, 0, 0, 255]);
    const tight = wandMaskInBuffer(grad, 0, 0, { tolerance: 12, contiguous: true, soft: false });
    expect(tight?.slice(0, 4)).toEqual(new Uint8Array([255, 255, 0, 0]));
    const loose = wandMaskInBuffer(grad, 0, 0, { tolerance: 40, contiguous: true, soft: false });
    expect(loose?.slice(0, 4)).toEqual(new Uint8Array([255, 255, 255, 255]));
  });

  it("容差 0 = 只选一模一样的颜色", () => {
    const m = wandMaskInBuffer(twoBlocks, 0, 0, { tolerance: 0, contiguous: true, soft: false });
    expect(m?.[0]).toBe(255);
    expect(m?.[2]).toBe(0);
  });
});

describe("wandMaskInBuffer：alpha 参与比较", () => {
  // 同 RGB，一半半透明（alpha 128）
  const halfAlpha = src(2, 1, (x) => (x === 0 ? [255, 255, 255, 255] : [255, 255, 255, 128]));

  it("透明差距大不算同类（容差 16）", () => {
    const m = wandMaskInBuffer(halfAlpha, 0, 0, { tolerance: 16, contiguous: true, soft: false });
    expect(m?.[0]).toBe(255);
    expect(m?.[1]).toBe(0);
  });

  it("高容差把半透明并进来", () => {
    const m = wandMaskInBuffer(halfAlpha, 0, 0, { tolerance: 200, contiguous: true, soft: false });
    expect(m?.[1]).toBe(255);
  });
});

describe("wandMaskInBuffer：半透明软边", () => {
  // 种子 0 号纯红，向右逐像素远离：距离 0,10,20,30（容差 20，软边）
  const ramp = src(4, 1, (x) => [Math.min(255, 200 + x * 10), 0, 0, 255]);

  it("≤70% 容差全选、边界带部分选中率、超出为 0", () => {
    const m = wandMaskInBuffer(ramp, 0, 0, { tolerance: 20, contiguous: true, soft: true });
    expect(m?.[0]).toBe(255); // 距离 0
    expect(m?.[1]).toBe(255); // 距离 10 ≤ 14
    const edge = m?.[2] ?? 0; // 距离 20 = 容差线 → 0；介于 14..20 之间线性
    expect(edge).toBeGreaterThanOrEqual(0);
    expect(edge).toBeLessThan(255);
    expect(m?.[3]).toBe(0); // 距离 30 > 容差
  });

  it("软边带止于容差线：距离超容差的像素不因邻居在软边带而被选中", () => {
    // 距离 0, 18, 19, 40：18/19 在软边带内，40 超出容差
    const s: WandSource = {
      w: 4,
      h: 1,
      data: new Uint8ClampedArray([200, 0, 0, 255, 218, 0, 0, 255, 219, 0, 0, 255, 240, 0, 0, 255]),
    };
    const m = wandMaskInBuffer(s, 0, 0, { tolerance: 20, contiguous: true, soft: true });
    expect(m?.[0]).toBe(255);
    expect(m?.[1]).toBeGreaterThan(0);
    expect(m?.[3]).toBe(0);
  });

  it("硬边模式同样的图全部是 255/0 两值", () => {
    const m = wandMaskInBuffer(ramp, 0, 0, { tolerance: 20, contiguous: true, soft: false });
    for (const v of m ?? []) expect([0, 255]).toContain(v);
  });
});

describe("wandMaskInBuffer：种子出界", () => {
  it("返回 null（调用方给提示）", () => {
    const s = src(2, 2, () => [255, 0, 0, 255]);
    expect(wandMaskInBuffer(s, 5, 5, { tolerance: 32, contiguous: true, soft: false })).toBeNull();
    expect(wandMaskInBuffer(s, -1, 0, { tolerance: 32, contiguous: true, soft: false })).toBeNull();
  });
});

describe("bucketFillInBuffer：油漆桶", () => {
  // 左半红块、右半蓝块
  const twoBlocks = src(4, 2, (x) => (x < 2 ? [255, 0, 0, 255] : [0, 0, 255, 255]));

  it("点红块只收红块像素（连通+容差同魔棒）", () => {
    const fills = bucketFillInBuffer(twoBlocks, 0, 0, 16, null);
    expect(fills).toHaveLength(4); // 2×2 红块
    expect(fills.every((f) => f.a === 1)).toBe(true);
    expect(fills.map((f) => f.x).sort()).toEqual([0, 0, 1, 1]);
  });

  it("掩码限制：掩码外的相似像素不收，掩码内按率给覆盖率", () => {
    // 4×1 全红；掩码只全选第 0 列、半选第 1 列
    const red = src(4, 1, () => [255, 0, 0, 255]);
    const mask = { w: 4, h: 1, data: new Uint8Array([255, 128, 0, 0]) };
    const fills = bucketFillInBuffer(red, 0, 0, 16, {
      mask,
      bufferToCanvasX: (bx) => bx,
      bufferToCanvasY: (by) => by,
    });
    expect(fills).toEqual([
      { x: 0, y: 0, a: 1 },
      { x: 1, y: 0, a: 128 / 255 },
    ]);
  });

  it("种子出界 → 空列表", () => {
    expect(bucketFillInBuffer(twoBlocks, 9, 9, 16, null)).toEqual([]);
  });
});
