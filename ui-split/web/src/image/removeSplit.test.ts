import { describe, expect, it } from "vitest";
import { expandCropBox } from "./removeSplit";

describe("expandCropBox 蒙版外扩裁剪框（照插件 GH_MaskCropV2）", () => {
  it("居中框按短边 × (倍数-1) 向四周外扩，浮点与 Python int() 逐位一致", () => {
    // short=100，1.4-1.0=0.3999999999999999 → trunc(39.99…)=39
    expect(expandCropBox({ x: 100, y: 100, w: 100, h: 200 }, 1000, 1000, 1.4)).toEqual({
      x: 61,
      y: 61,
      w: 178,
      h: 278,
    });
  });

  it("贴边时夹紧到图像边界内（左/上不越界）", () => {
    // short=100，factor 2 → e=100；上边距 5、左边距 10 → 只外扩到边
    expect(expandCropBox({ x: 10, y: 5, w: 100, h: 100 }, 1000, 1000, 2)).toEqual({
      x: 0,
      y: 0,
      w: 100 + 10 + 100,
      h: 100 + 5 + 100,
    });
  });

  it("倍数为 1 时原框不变", () => {
    expect(expandCropBox({ x: 10, y: 5, w: 100, h: 100 }, 1000, 1000, 1)).toEqual({ x: 10, y: 5, w: 100, h: 100 });
  });

  it("右/下贴图像边界时同样夹紧", () => {
    // 框右缘 = 10+100-1 = 109，右侧剩 200-109-1 = 90；e=trunc(100*1)=100 → right=90
    expect(expandCropBox({ x: 10, y: 10, w: 100, h: 100 }, 200, 200, 2)).toEqual({
      x: 0,
      y: 0,
      w: 100 + 10 + 90,
      h: 100 + 10 + 90,
    });
  });

  // 与 backend tests/ModelScopeSplitProviderTest.cs 的 ExpandMask 用例逐条同数（两端都钉死同一公式）。
  it("拆层框 123×124 @(840,1757) 倍数 1.2 → e=24 四边外扩", () => {
    expect(expandCropBox({ x: 840, y: 1757, w: 123, h: 124 }, 1152, 2048, 1.2)).toEqual({
      x: 816,
      y: 1733,
      w: 171,
      h: 172,
    });
  });

  it("拆层框 163×164 @(820,1737) 倍数 1.2 → e=32", () => {
    expect(expandCropBox({ x: 820, y: 1737, w: 163, h: 164 }, 1152, 2048, 1.2)).toEqual({
      x: 788,
      y: 1705,
      w: 227,
      h: 228,
    });
  });

  it("左上贴边 100×100 倍数 1.2 → 浮点 19.999…96 截断为 19，只夹住贴边的一侧", () => {
    expect(expandCropBox({ x: 0, y: 0, w: 100, h: 100 }, 1152, 2048, 1.2)).toEqual({
      x: 0,
      y: 0,
      w: 119,
      h: 119,
    });
  });

  it("右下逐边夹紧 40×40 @(1100,2000) 倍数 1.5 → e=20，右侧只剩 12、下侧只剩 8", () => {
    expect(expandCropBox({ x: 1100, y: 2000, w: 40, h: 40 }, 1152, 2048, 1.5)).toEqual({
      x: 1080,
      y: 1980,
      w: 72,
      h: 68,
    });
  });
});
