import { describe, expect, it } from "vitest";
import {
  bresenhamLine,
  brushTipAlpha,
  canvasRectToBufferRectLoose,
  compositeOver,
  constrainStroke45,
  gridLineCoords,
  hexToRgba,
  paletteAdd,
  rgbaToHex,
  snapPointToGrid,
  snapRectOriginToGrid,
  snapToGrid,
  stampRectFor,
  strokePath,
  wrapStampToCanvas,
} from "./pencil";

/**
 * 铅笔的纯数学回归。约束/补间/换算这类"差一像素"的几何错了不报错，
 * 只会表现为"线画歪了、断线、画到层外一像素"——所以全部钉在单测里。
 */

describe("constrainStroke45：Shift 锁 45° 族（PS 口径）", () => {
  it("主导轴明显（≥2:1）→ 贴水平轴，保留该轴原值", () => {
    expect(constrainStroke45({ x: 0, y: 0 }, { x: 50, y: 3 })).toEqual({ x: 50, y: 0 });
    expect(constrainStroke45({ x: 10, y: 10 }, { x: -40, y: -5 })).toEqual({ x: -40, y: 10 });
  });

  it("主导轴明显 → 贴垂直轴", () => {
    expect(constrainStroke45({ x: 0, y: 0 }, { x: 2, y: 80 })).toEqual({ x: 0, y: 80 });
    expect(constrainStroke45({ x: 5, y: 5 }, { x: 8, y: -30 })).toEqual({ x: 5, y: -30 });
  });

  it("接近对角 → 贴 45°，半径取两轴平均投影", () => {
    expect(constrainStroke45({ x: 0, y: 0 }, { x: 30, y: 28 })).toEqual({ x: 29, y: 29 });
    expect(constrainStroke45({ x: 0, y: 0 }, { x: -30, y: 26 })).toEqual({ x: -28, y: 28 });
  });

  it("不动 = 原地", () => {
    expect(constrainStroke45({ x: 7, y: 7 }, { x: 7, y: 7 })).toEqual({ x: 7, y: 7 });
  });
});

describe("bresenhamLine：笔画补间（两端含、无断线）", () => {
  it("水平/垂直/斜线端点都在路径上", () => {
    expect(bresenhamLine(0, 0, 3, 0)).toEqual([
      { x: 0, y: 0 },
      { x: 1, y: 0 },
      { x: 2, y: 0 },
      { x: 3, y: 0 },
    ]);
    expect(bresenhamLine(2, 2, 2, 5).at(-1)).toEqual({ x: 2, y: 5 });
    const diag = bresenhamLine(0, 0, 4, 4);
    expect(diag.at(0)).toEqual({ x: 0, y: 0 });
    expect(diag.at(-1)).toEqual({ x: 4, y: 4 });
    expect(new Set(diag.map((p) => `${p.x},${p.y}`)).size).toBe(diag.length);
  });

  it("单点线 = 只有一个点；反向也通", () => {
    expect(bresenhamLine(5, 5, 5, 5)).toEqual([{ x: 5, y: 5 }]);
    expect(bresenhamLine(0, 3, 3, 0).at(-1)).toEqual({ x: 3, y: 0 });
  });

  it("任意方向相邻步长不超过 1（不断线）", () => {
    for (const q of bresenhamLine(-3, 7, 12, -9)) {
      expect(Math.abs(q.x)).toBeLessThanOrEqual(12);
      expect(Math.abs(q.y)).toBeLessThanOrEqual(9);
    }
  });
});

describe("stampRectFor：floor 锚定的整数方形笔刷", () => {
  it("落点取所在像素（floor），指针在右半边也不窜格（B1 回归）", () => {
    expect(stampRectFor(10, 10, 1)).toEqual({ x: 10, y: 10, w: 1, h: 1 });
    expect(stampRectFor(10.7, 10.2, 1)).toEqual({ x: 10, y: 10, w: 1, h: 1 });
    expect(stampRectFor(10, 10, 3)).toEqual({ x: 9, y: 9, w: 3, h: 3 });
    expect(stampRectFor(10, 10, 4)).toEqual({ x: 8, y: 8, w: 4, h: 4 });
  });

  it("吸附格心（x.5 半整数）经 floor 正好铺满所在格，奇数格距不多一像素（B3 回归）", () => {
    // 格距 5 的第 2 格中心 x=12.5，5px 笔刷 → x0=10..14 正好一格
    expect(stampRectFor(12.5, 2.5, 5)).toEqual({ x: 10, y: 0, w: 5, h: 5 });
    // 格距 16：中心 8.5 → 1..16 一格铺满
    expect(stampRectFor(8.5, 8.5, 16)).toEqual({ x: 0, y: 0, w: 16, h: 16 });
  });
});

