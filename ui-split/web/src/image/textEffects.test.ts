import { describe, expect, it } from "vitest";
import type { EditorLayer, TextParams } from "./layerDoc";
import {
  DEFAULT_GRADIENT_ANGLE,
  textLayerShiftPatch,
  addStop,
  defaultGlow,
  defaultShadow,
  defaultStroke,
  primaryColor,
  removeStop,
  setPaintAngle,
  setStopColor,
  setStopOffset,
  shiftTextBox,
  solidPaint,
  switchPaintType,
  toRenderAttrs,
} from "./textEffects";

describe("画笔切换（填充/描边共用）", () => {
  it("纯色切渐变：两段都取原色，角度缺省 90，类型正确", () => {
    const p = switchPaintType(solidPaint("#ff0000"), "linear");
    expect(p).toEqual({
      type: "linear",
      angle: DEFAULT_GRADIENT_ANGLE,
      stops: [
        { offset: 0, color: "#ff0000" },
        { offset: 1, color: "#ff0000" },
      ],
    });
  });

  it("渐变切回纯色：取首段颜色", () => {
    const grad = {
      type: "linear" as const,
      angle: 0,
      stops: [
        { offset: 0, color: "#112233" },
        { offset: 1, color: "#445566" },
      ],
    };
    expect(switchPaintType(grad, "solid")).toEqual({ type: "solid", color: "#112233" });
  });

  it("同类型切换原样返回（同一引用）", () => {
    const p = solidPaint("#ffffff");
    expect(switchPaintType(p, "solid")).toBe(p);
  });

  it("改渐变某段颜色不改其它段、不改原对象", () => {
    const p = switchPaintType(solidPaint("#000000"), "linear");
    const next = setStopColor(p, 1, "#ffffff");
    expect(next.type === "linear" && next.stops.map((s) => s.color)).toEqual(["#000000", "#ffffff"]);
    expect(p.type === "linear" && p.stops[1].color).toBe("#000000");
  });

  it("纯色上改段颜色与角度：原样返回", () => {
    const p = solidPaint("#abcdef");
    expect(setStopColor(p, 0, "#000000")).toBe(p);
    expect(setPaintAngle(p, 45)).toBe(p);
  });

  it("改角度只影响渐变；primaryColor 渐变取首段", () => {
    const p = setPaintAngle(switchPaintType(solidPaint("#123456"), "linear"), 30);
    expect(p.type === "linear" && p.angle).toBe(30);
    expect(primaryColor(p)).toBe("#123456");
  });
});

describe("渐变色段：加段、删段、改位置", () => {
  const twoStop = () => switchPaintType(solidPaint("#000000"), "linear");
  const threeStop = () => addStop(twoStop());

  it("加段：插在最后两段之间，位置取中点，段数+1，仍递增", () => {
    const p = addStop(twoStop());
    expect(p.type === "linear" && p.stops.map((s) => s.offset)).toEqual([0, 0.5, 1]);
    expect(p.type === "linear" && p.stops.length).toBe(3);
  });

  it("删段：三段删中间一段剩两段", () => {
    const p = removeStop(threeStop(), 1);
    expect(p.type === "linear" && p.stops.length).toBe(2);
  });

  it("删段：不得少于两段（两段时删除原样返回）", () => {
    const p = twoStop();
    expect(removeStop(p, 0)).toBe(p);
    expect(removeStop(p, 1)).toBe(p);
  });

  it("删段/加段越界或纯色：原样返回", () => {
    const solid = solidPaint("#123456");
    expect(addStop(solid)).toBe(solid);
    expect(removeStop(solid, 0)).toBe(solid);
    const p = threeStop();
    expect(removeStop(p, 9)).toBe(p);
    expect(removeStop(p, -1)).toBe(p);
  });

  it("改位置：夹在相邻段之间，不乱序；限 0..1", () => {
    const p = threeStop(); // [0, 0.5, 1]
    const moved = setStopOffset(p, 1, 0.9);
    expect(moved.type === "linear" && moved.stops.map((s) => s.offset)).toEqual([0, 0.9, 1]);
    // 试图越过右邻 1 → 夹到 1
    const over = setStopOffset(p, 1, 1.7);
    expect(over.type === "linear" && over.stops[1].offset).toBe(1);
    // 试图越过左邻 0 → 夹到 0
    const under = setStopOffset(p, 1, -0.4);
    expect(under.type === "linear" && under.stops[1].offset).toBe(0);
  });

  it("改位置：非有限数或纯色原样返回", () => {
    const p = threeStop();
    expect(setStopOffset(p, 1, Number.NaN)).toBe(p);
    const solid = solidPaint("#abcdef");
    expect(setStopOffset(solid, 0, 0.3)).toBe(solid);
  });

  it("改位置后段颜色不变（只动位置）", () => {
    const p = setStopColor(threeStop(), 1, "#ff0000");
    const moved = setStopOffset(p, 1, 0.3);
    expect(moved.type === "linear" && moved.stops[1].color).toBe("#ff0000");
  });
});

