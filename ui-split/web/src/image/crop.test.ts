import { describe, expect, it } from "vitest";
import {
  applyAspectToCrop,
  applyAspectToExpand,
  aspectLabelOf,
  clampCropRect,
  clampExpandRect,
  expandPadsOf,
  fullCropRect,
  isFullCrop,
  isNoExpand,
  maxCenteredAspectRect,
  minExpandAspectRect,
  parseAspectLabel,
  rectFromDrag,
  resizeCropRect,
  resizeExpandRect,
  resizeRectByHandle,
  snapCoord,
  snapRect,
} from "./crop";

describe("fullCropRect / clampCropRect / isFullCrop", () => {
  it("整图矩形", () => {
    expect(fullCropRect(100, 50)).toEqual({ x: 0, y: 0, w: 100, h: 50 });
  });

  it("钳制越界与过小", () => {
    expect(clampCropRect({ x: -10, y: -5, w: 200, h: 200 }, 100, 80, 8)).toEqual({
      x: 0,
      y: 0,
      w: 100,
      h: 80,
    });
    expect(clampCropRect({ x: 90, y: 70, w: 2, h: 2 }, 100, 80, 8)).toEqual({
      x: 90,
      y: 70,
      w: 8,
      h: 8,
    });
  });

  it("识别整图", () => {
    expect(isFullCrop({ x: 0, y: 0, w: 100, h: 50 }, 100, 50)).toBe(true);
    expect(isFullCrop({ x: 10, y: 0, w: 90, h: 50 }, 100, 50)).toBe(false);
  });
});

describe("parseAspectLabel / aspectLabelOf", () => {
  it("解析合法比例", () => {
    expect(parseAspectLabel("9:16")).toEqual({ w: 9, h: 16 });
    expect(parseAspectLabel(" 2.35 : 1 ")).toEqual({ w: 2.35, h: 1 });
  });

  it("非法返回 null", () => {
    expect(parseAspectLabel("")).toBeNull();
    expect(parseAspectLabel("9")).toBeNull();
    expect(parseAspectLabel("0:16")).toBeNull();
  });

  it("像素约到常用预设", () => {
    expect(aspectLabelOf(1080, 1920)).toBe("9:16");
    expect(aspectLabelOf(1920, 1080)).toBe("16:9");
    expect(aspectLabelOf(512, 512)).toBe("1:1");
  });

  it("非常用比例约分", () => {
    expect(aspectLabelOf(200, 100)).toBe("2:1");
  });
});

describe("maxCenteredAspectRect", () => {
  it("横图锁 1:1 → 居中正方形", () => {
    expect(maxCenteredAspectRect(200, 100, { w: 1, h: 1 })).toEqual({ x: 50, y: 0, w: 100, h: 100 });
  });

  it("竖图锁 16:9 → 居中横条", () => {
    const r = maxCenteredAspectRect(100, 200, { w: 16, h: 9 });
    expect(r.w).toBe(100);
    expect(r.h).toBe(56); // round(100 * 9/16)
    expect(r.x + r.w / 2).toBeCloseTo(50, 5);
    expect(r.y + r.h / 2).toBeCloseTo(100, 5);
  });
});

describe("applyAspectToCrop", () => {
  it("自由框原样钳制", () => {
    expect(applyAspectToCrop({ x: 10, y: 10, w: 40, h: 20 }, 100, 100, null)).toEqual({
      x: 10,
      y: 10,
      w: 40,
      h: 20,
    });
  });

  it("锁 1:1 以中心收缩", () => {
    const r = applyAspectToCrop({ x: 10, y: 10, w: 40, h: 20 }, 100, 100, { w: 1, h: 1 });
    expect(r.w).toBe(r.h);
    expect(r.w).toBe(20);
    expect(r.x + r.w / 2).toBe(30);
    expect(r.y + r.h / 2).toBe(20);
  });
});

