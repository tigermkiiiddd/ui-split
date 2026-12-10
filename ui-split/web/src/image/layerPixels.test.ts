import { describe, expect, it } from "vitest";
import {
  bufferRectToCanvasRect,
  canvasRectToBufferRect,
  clampRect,
  intersectRect,
  normalizeDragRect,
  pastePlacement,
  type Rect,
  rectContains,
  rectEmpty,
  roundRectInts,
  canvasSnapTargets,
  contentBoxOnCanvas,
  layerSnapTargets,
  mergeSnapTargets,
  opaqueBounds,
  snapEdgesForHandle,
  snapPointToTargets,
  snapRectToGuides,
  unionRect,
} from "./layerPixels";

describe("roundRectInts：手势里的浮点矩形落进文档前取整（防层漂出整数像素）", () => {
  it("四个量都取整", () => {
    expect(roundRectInts({ x: 10.4, y: -3.6, w: 99.5, h: 8.2 })).toEqual({ x: 10, y: -4, w: 100, h: 8 });
  });
  it("已是整数 → 原样", () => {
    const r = { x: 3, y: 4, w: 5, h: 6 };
    expect(roundRectInts(r)).toEqual(r);
  });
});

/**
 * 像素编辑的坐标换算回归。
 *
 * 这里错一处，表现是"选中了一块、操作却改了别的地方"或"点了没反应"——都不报错。
 * 所以每个换算都要有正反两向的用例，含缩放过的图层（缓冲像素数 ≠ 画布尺寸）。
 */

const buf = { w: 400, h: 300 };

describe("矩形几何", () => {
  it("任意方向拖拽都规整成正矩形", () => {
    expect(normalizeDragRect(10, 20, 60, 80)).toEqual({ x: 10, y: 20, w: 50, h: 60 });
    expect(normalizeDragRect(60, 80, 10, 20)).toEqual({ x: 10, y: 20, w: 50, h: 60 });
    expect(normalizeDragRect(50, 50, 10, 90)).toEqual({ x: 10, y: 50, w: 40, h: 40 });
  });

  it("rectEmpty / rectContains 边界即内侧", () => {
    expect(rectEmpty({ x: 0, y: 0, w: 0, h: 10 })).toBe(true);
    const r = { x: 10, y: 10, w: 20, h: 20 };
    expect(rectContains(r, 10, 10)).toBe(true);
    expect(rectContains(r, 30, 30)).toBe(true);
    expect(rectContains(r, 9, 15)).toBe(false);
    expect(rectContains(r, 31, 15)).toBe(false);
  });

  it("union / intersect 与空集", () => {
    const a = { x: 0, y: 0, w: 10, h: 10 };
    const b = { x: 20, y: 5, w: 10, h: 10 };
    expect(unionRect(a, b)).toEqual({ x: 0, y: 0, w: 30, h: 15 });
    expect(intersectRect(a, b)).toBeNull();
    expect(intersectRect(a, { x: 5, y: 5, w: 10, h: 10 })).toEqual({ x: 5, y: 5, w: 5, h: 5 });
  });

  it("clampRect 夹进边界；夹完为空返回 null", () => {
    expect(clampRect({ x: -10, y: -10, w: 40, h: 40 }, { w: 100, h: 100 })).toEqual({ x: 0, y: 0, w: 30, h: 30 });
    expect(clampRect({ x: 150, y: 0, w: 10, h: 10 }, { w: 100, h: 100 })).toBeNull();
    expect(clampRect({ x: 0, y: 0, w: 0, h: 10 }, { w: 100, h: 100 })).toBeNull();
  });
});

describe("画布 ↔ 图层缓冲（1:1 图层）", () => {
  const box = { x: 50, y: 30, w: 400, h: 300 };

  it("去掉图层偏移", () => {
    expect(canvasRectToBufferRect(box, buf, { x: 60, y: 40, w: 20, h: 20 })).toEqual({
      x: 10,
      y: 10,
      w: 20,
      h: 20,
    });
  });

  it("选区跑到图层外 → 夹到相交部分；完全不相交 → null", () => {
    expect(canvasRectToBufferRect(box, buf, { x: 40, y: 20, w: 20, h: 20 })).toEqual({
      x: 0,
      y: 0,
      w: 10,
      h: 10,
    });
    expect(canvasRectToBufferRect(box, buf, { x: 0, y: 0, w: 10, h: 10 })).toBeNull();
  });

  it("反向换算回到画布坐标", () => {
    const back = bufferRectToCanvasRect(box, buf, { x: 10, y: 10, w: 20, h: 20 });
    expect(back).toEqual({ x: 60, y: 40, w: 20, h: 20 });
  });
});