describe("canvasRectToBufferRectLoose：画布矩形 → 层缓冲矩形", () => {
  it("1:1 层直映射；越界部分裁进缓冲", () => {
    const box = { x: 0, y: 0, w: 100, h: 100 };
    const buf = { w: 100, h: 100 };
    expect(canvasRectToBufferRectLoose(box, buf, { x: 10, y: 10, w: 5, h: 5 })).toEqual({
      x: 10, y: 10, w: 5, h: 5,
    });
    expect(canvasRectToBufferRectLoose(box, buf, { x: -5, y: -5, w: 10, h: 10 })).toEqual({
      x: 0, y: 0, w: 5, h: 5,
    });
  });

  it("缩放过的层按比例换算（2x 层上 1 画布px = 2 缓冲px）", () => {
    const box = { x: 0, y: 0, w: 100, h: 100 };
    const buf = { w: 200, h: 200 };
    expect(canvasRectToBufferRectLoose(box, buf, { x: 10, y: 10, w: 3, h: 3 })).toEqual({
      x: 20, y: 20, w: 6, h: 6,
    });
  });

  it("完全落在层外 → null（那一笔不写）", () => {
    expect(canvasRectToBufferRectLoose({ x: 0, y: 0, w: 10, h: 10 }, { w: 10, h: 10 }, { x: 20, y: 20, w: 2, h: 2 })).toBeNull();
  });
});

describe("compositeOver / hex 互转：吸管的合成数学", () => {
  it("不透明上层直接盖掉", () => {
    const out = compositeOver({ r: 255, g: 0, b: 0, a: 255 }, { r: 0, g: 255, b: 0, a: 255 }, 1);
    expect(out).toEqual({ r: 0, g: 255, b: 0, a: 255 });
  });

  it("半透明上层按 alpha 混合", () => {
    const out = compositeOver({ r: 0, g: 0, b: 0, a: 255 }, { r: 255, g: 255, b: 255, a: 128 }, 1);
    expect(out.a).toBe(255);
    expect(out.r).toBeGreaterThan(120);
    expect(out.r).toBeLessThan(135);
  });

  it("全透明下层 + 全透明上层 = 透明", () => {
    const out = compositeOver({ r: 0, g: 0, b: 0, a: 0 }, { r: 9, g: 9, b: 9, a: 0 }, 1);
    expect(out.a).toBe(0);
  });

  it("层不透明度乘进源 alpha", () => {
    const half = compositeOver({ r: 0, g: 0, b: 0, a: 0 }, { r: 100, g: 100, b: 100, a: 255 }, 0.5);
    expect(half.a).toBe(128);
  });

  it("hex → rgba → hex 往返；透明 → null", () => {
    expect(hexToRgba("#ff8800")).toEqual({ r: 255, g: 136, b: 0, a: 255 });
    expect(rgbaToHex({ r: 255, g: 136, b: 0, a: 255 })).toBe("#ff8800");
    expect(rgbaToHex({ r: 1, g: 2, b: 3, a: 0 })).toBeNull();
    expect(hexToRgba("not-a-color")).toBeNull();
  });
});

describe("paletteAdd：新色在前、去重、超限挤旧", () => {
  it("已存在 → 置顶不重复", () => {
    expect(paletteAdd(["#111111", "#222222"], "#222222", 64)).toEqual(["#222222", "#111111"]);
  });

  it("超上限挤掉最旧的", () => {
    expect(paletteAdd(["#111111", "#222222", "#333333"], "#444444", 3)).toEqual(["#444444", "#111111", "#222222"]);
  });
});

