import { describe, expect, it } from "vitest";
import {
  lockedOtherPx,
  percentToPx,
  pxToDraft,
  pxToPercent,
  scaleDocToSize,
  scaleEdges,
  scaleGuides,
  scaleLayerRect,
} from "./imageSize";
import type { LayerDoc } from "./layerDoc";

function doc(w: number, h: number): LayerDoc {
  return {
    canvas: { w, h, bg: null },
    layers: [
      { id: "L1", name: "像素", url: "a", srcW: 10, srcH: 10, x: 3, y: 5, w: 4, h: 4, opacity: 1, visible: true },
      { id: "C1", kind: "curve", name: "曲线", url: "", srcW: 0, srcH: 0, x: 0, y: 0, w, h, opacity: 1, visible: true, curvePoints: [{ x: 0, y: 0 }, { x: 1, y: 1 }] },
    ],
  };
}

describe("百分比 ↔ 像素换算", () => {
  it("200% 是两倍，100% 不变", () => {
    expect(percentToPx(512, 200)).toBe(1024);
    expect(percentToPx(512, 100)).toBe(512);
  });

  it("奇数尺寸的百分比结果四舍五入到整数像素", () => {
    expect(percentToPx(1025, 50)).toBe(513); // 512.5 → 513
    expect(percentToPx(1, 10)).toBe(1); // 至少 1
  });

  it("像素 → 百分比保留一位小数", () => {
    expect(pxToPercent(512, 1024)).toBe(200);
    expect(pxToPercent(1025, 513)).toBe(50);
    expect(pxToPercent(300, 100)).toBe(33.3);
  });

  it("草稿回填：切到百分比模式时把像素换算成百分比文本", () => {
    expect(pxToDraft(1024, "percent", 512)).toBe("200");
    expect(pxToDraft(1024, "px", 512)).toBe("1024");
  });
});

describe("约束比例", () => {
  it("改宽，高按原宽高比取整", () => {
    // 原 1025×767：宽改到 512 → 高 = 512 × 767 / 1025 ≈ 383.1 → 383
    expect(lockedOtherPx("w", 512, { w: 1025, h: 767 })).toBe(383);
  });

  it("改高，宽按原宽高比取整（与改宽互逆，奇数尺寸下也稳定）", () => {
    // 高改到 383 → 宽 = 383 × 1025 / 767 ≈ 511.9 → 512
    expect(lockedOtherPx("h", 383, { w: 1025, h: 767 })).toBe(512);
  });

  it("比例锁得住整数倍：2 倍宽则高也 2 倍", () => {
    expect(lockedOtherPx("w", 200, { w: 100, h: 50 })).toBe(100);
  });
});

describe("边的等比缩放（两端各自取整）", () => {
  it("2 倍：起点与长度都翻倍", () => {
    expect(scaleEdges(3, 4, 2)).toEqual({ start: 6, length: 8 });
  });

  it("0.5 倍：两端各自取整，长度 = 两端差", () => {
    // [3, 7) × 0.5 = [1.5, 3.5) → [2, 4) → 起 2、长 2
    expect(scaleEdges(3, 4, 0.5)).toEqual({ start: 2, length: 2 });
  });

  it("长度至少为 1（极小缩放不会塌成 0）", () => {
    expect(scaleEdges(0, 1, 0.1).length).toBe(1);
  });
});

describe("图层矩形等比缩放", () => {
  it("2 倍：x/y/w/h 全部翻倍", () => {
    expect(scaleLayerRect({ x: 10, y: 20, w: 40, h: 30 }, 2, 2)).toEqual({ x: 20, y: 40, w: 80, h: 60 });
  });

  it("0.5 倍：按两端取整", () => {
    // x: [3,7)→[1.5,3.5)→[2,4)；y: [5,9)→[2.5,4.5)→[3,5)
    expect(scaleLayerRect({ x: 3, y: 5, w: 4, h: 4 }, 0.5, 0.5)).toEqual({ x: 2, y: 3, w: 2, h: 2 });
  });

  it("横纵可以不等比（独立 sx / sy）", () => {
    expect(scaleLayerRect({ x: 10, y: 10, w: 10, h: 10 }, 2, 0.5)).toEqual({ x: 20, y: 5, w: 20, h: 5 });
  });
});

describe("整份文档等比缩放", () => {
  it("画布变新尺寸；像素层矩形按比例；srcW/srcH 同步为新矩形尺寸", () => {
    const out = scaleDocToSize(doc(100, 100), 200, 200);
    expect(out.canvas).toMatchObject({ w: 200, h: 200 });
    expect(out.layers[0]).toMatchObject({ x: 6, y: 10, w: 8, h: 8, srcW: 8, srcH: 8 });
  });

  it("曲线层始终覆盖整幅新画布", () => {
    const out = scaleDocToSize(doc(100, 100), 150, 70);
    expect(out.layers[1]).toMatchObject({ x: 0, y: 0, w: 150, h: 70 });
  });

  it("奇数尺寸：1025×767 缩到 512×383，整幅图层恰好等于新画布", () => {
    const d: LayerDoc = {
      canvas: { w: 1025, h: 767, bg: null },
      layers: [{ id: "L1", name: "底", url: "a", srcW: 1025, srcH: 767, x: 0, y: 0, w: 1025, h: 767, opacity: 1, visible: true }],
    };
    const out = scaleDocToSize(d, 512, 383);
    expect(out.layers[0]).toMatchObject({ x: 0, y: 0, w: 512, h: 383, srcW: 512, srcH: 383 });
  });

  it("不改原文档", () => {
    const d = doc(100, 100);
    scaleDocToSize(d, 300, 300);
    expect(d.canvas.w).toBe(100);
    expect(d.layers[0].x).toBe(3);
  });
});

describe("参考线随画布等比缩放", () => {
  it("水平线按高度比、垂直线按宽度比", () => {
    const out = scaleGuides(
      [
        { id: "h", axis: "h", pos: 100 },
        { id: "v", axis: "v", pos: 60 },
      ],
      100,
      200,
      200,
      100
    );
    expect(out).toEqual([
      { id: "h", axis: "h", pos: 50 },
      { id: "v", axis: "v", pos: 120 },
    ]);
  });
});