describe("rectFromDrag", () => {
  it("自由拖框", () => {
    expect(rectFromDrag(10, 10, 50, 40, 100, 100, null)).toEqual({ x: 10, y: 10, w: 40, h: 30 });
  });

  it("锁比例向右下拖", () => {
    const r = rectFromDrag(10, 10, 50, 20, 200, 200, { w: 1, h: 1 });
    expect(r.w).toBe(r.h);
    expect(r.x).toBe(10);
    expect(r.y).toBe(10);
  });
});

describe("resizeCropRect", () => {
  it("平移不改尺寸", () => {
    expect(resizeCropRect({ x: 10, y: 10, w: 40, h: 30 }, "move", 5, -5, 100, 100, null)).toEqual({
      x: 15,
      y: 5,
      w: 40,
      h: 30,
    });
  });

  it("右边拉伸锁 1:1", () => {
    const r = resizeCropRect({ x: 10, y: 10, w: 40, h: 40 }, "e", 20, 0, 200, 200, { w: 1, h: 1 });
    expect(r.w).toBe(r.h);
    expect(r.w).toBe(60);
  });
});

describe("snapCoord / snapRect（边缘吸附）", () => {
  const snap = { step: 8, tol: 3, edgesX: [0, 100], edgesY: [0, 100] };

  it("贴 8 的倍数档位", () => {
    expect(snapCoord(13, 8, 3, [])).toBe(16);
    expect(snapCoord(30, 8, 3, [])).toBe(32);
    expect(snapCoord(52, 8, 3, [])).toBe(52); // 离档位远，原样
  });

  it("优先贴原图边缘（与档位等距时边缘赢）", () => {
    expect(snapCoord(2, 8, 3, [0, 100])).toBe(0);
    expect(snapCoord(98, 8, 3, [0, 100])).toBe(100);
  });

  it("容差外不吸附", () => {
    expect(snapCoord(55, 8, 3, [0, 100])).toBe(56);
  });

  it("snapRect 吸四边", () => {
    expect(snapRect({ x: 2, y: 13, w: 93, h: 45 }, snap)).toEqual({ x: 0, y: 16, w: 96, h: 40 });
  });

  it("拖拽建框经吸附落到档位", () => {
    expect(rectFromDrag(13, 13, 51, 45, 200, 200, null, 8, snap)).toEqual({ x: 16, y: 16, w: 32, h: 32 });
  });

  it("拖手柄扩边经吸附贴合原图边缘", () => {
    const r = resizeCropRect({ x: 8, y: 8, w: 84, h: 84 }, "w", -6, 0, 100, 100, null, 8, snap);
    expect(r.x).toBe(0);
    expect(r.x + r.w).toBe(92);
  });
});

describe("clampExpandRect / isNoExpand / expandPadsOf（扩图框）", () => {
  it("框必须包含原图", () => {
    expect(clampExpandRect({ x: 10, y: 10, w: 50, h: 50 }, 100, 80)).toEqual({ x: 0, y: 0, w: 100, h: 80 });
    expect(clampExpandRect({ x: -10, y: 0, w: 100, h: 80 }, 100, 80)).toEqual({
      x: -10,
      y: 0,
      w: 110,
      h: 80,
    });
  });

  it("单边不超上限且保持包含原图", () => {
    const r = clampExpandRect({ x: -3000, y: 0, w: 5000, h: 100 }, 100, 100, 4096);
    expect(r.w).toBe(4096);
    expect(r.x).toBe(-3000);
    expect(r.x + r.w).toBeGreaterThanOrEqual(100);
  });

  it("未扩判定与四向外扩量", () => {
    expect(isNoExpand({ x: 0, y: 0, w: 100, h: 80 }, 100, 80)).toBe(true);
    expect(isNoExpand({ x: -8, y: 0, w: 116, h: 80 }, 100, 80)).toBe(false);
    expect(expandPadsOf({ x: -8, y: 0, w: 116, h: 96 }, 100, 80)).toEqual({
      left: 8,
      top: 0,
      right: 8,
      bottom: 16,
    });
  });
});