describe("画布 ↔ 图层缓冲（缩放过的图层）", () => {
  // 缓冲 400×300 被拉到画布上 200×150（缩了一半）
  const box = { x: 0, y: 0, w: 200, h: 150 };

  it("缓冲矩形按比例放大到画布坐标", () => {
    expect(bufferRectToCanvasRect(box, buf, { x: 10, y: 10, w: 20, h: 20 })).toEqual({
      x: 5,
      y: 5,
      w: 10,
      h: 10,
    });
  });

  it("画布矩形按比例缩回缓冲，并向外取整覆盖整块视觉区域", () => {
    // 画布上选 (5,5)-(15,15) 共 10×10 → 缓冲 20×20
    expect(canvasRectToBufferRect(box, buf, { x: 5, y: 5, w: 10, h: 10 })).toEqual({
      x: 10,
      y: 10,
      w: 20,
      h: 20,
    });
    // 非整数倍：向外取整，宁可多覆盖一点也不能漏边
    const odd = canvasRectToBufferRect({ x: 0, y: 0, w: 3, h: 3 }, { w: 10, h: 10 }, { x: 1, y: 1, w: 1, h: 1 });
    expect(odd).toEqual({ x: 3, y: 3, w: 4, h: 4 }); // 1/3 → 缓冲 3.33；右下图 6.67 → 7
  });

  it("正反往返在同一块区域内一致", () => {
    const canvasRect = { x: 40, y: 30, w: 60, h: 45 };
    const bufRect = canvasRectToBufferRect(box, buf, canvasRect)!;
    const back = bufferRectToCanvasRect(box, buf, bufRect);
    expect(back).toEqual(canvasRect);
  });
});

describe("pastePlacement（粘贴/取图的落点）", () => {
  const canvas = { w: 800, h: 600 };

  it("画布装得下：原像素居中", () => {
    expect(pastePlacement({ w: 200, h: 100 }, canvas)).toEqual({ x: 300, y: 250, w: 200, h: 100 });
  });

  it("**装不下也是原像素**（绝不缩放）——超出画布是合法的，用户自己拖", () => {
    // 1600×400 进 800×600：保持 1600×400，居中摆着，左右各超出 400
    const r = pastePlacement({ w: 1600, h: 400 }, canvas);
    expect(r).toEqual({ x: -400, y: 100, w: 1600, h: 400 });
    // 缩过一次就重采样一次、丢真像素——这条就是钉"没缩"
    expect(r.w).toBe(1600);
    expect(r.h).toBe(400);
  });

  it("内容远大于画布也不缩（只是超出得更多）", () => {
    const r = pastePlacement({ w: 3000, h: 3000 }, { w: 300, h: 900 });
    expect(r).toEqual({ x: -1350, y: -1050, w: 3000, h: 3000 });
  });

  it("**与选区无关**：签名里根本没有选区（这本身就是口径）", () => {
    // 同一内容在同一画布上，无论编辑器当时有没有选区、选区多大，落点都必须一样
    const a = pastePlacement({ w: 200, h: 100 }, canvas);
    const b = pastePlacement({ w: 200, h: 100 }, canvas);
    expect(a).toEqual(b);
  });

  it("退化尺寸不产出 0 宽高", () => {
    const r = pastePlacement({ w: 0, h: 0 }, canvas);
    expect(r.w).toBeGreaterThanOrEqual(1);
    expect(r.h).toBeGreaterThanOrEqual(1);
  });
});