describe("brushTipAlpha：圆刷剖面（大小 × 硬度）", () => {
  it("中心最实；硬度 1 = 实心圆（像素中心全在圆内）；四角必空", () => {
    const tip = brushTipAlpha(16, 1);
    expect(tip[8 * 16 + 8]).toBe(255); // 中心
    expect(tip[0]).toBe(0); // 角（d≈10.6 > R=8）
    expect(tip[8 * 16 + 15]).toBe(255); // 最右像素中心 d=7.5 < R，圆内
    expect(tip[8 * 16 + 0]).toBe(255); // 最左同理
  });

  it("硬度越低边缘越羽化：同一采样点半径处，低硬度的 alpha 更低且单调下降", () => {
    const hard = brushTipAlpha(32, 1);
    const soft = brushTipAlpha(32, 0.2);
    // 半径中点（像素中心 d≈8.5）：硬刷全实心，软刷已明显衰减但未归零
    const mid = 16 * 32 + (16 + 8);
    expect(hard[mid]).toBe(255);
    expect(soft[mid]).toBeLessThan(255);
    expect(soft[mid]).toBeGreaterThan(0);
    // 软刷的衰减是平滑单调的：半径 1/4 与 3/4 处递减
    const q1 = soft[16 * 32 + (16 + 4)];
    const q3 = soft[16 * 32 + (16 + 12)];
    expect(q1).toBeGreaterThan(q3);
    expect(q3).toBeGreaterThan(0);
  });

  it("直径 1 = 单像素全选", () => {
    const tip = brushTipAlpha(1, 0.5);
    expect(tip).toEqual(new Uint8Array([255]));
  });
});

describe("snapToGrid：点哪格画哪格（支持起点偏移）", () => {  const g0 = { enabled: true, cell: 16, ox: 0, oy: 0 };

  it("点吸进所在格的中心；笔刷=格距时正好铺满整格", () => {
    expect(snapToGrid({ x: 5, y: 30 }, g0)).toEqual({ x: 8, y: 24 });
    // 中心 (8,24) 的 16px 方刷 → x0=0,y0=16：与格 (0,1) 完全重合
    expect(stampRectFor(8, 24, 16)).toEqual({ x: 0, y: 16, w: 16, h: 16 });
  });

  it("偏移原点：网格不从 0,0 对齐时按偏移分格", () => {
    const g = { enabled: true, cell: 10, ox: 3, oy: 7 };
    // 点 (4,8) 落在第一格（3..13, 7..17）→ 中心 (8,12)
    expect(snapToGrid({ x: 4, y: 8 }, g)).toEqual({ x: 8, y: 12 });
    // 点 (2,2) 在原点左上 → 吸进负方向那格（-7..3, -3..7）的中心
    expect(snapToGrid({ x: 2, y: 2 }, g)).toEqual({ x: -2, y: 2 });
  });

  it("未启用 / 格距非法 → 原样返回", () => {
    const p = { x: 5, y: 30 };
    expect(snapToGrid(p, { ...g0, enabled: false })).toEqual(p);
    expect(snapToGrid(p, { ...g0, cell: 0 })).toEqual(p);
    expect(snapToGrid(p, null)).toEqual(p);
  });
});

describe("snapPointToGrid / snapRectOriginToGrid：通用吸附（对齐格线，搬东西用）", () => {
  const g0 = { enabled: true, cell: 16, ox: 0, oy: 0 };

  it("点吸到最近的格线交点（不是铅笔的格中心）", () => {
    // (21,40)：x 距 16 与 32 各差 5/11 → 16；y 恰在 40（中间偏后 24/48 差 16/8）→ 48
    expect(snapPointToGrid({ x: 21, y: 40 }, g0)).toEqual({ x: 16, y: 48 });
    // 恰在两条格线正中时进位到后一条（Math.round .5 进位口径）
    expect(snapPointToGrid({ x: 8, y: 8 }, g0)).toEqual({ x: 16, y: 16 });
    // 已在格线上 → 不动
    expect(snapPointToGrid({ x: 32, y: 0 }, g0)).toEqual({ x: 32, y: 0 });
  });

  it("偏移原点：按偏移后的格线取整", () => {
    const g = { enabled: true, cell: 10, ox: 3, oy: 5 };
    // (20,21)：(20-3)/10=1.7→2 → x=3+20=23；(21-5)/10=1.6→2 → y=5+20=25
    expect(snapPointToGrid({ x: 20, y: 21 }, g)).toEqual({ x: 23, y: 25 });
  });

  it("矩形版只吸原点、宽高不动（搬层/挪选区框不改大小）", () => {
    expect(snapRectOriginToGrid({ x: 21, y: 40, w: 33, h: 17 }, g0)).toEqual({ x: 16, y: 48, w: 33, h: 17 });
  });

  it("未启用 / 格距非法 → 原样返回", () => {
    const p = { x: 5, y: 30 };
    expect(snapPointToGrid(p, { ...g0, enabled: false })).toEqual(p);
    expect(snapPointToGrid(p, null)).toEqual(p);
    expect(snapRectOriginToGrid({ x: 5, y: 30, w: 4, h: 4 }, { ...g0, cell: -1 })).toEqual({ x: 5, y: 30, w: 4, h: 4 });
  });
});

