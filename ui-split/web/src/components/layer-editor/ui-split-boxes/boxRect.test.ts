import { describe, expect, it } from "vitest";
import { moveBoxRect, resizeBoxRect } from "./boxRect";

const bounds = { w: 100, h: 100 };
const base = { x: 10, y: 10, w: 20, h: 20 };

describe("resizeBoxRect", () => {
  it("拖右边只改宽，左边锚定", () => {
    expect(resizeBoxRect(base, "e", 5, 0, bounds, 8)).toEqual({ x: 10, y: 10, w: 25, h: 20 });
  });

  it("拖左上角：对角锚定", () => {
    expect(resizeBoxRect(base, "nw", -4, -4, bounds, 8)).toEqual({ x: 6, y: 6, w: 24, h: 24 });
  });

  it("拖出原图：左上贴 0，右下贴原图边", () => {
    expect(resizeBoxRect(base, "nw", -50, -50, bounds, 8)).toEqual({ x: 0, y: 0, w: 30, h: 30 });
    expect(resizeBoxRect(base, "se", 500, 500, bounds, 8)).toEqual({ x: 10, y: 10, w: 90, h: 90 });
  });

  it("拖过对边按裁剪框手柄的镜像规则翻转（与文字框同一几何），结果仍夹在原图内", () => {
    expect(resizeBoxRect(base, "e", -10, 0, bounds, 8)).toEqual({ x: 10, y: 10, w: 10, h: 20 });
    // 右边越过左边 1px：镜像后宽度取最小边长 8
    expect(resizeBoxRect(base, "e", -21, 0, bounds, 8)).toEqual({ x: 9, y: 10, w: 8, h: 20 });
    expect(resizeBoxRect(base, "e", -50, 0, bounds, 8)).toEqual({ x: 0, y: 10, w: 10, h: 20 });
    expect(resizeBoxRect(base, "w", 500, 0, bounds, 8)).toEqual({ x: 30, y: 10, w: 70, h: 20 });
  });
});

describe("moveBoxRect", () => {
  it("平移保持大小，夹在原图内", () => {
    expect(moveBoxRect(base, 5, -3, bounds)).toEqual({ x: 15, y: 7, w: 20, h: 20 });
    expect(moveBoxRect(base, 500, 500, bounds)).toEqual({ x: 80, y: 80, w: 20, h: 20 });
  });
});
