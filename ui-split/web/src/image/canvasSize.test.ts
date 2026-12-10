import { describe, expect, it } from "vitest";
import type { LayerDoc } from "./layerDoc";
import { MAX_CANVAS_SIDE } from "./layerDoc";
import {
  anchorOffset,
  canvasResizeOffset,
  CANVAS_ANCHOR_GRID,
  clampCanvasSide,
  resizeCanvasDoc,
  shiftGuides,
} from "./canvasSize";

const TL = { x: "start", y: "start" } as const;
const CENTER = { x: "center", y: "center" } as const;
const BR = { x: "end", y: "end" } as const;

function docWith(w: number, h: number): LayerDoc {
  return {
    canvas: { w, h, bg: "#ffffff" },
    layers: [
      { id: "L1", name: "底", url: "a", srcW: 10, srcH: 10, x: 0, y: 0, w: 10, h: 10, opacity: 1, visible: true },
      { id: "L2", name: "上", url: "b", srcW: 4, srcH: 4, x: 3, y: 5, w: 4, h: 4, opacity: 1, visible: true },
    ],
  };
}

describe("anchorOffset（单轴平移量）", () => {
  it("起点锚：内容不动", () => {
    expect(anchorOffset(10, 16, "start")).toBe(0);
    expect(anchorOffset(10, 7, "start")).toBe(0);
  });

  it("终点锚：整段边长差都加在前面", () => {
    expect(anchorOffset(10, 16, "end")).toBe(6);
    expect(anchorOffset(10, 7, "end")).toBe(-3);
  });

  it("居中：扩大时左右各分一半（偶数差精确）", () => {
    expect(anchorOffset(10, 16, "center")).toBe(3);
  });

  it("居中奇数差：向负方向取整（确定、不依赖舍入约定）", () => {
    // 10 → 7 缩 3：floor(-1.5) = -2（左裁 2、右裁 1）
    expect(anchorOffset(10, 7, "center")).toBe(-2);
    // 10 → 15 扩 5：floor(2.5) = 2
    expect(anchorOffset(10, 15, "center")).toBe(2);
  });
});

describe("canvasResizeOffset（二维平移）", () => {
  it("横纵分别按各自边长差计算", () => {
    expect(canvasResizeOffset({ w: 10, h: 20 }, 16, 20, BR)).toEqual({ dx: 6, dy: 0 });
    expect(canvasResizeOffset({ w: 10, h: 20 }, 10, 30, CENTER)).toEqual({ dx: 0, dy: 5 });
  });
});

describe("resizeCanvasDoc（改画布 + 锚点平移图层，不重采样）", () => {
  it("左上锚扩大：图层坐标与尺寸全部不变，只改画布", () => {
    const d = resizeCanvasDoc(docWith(10, 10), 20, 24, TL);
    expect(d.canvas.w).toBe(20);
    expect(d.canvas.h).toBe(24);
    expect(d.canvas.bg).toBe("#ffffff");
    expect(d.layers[0]).toMatchObject({ x: 0, y: 0, w: 10, h: 10 });
    expect(d.layers[1]).toMatchObject({ x: 3, y: 5, w: 4, h: 4 });
  });

  it("居中扩大：所有图层统一右移/下移半个差值，相对关系不变", () => {
    const before = docWith(10, 10);
    const d = resizeCanvasDoc(before, 16, 16, CENTER);
    expect(d.layers[0].x).toBe(3);
    expect(d.layers[0].y).toBe(3);
    expect(d.layers[1].x).toBe(6);
    expect(d.layers[1].y).toBe(8);
    // 图层之间的相对位置保持
    expect(d.layers[1].x - d.layers[0].x).toBe(before.layers[1].x - before.layers[0].x);
    expect(d.layers[1].y - d.layers[0].y).toBe(before.layers[1].y - before.layers[0].y);
  });

  it("右下锚缩小：图层左上坐标跟着内移（超出的部分落在画布外，不删图层）", () => {
    const d = resizeCanvasDoc(docWith(10, 10), 6, 6, BR);
    expect(d.canvas).toMatchObject({ w: 6, h: 6 });
    expect(d.layers).toHaveLength(2);
    expect(d.layers[0]).toMatchObject({ x: -4, y: -4, w: 10, h: 10 });
    expect(d.layers[1]).toMatchObject({ x: -1, y: 1, w: 4, h: 4 });
  });

  it("曲线层作用于整幅画布：重置为新画布整幅，不参与平移", () => {
    const doc: LayerDoc = {
      canvas: { w: 10, h: 10, bg: null },
      layers: [
        { id: "C1", kind: "curve", name: "曲线", url: "", srcW: 0, srcH: 0, x: 0, y: 0, w: 10, h: 10, opacity: 1, visible: true, curvePoints: [{ x: 0, y: 0 }, { x: 1, y: 1 }] },
      ],
    };
    const d = resizeCanvasDoc(doc, 16, 12, CENTER);
    expect(d.layers[0]).toMatchObject({ x: 0, y: 0, w: 16, h: 12 });
  });

  it("不改原文档（返回新对象）", () => {
    const before = docWith(10, 10);
    resizeCanvasDoc(before, 20, 20, CENTER);
    expect(before.canvas.w).toBe(10);
    expect(before.layers[0].x).toBe(0);
  });

  it("边长夹取到 [1, MAX]", () => {
    expect(clampCanvasSide(0)).toBe(1);
    expect(clampCanvasSide(-5)).toBe(1);
    expect(clampCanvasSide(MAX_CANVAS_SIDE + 100)).toBe(MAX_CANVAS_SIDE);
    expect(clampCanvasSide(12.6)).toBe(13);
    const d = resizeCanvasDoc(docWith(10, 10), 1e9, 0, TL);
    expect(d.canvas).toMatchObject({ w: MAX_CANVAS_SIDE, h: 1 });
  });
});

describe("shiftGuides（参考线随画布平移）", () => {
  it("水平线按 dy、垂直线按 dx 平移", () => {
    const out = shiftGuides(
      [
        { id: "a", axis: "h", pos: 4 },
        { id: "b", axis: "v", pos: 4 },
      ],
      3,
      -1,
      20,
      20
    );
    expect(out).toEqual([
      { id: "a", axis: "h", pos: 3 },
      { id: "b", axis: "v", pos: 7 },
    ]);
  });

  it("平移后落到新画布之外的参考线丢弃（水平线仍在画布内则保留）", () => {
    // dx = -5：竖线 1 → -4 出界丢弃；dy = 0：横线 9 仍在高 20 的画布内保留
    const out = shiftGuides([{ id: "a", axis: "h", pos: 9 }, { id: "b", axis: "v", pos: 1 }], -5, 0, 4, 20);
    expect(out).toEqual([{ id: "a", axis: "h", pos: 9 }]);
  });
});

describe("9 宫格锚点", () => {
  it("共 9 个位置，且包含居中", () => {
    expect(CANVAS_ANCHOR_GRID).toHaveLength(9);
    expect(CANVAS_ANCHOR_GRID).toContainEqual(CENTER);
  });
});