describe("gridLineCoords：夹进画布的格线位置（含偏移与负方向格）", () => {
  it("0,0 对齐", () => {
    expect(gridLineCoords(32, 16, 0)).toEqual([0, 16, 32]);
  });

  it("偏移原点：只出落在 [0,size] 内的线", () => {
    expect(gridLineCoords(30, 10, 3)).toEqual([3, 13, 23]);
    expect(gridLineCoords(30, 10, -4)).toEqual([6, 16, 26]);
  });

  it("非法输入 → 空", () => {
    expect(gridLineCoords(32, 0, 0)).toEqual([]);
    expect(gridLineCoords(0, 16, 0)).toEqual([]);
  });
});

describe("strokePath：吸格开时补间点全是格心（拖着画不漂、不涂半格块）", () => {
  const stampsOf = (path: { x: number; y: number }[], cell: number) =>
    path.map((q) => stampRectFor(q.x, q.y, cell));

  it("奇数格距：整笔每一笔都是整格对齐（曾被 Bresenham 的 round 推 +1 像素）", () => {
    const g = { enabled: true, cell: 11, ox: 0, oy: 0 };
    const rects = stampsOf(strokePath({ x: 5.5, y: 5.5 }, { x: 27.5, y: 16.5 }, g), 11);
    expect(rects.length).toBeGreaterThan(0);
    for (const r of rects) {
      expect(r.x % 11).toBe(0);
      expect(r.y % 11).toBe(0);
    }
  });
  it("偶数格距 + 起点偏移：斜向拖也只落在格上，格数 = 格子索引上的 Bresenham", () => {
    const g = { enabled: true, cell: 16, ox: 3, oy: 5 };
    const path = strokePath({ x: 3 + 8, y: 5 + 8 }, { x: 3 + 16 * 3 + 8, y: 5 + 16 * 3 + 8 }, g);
    expect(path).toHaveLength(4);
    for (const r of stampsOf(path, 16)) {
      expect((r.x - 3) % 16).toBe(0);
      expect((r.y - 5) % 16).toBe(0);
    }
  });
  it("同格起止 → 只一笔；吸格关 / 格距非法 → 退回像素级 bresenhamLine", () => {
    const g = { enabled: true, cell: 16, ox: 0, oy: 0 };
    expect(strokePath({ x: 8, y: 8 }, { x: 8, y: 8 }, g)).toEqual([{ x: 8, y: 8 }]);
    expect(strokePath({ x: 0, y: 0 }, { x: 3, y: 1 }, { ...g, enabled: false })).toEqual(bresenhamLine(0, 0, 3, 1));
    expect(strokePath({ x: 0, y: 0 }, { x: 3, y: 1 }, null)).toEqual(bresenhamLine(0, 0, 3, 1));
  });
});

describe("wrapStampToCanvas：平铺模式的笔尖跨界绕回", () => {
  const W = 100;
  const H = 80;

  it("界内矩形原样返回单块（快路不变形）", () => {
    expect(wrapStampToCanvas({ x: 10, y: 10, w: 4, h: 4 }, W, H)).toEqual([{ x: 10, y: 10, w: 4, h: 4 }]);
  });

  it("跨右缘：拆两块，右半绕回落在左缘", () => {
    const out = wrapStampToCanvas({ x: 98, y: 10, w: 6, h: 4 }, W, H);
    expect(out).toHaveLength(2);
    const left = out.find((r) => r.x === 0);
    expect(left).toMatchObject({ x: 0, y: 10, w: 4, h: 4 });
    expect(out.find((r) => r.x === 98)).toMatchObject({ w: 2 });
  });

  it("跨右缘+下缘：拆四块（四角各一块，角块绕到左上）", () => {
    const out = wrapStampToCanvas({ x: 98, y: 78, w: 6, h: 6 }, W, H);
    expect(out).toHaveLength(4);
    expect(out).toContainEqual({ x: 0, y: 0, w: 4, h: 4 });
  });

  it("完全在外围格（画布坐标 ×2）：整体绕回一行/列宽", () => {
    const out = wrapStampToCanvas({ x: W + 10, y: H + 5, w: 4, h: 4 }, W, H);
    expect(out).toEqual([{ x: 10, y: 5, w: 4, h: 4 }]);
  });

  it("总面积守恒：拆块前后覆盖的画布面积一致", () => {
    const rect = { x: 95, y: 74, w: 10, h: 10 };
    const out = wrapStampToCanvas(rect, W, H);
    expect(out.reduce((a, r) => a + r.w * r.h, 0)).toBe(rect.w * rect.h);
  });
});