describe("效果默认值", () => {
  it("描边/外发光/投影的缺省值合法（宽度/大小为正、不透明度在 0..1）", () => {
    expect(defaultStroke().width).toBeGreaterThan(0);
    const glow = defaultGlow();
    expect(glow.size).toBeGreaterThan(0);
    expect(glow.opacity).toBeGreaterThanOrEqual(0);
    expect(glow.opacity).toBeLessThanOrEqual(1);
    const sh = defaultShadow();
    expect(sh.blur).toBeGreaterThanOrEqual(0);
    expect(sh.opacity).toBeLessThanOrEqual(1);
  });
});

describe("文字框随层平移", () => {
  it("拖动层 (dx, dy) 时框同步平移，尺寸不变", () => {
    expect(shiftTextBox({ x: 100, y: 50, w: 300, h: null }, 7, -3)).toEqual({ x: 107, y: 47, w: 300, h: null });
  });

  it("框缺省时原样返回（旧文档无框）", () => {
    expect(shiftTextBox(undefined, 5, 5)).toBeUndefined();
    expect(shiftTextBox(null, 5, 5)).toBeNull();
  });

  it("整层平移补丁：文字层带上平移后的框（方向键与拖动同一规则）", () => {
    const layer = {
      id: "L1",
      kind: "text",
      text: { content: "×12", box: { x: 10, y: 20, w: null, h: 30 } },
    } as unknown as EditorLayer;
    expect(textLayerShiftPatch(layer, 4, -2)).toEqual({
      text: { content: "×12", box: { x: 14, y: 18, w: null, h: 30 } },
    });
  });

  it("非文字层 / 无文字属性 / 无层：空补丁，不产生 text 字段", () => {
    const pixel = { id: "L2", kind: "pixel" } as unknown as EditorLayer;
    expect(textLayerShiftPatch(pixel, 3, 3)).toEqual({});
    expect(textLayerShiftPatch(undefined, 3, 3)).toEqual({});
    const bare = { id: "L3", kind: "text" } as unknown as EditorLayer;
    expect(textLayerShiftPatch(bare, 3, 3)).toEqual({});
  });
});

describe("渲染请求体", () => {
  it("去掉只读的 fit，文字框与对齐原样保留", () => {
    const attrs: TextParams = {
      content: "开始",
      fontSize: 40,
      hAlign: "center",
      vAlign: "middle",
      box: { x: 10, y: 20, w: null, h: 60 },
      fit: { inkW: 80, inkH: 30, boxW: 80, boxH: 60, overLeft: 0, overRight: 0, overTop: 0, overBottom: 0 },
      glow: null,
    };
    const wire = toRenderAttrs(attrs);
    expect("fit" in wire).toBe(false);
    expect(wire).toEqual({
      content: "开始",
      fontSize: 40,
      hAlign: "center",
      vAlign: "middle",
      box: { x: 10, y: 20, w: null, h: 60 },
      glow: null,
    });
    // 不改原对象
    expect(attrs.fit).toBeDefined();
  });
});