describe("snapRectToGuides（画布边缘吸附）", () => {
  const canvas = { w: 1000, h: 800 };
  const snapRectToCanvas = (rect: Rect, c: { w: number; h: number }, tol: number) =>
    snapRectToGuides(rect, canvasSnapTargets(c), tol);

  it("起始边贴住画布左/上边", () => {
    const r = snapRectToCanvas({ x: 3, y: 2, w: 200, h: 100 }, canvas, 8);
    expect(r.rect).toEqual({ x: 0, y: 0, w: 200, h: 100 });
    expect(r.guidesX).toEqual([0]);
    expect(r.guidesY).toEqual([0]);
  });

  it("结束边贴住画布右/下边（是整条边贴，不是把左上角拖过去）", () => {
    // 右边缘在 997（距 1000 差 3）：整块右移 3，宽度不变
    const r = snapRectToCanvas({ x: 797, y: 697, w: 200, h: 100 }, canvas, 8);
    expect(r.rect).toEqual({ x: 800, y: 700, w: 200, h: 100 });
    expect(r.guidesX).toEqual([1000]);
    expect(r.guidesY).toEqual([800]);
  });

  it("中线也能吸（两条边都不在容差内时）", () => {
    // 中心 x = 502（距 500 差 2）；左右边（402 / 602）都离参考线很远
    const r = snapRectToCanvas({ x: 402, y: 100, w: 200, h: 100 }, canvas, 8);
    expect(r.rect.x).toBe(400);
    expect(r.guidesX).toEqual([500]);
  });

  it("**取最近的**，不是先到先得：中线比边缘更近时吸中线", () => {
    // 左边在 4（距 0 差 4）、中心在 504（距 500 差 4）——等距时按特征顺序 start 先命中
    const tie = snapRectToCanvas({ x: 4, y: 100, w: 1000, h: 100 }, { w: 1000, h: 800 }, 8);
    expect(tie.guidesX).toEqual([0]);
    // 左边距 0 差 6、中心距 500 差 1 → 应吸中线
    const nearer = snapRectToCanvas({ x: 6, y: 100, w: 988, h: 100 }, canvas, 8);
    expect(nearer.guidesX).toEqual([500]);
    expect(nearer.rect.x).toBe(6 + (500 - (6 + 494)));
  });

  it("超出容差不吸（原样返回、无参考线）", () => {
    const rect = { x: 40, y: 30, w: 200, h: 100 };
    const r = snapRectToCanvas(rect, canvas, 8);
    expect(r.rect).toEqual(rect);
    expect(r.guidesX).toEqual([]);
    expect(r.guidesY).toEqual([]);
  });

  it("**只挪不缩**：任何一次吸附都不改宽高", () => {
    for (const rect of [
      { x: 3, y: 2, w: 200, h: 100 },
      { x: 797, y: 697, w: 200, h: 100 },
      { x: 402, y: 100, w: 200, h: 100 },
    ]) {
      const r = snapRectToCanvas(rect, canvas, 8);
      expect(r.rect.w).toBe(rect.w);
      expect(r.rect.h).toBe(rect.h);
    }
  });

  it("容差为 0 或画布退化时不吸（不产出 NaN）", () => {
    const rect = { x: 1, y: 1, w: 100, h: 100 };
    expect(snapRectToCanvas(rect, canvas, 0).rect).toEqual(rect);
    const bad = snapRectToCanvas(rect, { w: 0, h: 0 }, 8);
    expect(bad.rect).toEqual(rect);
    expect(Number.isFinite(bad.rect.x)).toBe(true);
  });
});

describe("snapRectToGuides（吸附其它图层）", () => {
  const canvas = { w: 1000, h: 800 };
  const other = { id: "B", visible: true, x: 300, y: 200, w: 100, h: 50 };
  const targets = (layers: (typeof other)[], exclude: string | null) =>
    mergeSnapTargets(canvasSnapTargets(canvas), layerSnapTargets(layers, exclude));

  it("起始边贴住另一层的结束边（并排对齐）", () => {
    // 另一层右边缘 400；被拖层左边在 397 → 贴到 400
    const r = snapRectToGuides({ x: 397, y: 500, w: 80, h: 40 }, targets([other], "A"), 8);
    expect(r.rect.x).toBe(400);
    expect(r.guidesX).toEqual([400]);
  });

  it("纵向也能吸到另一层的上边/下边/中线", () => {
    // 另一层中线 y=225；被拖层中心 y=223（距上边 200 差 3、距下边 250 差 7）→ 最近的是中线，吸到 225
    const r = snapRectToGuides({ x: 600, y: 203, w: 80, h: 40 }, targets([other], "A"), 8);
    expect(r.guidesY).toEqual([225]);
    expect(r.rect.y).toBe(205);
  });

  it("隐藏层不参与；被拖的层自己不吸自己", () => {
    const hidden = { ...other, visible: false };
    expect(layerSnapTargets([hidden], "A")).toEqual({ x: [], y: [] });
    expect(layerSnapTargets([other], "B")).toEqual({ x: [], y: [] });
  });

  it("**空像素不算边**：参考线取内容框，不取带透明留白的层框", () => {
    // 层框 300..400，但内容只占缓冲里的 20..60（缓冲 100 宽、1:1）→ 内容框 320..360
    const boxFor = () => contentBoxOnCanvas(other, { w: 100, h: 50 }, { x: 20, y: 10, w: 40, h: 20 });
    const t = layerSnapTargets([other], "A", boxFor);
    expect(t.x).toEqual([320, 340, 360]);
    expect(t.y).toEqual([210, 220, 230]);
    // 被拖层左边在 357 → 吸到内容右边 360，而不是层框右边 400
    const r = snapRectToGuides({ x: 357, y: 500, w: 80, h: 40 }, t, 8);
    expect(r.guidesX).toEqual([360]);
  });

  it("只挪不缩：吸别的层也不改宽高", () => {
    const rect = { x: 397, y: 203, w: 80, h: 40 };
    const r = snapRectToGuides(rect, targets([other], "A"), 8);
    expect(r.rect.w).toBe(80);
    expect(r.rect.h).toBe(40);
  });

  it("画布与图层参考线一起取最近的", () => {
    // 左边 x=6 距画布左边 6、距另一层右边 400 很远 → 吸画布
    const r = snapRectToGuides({ x: 6, y: 500, w: 80, h: 40 }, targets([other], "A"), 8);
    expect(r.guidesX).toEqual([0]);
  });
});

