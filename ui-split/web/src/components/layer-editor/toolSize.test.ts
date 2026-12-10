import { describe, expect, it } from "vitest";
import { LAYER_EDITOR } from "../../config/settings";
import type { PaintPrefsBundle } from "../../image/pencil";
import { isSizedTool, toolSizeOf, withToolSize } from "./toolSize";

/** 出厂口径的状态：铅笔 2px，画笔 16px，橡皮 24px（具体值不重要，用例只比较相对关系）。 */
function makeState(): { brushSize: number; paint: PaintPrefsBundle } {
  return {
    brushSize: 3,
    paint: {
      brush: { size: 16, opacity: 100, hardness: 80 },
      eraser: { size: 24, opacity: 100, hardness: 60 },
    },
  };
}

describe("isSizedTool", () => {
  it("只有铅笔/画笔/橡皮有笔刷大小", () => {
    expect(isSizedTool("pencil")).toBe(true);
    expect(isSizedTool("brush")).toBe(true);
    expect(isSizedTool("eraser")).toBe(true);
    expect(isSizedTool("move")).toBe(false);
  });
});

describe("toolSizeOf", () => {
  it("铅笔取 brushSize，范围是铅笔范围", () => {
    const s = makeState();
    expect(toolSizeOf("pencil", s)).toEqual({
      size: 3,
      min: LAYER_EDITOR.pencilMinPx,
      max: LAYER_EDITOR.pencilMaxPx,
    });
  });

  it("画笔取 paint.brush.size，橡皮取 paint.eraser.size，范围都是 paint 范围", () => {
    const s = makeState();
    expect(toolSizeOf("brush", s)).toEqual({
      size: 16,
      min: LAYER_EDITOR.paintMinPx,
      max: LAYER_EDITOR.paintMaxPx,
    });
    expect(toolSizeOf("eraser", s)).toEqual({
      size: 24,
      min: LAYER_EDITOR.paintMinPx,
      max: LAYER_EDITOR.paintMaxPx,
    });
  });

  it("非笔类工具返回 null", () => {
    expect(toolSizeOf("move", makeState())).toBeNull();
  });
});

describe("withToolSize", () => {
  it("橡皮只改 paint.eraser.size：画笔与 brushSize 不变（锁住选项栏绑错的 bug）", () => {
    const s = makeState();
    const patch = withToolSize("eraser", s, 40);
    expect(patch).not.toBeNull();
    expect(patch).toHaveProperty("paint");
    expect(patch).not.toHaveProperty("brushSize");
    const paint = (patch as { paint: PaintPrefsBundle }).paint;
    expect(paint.eraser.size).toBe(40);
    expect(paint.brush).toEqual(s.paint.brush);
    expect(paint.eraser.opacity).toBe(s.paint.eraser.opacity);
    expect(paint.eraser.hardness).toBe(s.paint.eraser.hardness);
  });

  it("画笔只改 paint.brush.size，橡皮与 brushSize 不变", () => {
    const s = makeState();
    const paint = (withToolSize("brush", s, 30) as { paint: PaintPrefsBundle }).paint;
    expect(paint.brush.size).toBe(30);
    expect(paint.eraser).toEqual(s.paint.eraser);
  });

  it("铅笔只改 brushSize", () => {
    const s = makeState();
    expect(withToolSize("pencil", s, 9)).toEqual({ brushSize: 9 });
  });

  it("超出范围被夹住（铅笔与 paint 各自的范围）", () => {
    const s = makeState();
    expect(withToolSize("pencil", s, 1e9)).toEqual({ brushSize: LAYER_EDITOR.pencilMaxPx });
    expect(withToolSize("pencil", s, -5)).toEqual({ brushSize: LAYER_EDITOR.pencilMinPx });
    const big = (withToolSize("eraser", s, 1e9) as { paint: PaintPrefsBundle }).paint;
    expect(big.eraser.size).toBe(LAYER_EDITOR.paintMaxPx);
    const small = (withToolSize("brush", s, -1) as { paint: PaintPrefsBundle }).paint;
    expect(small.brush.size).toBe(LAYER_EDITOR.paintMinPx);
  });

  it("小数取整", () => {
    const s = makeState();
    expect(withToolSize("pencil", s, 7.4)).toEqual({ brushSize: 7 });
    expect(withToolSize("pencil", s, 7.6)).toEqual({ brushSize: 8 });
  });

  it("不修改传入的 state（返回新对象）", () => {
    const s = makeState();
    const before = structuredClone(s);
    const patch = withToolSize("brush", s, 50) as { paint: PaintPrefsBundle };
    expect(s).toEqual(before);
    expect(patch.paint).not.toBe(s.paint);
    expect(patch.paint.brush).not.toBe(s.paint.brush);
  });

  it("非笔类工具返回 null", () => {
    expect(withToolSize("move", makeState(), 10)).toBeNull();
  });
});
