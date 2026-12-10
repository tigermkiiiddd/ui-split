import { describe, expect, it } from "vitest";
import {
  applyResampleSmoothing,
  DEFAULT_RESAMPLE_MODE,
  isResampleMode,
  loadResampleMode,
  modeForDraw,
  RESAMPLE_OPTIONS,
} from "./resample";

/** 只记录平滑相关属性的假上下文（node 环境没有 canvas）。 */
function fakeCtx() {
  return { imageSmoothingEnabled: true, imageSmoothingQuality: "low" as "low" | "medium" | "high" };
}

describe("resample 模式", () => {
  it("默认 = 邻近（像素画硬边）", () => {
    expect(DEFAULT_RESAMPLE_MODE).toBe("nearest");
    // node 环境无 window：读偏好必须回落默认而不是抛错
    expect(loadResampleMode()).toBe("nearest");
  });

  it("下拉三档齐全，且含要求的三个名称", () => {
    expect(RESAMPLE_OPTIONS.map((o) => o.mode)).toEqual(["nearest", "bilinear", "bicubic"]);
    expect(RESAMPLE_OPTIONS[0].label).toContain("Nearest Neighbor");
    expect(RESAMPLE_OPTIONS[1].label).toContain("Bilinear");
    expect(RESAMPLE_OPTIONS[2].label).toContain("Bicubic");
  });

  it("isResampleMode 只认三个合法值", () => {
    expect(isResampleMode("bilinear")).toBe(true);
    expect(isResampleMode("lanczos")).toBe(false);
    expect(isResampleMode(null)).toBe(false);
  });

  it("等大绘制一律邻近（缩放与否的判据）", () => {
    expect(modeForDraw("bicubic", 10, 10, 10, 10)).toBe("nearest");
    expect(modeForDraw("bilinear", 10, 10, 20, 10)).toBe("bilinear");
  });

  it("邻近 = 关平滑；双线性 = 开平滑 low；两次立方 = 开平滑 high", () => {
    const c = fakeCtx();
    applyResampleSmoothing(c as unknown as CanvasRenderingContext2D, "nearest");
    expect(c.imageSmoothingEnabled).toBe(false);

    applyResampleSmoothing(c as unknown as CanvasRenderingContext2D, "bilinear");
    expect(c.imageSmoothingEnabled).toBe(true);
    expect(c.imageSmoothingQuality).toBe("low");

    applyResampleSmoothing(c as unknown as CanvasRenderingContext2D, "bicubic");
    expect(c.imageSmoothingEnabled).toBe(true);
    expect(c.imageSmoothingQuality).toBe("high");
  });
});