describe("opaqueBounds / contentBoxOnCanvas（内容框）", () => {
  const img = (w: number, h: number, opaque: [number, number][]) => {
    const data = new Uint8ClampedArray(w * h * 4);
    for (const [x, y] of opaque) data[(y * w + x) * 4 + 3] = 255;
    return { width: w, height: h, data };
  };

  it("取 alpha>0 像素的最小外接矩形", () => {
    expect(opaqueBounds(img(10, 8, [[2, 3], [5, 6]]))).toEqual({ x: 2, y: 3, w: 4, h: 4 });
  });

  it("单像素 / 贴满整张也对", () => {
    expect(opaqueBounds(img(4, 4, [[0, 0]]))).toEqual({ x: 0, y: 0, w: 1, h: 1 });
    expect(opaqueBounds(img(2, 2, [[0, 0], [1, 1]]))).toEqual({ x: 0, y: 0, w: 2, h: 2 });
  });

  it("整块全透明 → null", () => {
    expect(opaqueBounds(img(5, 5, []))).toBeNull();
  });

  it("层被缩放过：按 层框÷缓冲 比例换算到画布", () => {
    // 缓冲 10x10 铺进 20x40 的层框（x 放大 2、y 放大 4），内容框 (1,2,3,4)
    const c = contentBoxOnCanvas({ x: 100, y: 50, w: 20, h: 40 }, { w: 10, h: 10 }, { x: 1, y: 2, w: 3, h: 4 });
    expect(c).toEqual({ x: 102, y: 58, w: 6, h: 16 });
  });
});

describe("snapEdgesForHandle（缩放只吸被拖的边）", () => {
  it("拖右边 = 只让结束边参与（中线不抢）", () => {
    expect(snapEdgesForHandle("e")).toEqual({ x: ["end"], y: [] });
  });

  it("拖左上角 = 起始边参与（横向与纵向各自）", () => {
    expect(snapEdgesForHandle("nw")).toEqual({ x: ["start"], y: ["start"] });
  });

  it("拖下边 = 只动纵向，横向不参与（拖边不该让矩形横向跑掉）", () => {
    const r = snapEdgesForHandle("s");
    expect(r.y).toEqual(["end"]);
    expect(r.x).toEqual([]);
  });

  it("move 不限定（与移动同口径）", () => {
    expect(snapEdgesForHandle("move")).toEqual({ x: ["start", "center", "end"], y: ["start", "center", "end"] });
  });
});

describe("snapPointToTargets（点吸附参考线：拉选区起点/形状端点）", () => {
  const targets = { x: [0, 50, 100], y: [40] };

  it("容差内吸到最近的线", () => {
    expect(snapPointToTargets({ x: 52, y: 7 }, targets, 8)).toEqual({ x: 50, y: 7, hitX: true, hitY: false });
  });

  it("横纵独立：某轴没命中原样带回", () => {
    expect(snapPointToTargets({ x: 3, y: 90 }, targets, 8)).toEqual({ x: 0, y: 90, hitX: true, hitY: false });
  });

  it("两轴同时命中各自吸附", () => {
    expect(snapPointToTargets({ x: 48, y: 42 }, targets, 8)).toEqual({ x: 50, y: 40, hitX: true, hitY: true });
  });

  it("超出容差不动", () => {
    expect(snapPointToTargets({ x: 60, y: 60 }, targets, 8)).toEqual({ x: 60, y: 60, hitX: false, hitY: false });
  });

  it("容差非法 = 完全不吸", () => {
    expect(snapPointToTargets({ x: 50, y: 40 }, targets, 0)).toEqual({ x: 50, y: 40, hitX: false, hitY: false });
  });
});
