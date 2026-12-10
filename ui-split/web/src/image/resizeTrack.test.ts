import { describe, expect, it } from "vitest";
import { emptyDoc } from "./layerDoc";
import { resizeChanged, trackCanvasResize, trackImageResize } from "./resizeTrack";

describe("resizeTrack", () => {
  it("没改过尺寸 = 无轨迹、未变", () => {
    expect(resizeChanged(emptyDoc(112, 112))).toBe(false);
  });

  it("图像大小 8×：原画面铺满新画布，记下模式", () => {
    const d = emptyDoc(112, 112);
    const t = trackImageResize(d, 896, 896, "nearest");
    expect(t.origin).toEqual({ w: 112, h: 112 });
    expect(t.rect).toEqual({ x: 0, y: 0, w: 896, h: 896 });
    expect(t.resample).toBe("nearest");
    expect(resizeChanged({ ...d, canvas: { ...d.canvas, w: 896, h: 896 }, resizeTrack: t })).toBe(true);
  });

  it("画布大小再图像大小：平移量随后续缩放一起放大", () => {
    const d0 = emptyDoc(100, 100);
    const t1 = trackCanvasResize(d0, 10, 20);
    const d1 = { ...d0, canvas: { ...d0.canvas, w: 120, h: 140 }, resizeTrack: t1 };
    const t2 = trackImageResize(d1, 240, 280, "bilinear");
    expect(t2.origin).toEqual({ w: 100, h: 100 });
    expect(t2.rect).toEqual({ x: 20, y: 40, w: 200, h: 200 });
    expect(t2.resample).toBe("bilinear");
  });

  it("改了又改回原尺寸 = 未变", () => {
    const d0 = emptyDoc(64, 64);
    const t1 = trackImageResize(d0, 128, 128, "nearest");
    const d1 = { ...d0, canvas: { ...d0.canvas, w: 128, h: 128 }, resizeTrack: t1 };
    const t2 = trackImageResize(d1, 64, 64, "nearest");
    expect(resizeChanged({ ...d0, resizeTrack: t2 })).toBe(false);
  });
});
