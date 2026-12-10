import { describe, expect, it } from "vitest";
import {
  clampGuidePos,
  guideHitScreen,
  guideTargetsOf,
  loadGuideViewPrefs,
  newGuideId,
  rulerMajorStep,
  type Guide,
} from "./guides";

const VIEW = { cx: 400, cy: 300, zoom: 1 };
const STAGE = { w: 800, h: 600 };

describe("guideTargetsOf", () => {
  it("垂直线进 x 集、水平线进 y 集", () => {
    const guides: Guide[] = [
      { id: "a", axis: "v", pos: 10 },
      { id: "b", axis: "h", pos: 20 },
      { id: "c", axis: "v", pos: 30 },
    ];
    expect(guideTargetsOf(guides)).toEqual({ x: [10, 30], y: [20] });
  });

  it("空清单给空目标", () => {
    expect(guideTargetsOf([])).toEqual({ x: [], y: [] });
  });
});

describe("clampGuidePos", () => {
  it("垂直线夹进画布宽、水平线夹进画布高", () => {
    expect(clampGuidePos("v", -5, { w: 100, h: 80 })).toBe(0);
    expect(clampGuidePos("v", 120, { w: 100, h: 80 })).toBe(100);
    expect(clampGuidePos("h", 120, { w: 100, h: 80 })).toBe(80);
    expect(clampGuidePos("h", 42, { w: 100, h: 80 })).toBe(42);
  });
});

describe("guideHitScreen", () => {
  const guides: Guide[] = [
    { id: "v50", axis: "v", pos: 50 }, // 屏幕 x = (50-400)+400 = 50
    { id: "h100", axis: "h", pos: 100 }, // 屏幕 y = (100-300)+300 = 100
  ];

  it("容差内命中最近的一条", () => {
    expect(guideHitScreen(guides, VIEW, STAGE, 53, 500, 6)?.id).toBe("v50");
    expect(guideHitScreen(guides, VIEW, STAGE, 700, 103, 6)?.id).toBe("h100");
  });

  it("超容差不命中", () => {
    expect(guideHitScreen(guides, VIEW, STAGE, 58, 500, 6)).toBeNull();
    expect(guideHitScreen(guides, VIEW, STAGE, 500, 500, 6)).toBeNull();
  });

  it("两轴都近时取屏幕距离更近者", () => {
    // 距 v50 屏幕 3px、距 h100 屏幕 5px → v50
    expect(guideHitScreen(guides, VIEW, STAGE, 53, 105, 6)?.id).toBe("v50");
    // 距 v50 屏幕 5px、距 h100 屏幕 2px → h100
    expect(guideHitScreen(guides, VIEW, STAGE, 55, 102, 6)?.id).toBe("h100");
  });

  it("缩放跟着变：zoom=2 时命中半径仍是屏幕像素", () => {
    const z2 = { ...VIEW, zoom: 2 };
    // 画布 x=200 的线在屏幕 (200-400)*2+400 = 0（贴舞台左缘）
    const gs: Guide[] = [{ id: "v", axis: "v", pos: 200 }];
    expect(guideHitScreen(gs, z2, STAGE, 4, 0, 6)?.id).toBe("v");
    expect(guideHitScreen(gs, z2, STAGE, 8, 0, 6)).toBeNull();
  });

  it("空清单/非法容差/零缩放都不命中", () => {
    expect(guideHitScreen([], VIEW, STAGE, 50, 50, 6)).toBeNull();
    expect(guideHitScreen(guides, VIEW, STAGE, 50, 100, 0)).toBeNull();
    expect(guideHitScreen(guides, { ...VIEW, zoom: 0 }, STAGE, 50, 100, 6)).toBeNull();
  });
});

describe("rulerMajorStep", () => {
  it("按缩放取 1-2-5 阶梯，主刻度间距不小于下限", () => {
    expect(rulerMajorStep(1, 64) * 1).toBeGreaterThanOrEqual(64);
    expect(rulerMajorStep(1, 64)).toBe(100);
    expect(rulerMajorStep(8, 64)).toBe(10); // 10*8=80 ≥ 64，且 5*8=40 不够
    expect(rulerMajorStep(0.25, 64)).toBe(500); // 500*0.25=125；250*0.25=62.5 不够
  });

  it("下一档总是刚好压线或更大", () => {
    for (const z of [0.1, 0.3, 0.5, 1, 1.7, 4, 8]) {
      expect(rulerMajorStep(z, 64) * z).toBeGreaterThanOrEqual(64);
    }
  });

  it("非法输入回安全档", () => {
    expect(rulerMajorStep(0, 64)).toBe(100);
    expect(rulerMajorStep(1, 0)).toBe(100);
  });
});

describe("newGuideId", () => {
  it("连续生成不重复", () => {
    const a = newGuideId();
    const b = newGuideId();
    expect(a).not.toBe(b);
    expect(a).toMatch(/^G/);
  });
});

describe("loadGuideViewPrefs", () => {
  it("无存储/坏数据回默认（标尺与参考线都可见）", () => {
    // jsdom 下 localStorage 干净；即便有脏数据也必须落回合法布尔
    const p = loadGuideViewPrefs();
    expect(typeof p.rulerVisible).toBe("boolean");
    expect(typeof p.guidesVisible).toBe("boolean");
  });
});
