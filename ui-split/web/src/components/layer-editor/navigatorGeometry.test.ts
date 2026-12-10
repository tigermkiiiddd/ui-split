import { describe, expect, it } from "vitest";
import { thumbPointToDoc, thumbSizeOf, viewportRectOnThumb } from "./navigatorGeometry";

describe("thumbSizeOf 缩略图尺寸", () => {
  it("横图以宽为准、竖图以高为准，保持比例", () => {
    expect(thumbSizeOf({ w: 400, h: 200 }, 100)).toMatchObject({ w: 100, h: 50, scale: 0.25 });
    expect(thumbSizeOf({ w: 200, h: 400 }, 100)).toMatchObject({ w: 50, h: 100, scale: 0.25 });
  });

  it("小图放大到盒子里（像素画 32×32 也要看得清）", () => {
    expect(thumbSizeOf({ w: 32, h: 32 }, 160)).toMatchObject({ w: 160, h: 160, scale: 5 });
  });

  it("极端细长图不产出 0 尺寸", () => {
    const t = thumbSizeOf({ w: 8192, h: 1 }, 100);
    expect(t.w).toBe(100);
    expect(t.h).toBeGreaterThanOrEqual(1);
  });
});

describe("viewportRectOnThumb 视口框", () => {
  const thumb = thumbSizeOf({ w: 400, h: 200 }, 100); // scale 0.25

  it("整张画布恰好装进舞台（zoom=1）→ 框覆盖整张缩略图", () => {
    const r = viewportRectOnThumb({ cx: 200, cy: 100, zoom: 1 }, { w: 400, h: 200 }, thumb);
    expect(r).toMatchObject({ x: 0, y: 0, w: 100, h: 50 });
  });

  it("放大 2 倍 → 框缩成一半，中心不变", () => {
    const r = viewportRectOnThumb({ cx: 200, cy: 100, zoom: 2 }, { w: 400, h: 200 }, thumb);
    expect(r.w).toBeCloseTo(50);
    expect(r.h).toBeCloseTo(25);
    expect(r.x + r.w / 2).toBeCloseTo(50);
    expect(r.y + r.h / 2).toBeCloseTo(25);
  });

  it("视图平移出画布时框跟着出界（不夹，大小不变）", () => {
    const r = viewportRectOnThumb({ cx: 600, cy: 100, zoom: 1 }, { w: 400, h: 200 }, thumb);
    expect(r.x).toBeCloseTo(100);
    expect(r.w).toBeCloseTo(100);
  });
});

describe("thumbPointToDoc 点击换算", () => {
  const canvas = { w: 400, h: 200 };
  const thumb = thumbSizeOf(canvas, 100);

  it("缩略图中点 = 画布中点", () => {
    expect(thumbPointToDoc(50, 25, thumb, canvas)).toEqual({ x: 200, y: 100 });
  });

  it("拖出缩略图边界夹回画布范围", () => {
    expect(thumbPointToDoc(-30, 999, thumb, canvas)).toEqual({ x: 0, y: 200 });
    expect(thumbPointToDoc(999, -5, thumb, canvas)).toEqual({ x: 400, y: 0 });
  });
});
