import { describe, expect, it } from "vitest";
import { mergeDownSidesOf, mergedBottomPatch, type EditorLayer } from "./layerDoc";

/** 节点环境没有 DOM：画布用只带尺寸的占位对象，判定逻辑只关心引用身份与是否存在。 */
const canvasOf = (w: number, h: number) => ({ width: w, height: h }) as unknown as HTMLCanvasElement;

/** 最小层：只填判定用到的字段。 */
function layerOf(id: string, over: Partial<EditorLayer> = {}): EditorLayer {
  return { id, name: `层${id}`, x: 0, y: 0, w: 4, h: 4, opacity: 1, visible: true, ...over } as EditorLayer;
}

describe("mergeDownSidesOf：每层各自决定参与合成的蒙版", () => {
  const buf = canvasOf(4, 4);
  const topMask = canvasOf(4, 4);
  const bottomMask = canvasOf(4, 4);
  const noErrors = new Map<string, string>();

  it("上层有启用蒙版：上层用它自己的蒙版，下层无蒙版", () => {
    const top = layerOf("t", { hasMask: true });
    const bottom = layerOf("b");
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf], ["b", buf]]), new Map([["t", topMask]]), noErrors);
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.top.mask).toBe(topMask);
    expect(r.bottom.mask).toBeUndefined();
  });

  it("下层有启用蒙版：下层用它自己的蒙版，上层无蒙版（上下互不影响）", () => {
    const top = layerOf("t");
    const bottom = layerOf("b", { hasMask: true });
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf], ["b", buf]]), new Map([["b", bottomMask]]), noErrors);
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.top.mask).toBeUndefined();
    expect(r.bottom.mask).toBe(bottomMask);
  });

  it("蒙版停用（maskDisabled）：当没有蒙版，即使蒙版缓冲还在，也不参与合成", () => {
    const top = layerOf("t", { hasMask: true, maskDisabled: true });
    const bottom = layerOf("b");
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf], ["b", buf]]), new Map([["t", topMask]]), noErrors);
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.top.mask).toBeUndefined();
  });

  it("蒙版停用且缓冲缺失：不算错误（停用的蒙版不需要像素）", () => {
    const top = layerOf("t", { hasMask: true, maskDisabled: true });
    const bottom = layerOf("b");
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf], ["b", buf]]), new Map(), noErrors);
    expect(r.ok).toBe(true);
  });

  it("两层都有启用蒙版：各用各的，互不串用", () => {
    const top = layerOf("t", { hasMask: true });
    const bottom = layerOf("b", { hasMask: true });
    const r = mergeDownSidesOf(
      top,
      bottom,
      new Map([["t", buf], ["b", buf]]),
      new Map([["t", topMask], ["b", bottomMask]]),
      noErrors
    );
    expect(r.ok).toBe(true);
    if (!r.ok) return;
    expect(r.top.mask).toBe(topMask);
    expect(r.bottom.mask).toBe(bottomMask);
  });

  it("启用蒙版但蒙版像素未载入：显式拒绝，不当成没蒙版", () => {
    const top = layerOf("t", { hasMask: true, name: "顶" });
    const bottom = layerOf("b");
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf], ["b", buf]]), new Map(), noErrors);
    expect(r.ok).toBe(false);
    if (r.ok) return;
    expect(r.reason).toContain("顶");
    expect(r.reason).toContain("蒙版像素还在载入");
  });

  it("启用蒙版载入失败：拒绝并带上失败原因", () => {
    const top = layerOf("t", { hasMask: true, name: "顶" });
    const bottom = layerOf("b");
    const errs = new Map([["t", "蒙版载入失败：404"]]);
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf], ["b", buf]]), new Map(), errs);
    expect(r.ok).toBe(false);
    if (r.ok) return;
    expect(r.reason).toContain("蒙版载入失败：404");
    expect(r.reason).toContain("合并已拒绝");
  });

  it("像素缓冲未载入：拒绝（沿用「还在载入」）", () => {
    const top = layerOf("t");
    const bottom = layerOf("b", { name: "底" });
    const r = mergeDownSidesOf(top, bottom, new Map([["t", buf]]), new Map(), noErrors);
    expect(r.ok).toBe(false);
    if (r.ok) return;
    expect(r.reason).toContain("底");
    expect(r.reason).toContain("像素还在载入");
  });
});

describe("mergedBottomPatch：合并结果是一张普通像素层", () => {
  it("清空蒙版字段、不透明度归 1、几何与源尺寸写入", () => {
    const patch = mergedBottomPatch({ x: 2, y: 3, w: 10, h: 12 }, 10, 12);
    expect(patch).toMatchObject({ x: 2, y: 3, w: 10, h: 12, srcW: 10, srcH: 12, opacity: 1, hasMask: false });
    expect(patch.maskDisabled).toBeUndefined();
    expect(patch.maskUrl).toBeUndefined();
  });
});