describe("applyAspectToExpand / minExpandAspectRect（扩图比例锁）", () => {
  it("锁比例只放大：100×100 锁 2:1 → 200×100 居中", () => {
    const r = applyAspectToExpand({ x: 0, y: 0, w: 100, h: 100 }, 100, 100, { w: 2, h: 1 });
    expect(r.w).toBe(200);
    expect(r.h).toBe(100);
    expect(r.x).toBe(-50);
    expect(r.y).toBe(0);
  });

  it("扩图初始比例框含原图", () => {
    const r = minExpandAspectRect(100, 200, { w: 1, h: 1 });
    expect(r.w).toBe(r.h);
    expect(r.w).toBe(200);
    expect(r.x).toBe(-50);
    expect(r.y).toBe(0);
  });
});

describe("resizeExpandRect（扩图拖手柄）", () => {
  const snap = { step: 8, tol: 3, edgesX: [0, 100], edgesY: [0, 100] };

  it("向右外扩并吸附档位", () => {
    const r = resizeExpandRect({ x: 0, y: 0, w: 100, h: 80 }, "e", 5, 0, 100, 80, null, 4096, snap);
    expect(r.w).toBe(104);
    expect(r.x).toBe(0);
  });

  it("向内拖不会裁掉原图", () => {
    const r = resizeExpandRect({ x: -16, y: 0, w: 116, h: 80 }, "w", 40, 0, 100, 80, null);
    expect(r.x).toBe(0);
    expect(r.w).toBe(100);
  });

  it("扩图模式下整体平移保持包含原图", () => {
    const r = resizeExpandRect({ x: -8, y: -8, w: 116, h: 96 }, "move", 8, 0, 100, 80, null);
    expect(r.x).toBe(0);
    expect(r.x + r.w).toBeGreaterThanOrEqual(100);
  });
});

describe("resizeRectByHandle（图层/浮动块的手柄缩放，不钳边界）", () => {
  const rect = { x: 100, y: 100, w: 200, h: 100 };

  it("自由缩放：拖右下角只改宽高，左上角不动", () => {
    const r = resizeRectByHandle(rect, "se", 50, 30, null, 8);
    expect(r).toEqual({ x: 100, y: 100, w: 250, h: 130 });
  });

  it("自由缩放：拖左上角时对角固定", () => {
    const r = resizeRectByHandle(rect, "nw", 20, 10, null, 8);
    expect(r).toEqual({ x: 120, y: 110, w: 180, h: 90 });
    // 对角 (300,200) 未动
    expect(r.x + r.w).toBe(300);
    expect(r.y + r.h).toBe(200);
  });

  it("不钳边界：矩形可以被拖成负坐标（图层允许出画布）", () => {
    const r = resizeRectByHandle(rect, "nw", -500, -500, null, 8);
    expect(r.x).toBe(-400);
    expect(r.y).toBe(-400);
  });

  it("等比（Shift）：保持原宽高比 2:1", () => {
    const r = resizeRectByHandle(rect, "se", 100, 0, { w: rect.w, h: rect.h }, 8);
    expect(r.w / r.h).toBeCloseTo(2, 5);
    // 以拖得更多的那一边为主轴
    expect(r.w).toBe(300);
    expect(r.h).toBe(150);
  });

  it("等比（Shift）：拖边中手柄也锁比例（对边中点固定）", () => {
    const r = resizeRectByHandle(rect, "e", 100, 0, { w: rect.w, h: rect.h }, 8);
    expect(r.w / r.h).toBeCloseTo(2, 5);
  });

  it("等比（Shift）：缩到极小时仍受 minSize 保护", () => {
    const r = resizeRectByHandle(rect, "se", -1000, -1000, { w: rect.w, h: rect.h }, 8);
    expect(r.w).toBeGreaterThanOrEqual(8);
    expect(r.h).toBeGreaterThanOrEqual(8);
  });
});
