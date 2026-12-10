import { describe, expect, it } from "vitest";
import { docToScreen, fitView, screenToDoc, zoomViewAt, resolveLayerUrl, resolvePixelBuffer, type EditorView } from "./useEditorLoop";
import type { EditorLayer } from "../../image/layerDoc";

/**
 * 视图坐标换算回归。
 *
 * 这一组不是"顺手测一下"：编辑器里画布坐标与屏幕坐标混用的 bug 表现为**画布上一个像素都不出现**
 * （裁剪区在画布位置、内容却画到舞台原点 → 被整块裁光），既不报错也不进类型检查，
 * 只在真跑时暴露。所有绘制/命中必须过这里证明过的两个函数。
 */

const stage = { w: 986, h: 632 };

describe("docToScreen / screenToDoc 互为逆运算", () => {
  it("往返回到原点（含负坐标、出界坐标）", () => {
    const view: EditorView = { cx: 100, cy: 80, zoom: 2 };
    for (const [x, y] of [[0, 0], [200, 160], [-40, 300], [993, -7.5]]) {
      const s = docToScreen(view, stage, x, y);
      const back = screenToDoc(view, stage, s.x, s.y);
      expect(back.x).toBeCloseTo(x, 6);
      expect(back.y).toBeCloseTo(y, 6);
    }
  });

  it("画布中心落在舞台中心；缩放同时作用于宽高", () => {
    const view: EditorView = { cx: 100, cy: 80, zoom: 2 };
    const c = docToScreen(view, stage, view.cx, view.cy);
    expect(c).toEqual({ x: stage.w / 2, y: stage.h / 2 });
    const a = docToScreen(view, stage, 0, 0);
    const b = docToScreen(view, stage, 200, 160);
    expect(b.x - a.x).toBe(400); // 200 画布像素 × zoom 2
    expect(b.y - a.y).toBe(320);
  });
});

describe("fitView", () => {
  it("整张画布装进舞台（留白后仍不越界），并居中在画布中心", () => {
    const canvas = { w: 200, h: 160 };
    const view = fitView(canvas, stage);
    expect(view.cx).toBe(100);
    expect(view.cy).toBe(80);
    const a = docToScreen(view, stage, 0, 0);
    const b = docToScreen(view, stage, 200, 160);
    expect(a.x).toBeGreaterThanOrEqual(0);
    expect(a.y).toBeGreaterThanOrEqual(0);
    expect(b.x).toBeLessThanOrEqual(stage.w);
    expect(b.y).toBeLessThanOrEqual(stage.h);
    // 居中
    expect(a.x).toBeCloseTo(stage.w - b.x, 6);
  });

  it("舞台尺寸为 0 时给可用的兜底（不产出 NaN/Infinity）", () => {
    const view = fitView({ w: 100, h: 100 }, { w: 0, h: 0 });
    expect(Number.isFinite(view.zoom)).toBe(true);
    expect(view.zoom).toBeGreaterThan(0);
  });
});

describe("zoomViewAt 锚点缩放", () => {
  it("指针下的那个画布像素保持不动", () => {
    const view: EditorView = { cx: 100, cy: 80, zoom: 1 };
    const sx = 700;
    const sy = 400;
    const before = screenToDoc(view, stage, sx, sy);
    const next = zoomViewAt(view, stage, sx, sy, 3.5);
    const after = screenToDoc(next, stage, sx, sy);
    expect(after.x).toBeCloseTo(before.x, 6);
    expect(after.y).toBeCloseTo(before.y, 6);
    expect(next.zoom).toBe(3.5);
  });

  it("缩放被夹在 settings.cameraZoom 区间内", () => {
    const view: EditorView = { cx: 0, cy: 0, zoom: 1 };
    expect(zoomViewAt(view, stage, 10, 10, 1e9).zoom).toBeLessThan(1000);
    expect(zoomViewAt(view, stage, 10, 10, 1e-9).zoom).toBeGreaterThan(0.01);
  });
});

describe("resolveLayerUrl 健壮性与自愈", () => {
  it("拦截 draft:// 伪协议，防止浏览器 Failed to fetch", () => {
    expect(resolveLayerUrl("draft://L1")).toBe("");
    expect(resolveLayerUrl("  draft://abc ")).toBe("");
  });

  it("支持裸 variantId（如 奴可梦/.../v0.png）规范解析为 /api/gen?id=...", () => {
    const raw = "奴可梦/img_N046_v2_gen-layer-1794324906933/ref_75f08c46db372568/v0.png";
    const res = resolveLayerUrl(raw);
    expect(res).toContain("/api/gen?id=");
    expect(res).toContain(encodeURIComponent(raw));
  });

  it("直链、blob: 与 /api/ 原样保留", () => {
    expect(resolveLayerUrl("blob:http://localhost/123")).toBe("blob:http://localhost/123");
    expect(resolveLayerUrl("/api/gen?id=foo")).toBe("/api/gen?id=foo");
    expect(resolveLayerUrl("https://example.com/a.png")).toBe("https://example.com/a.png");
  });

  it("草稿像素块地址原样保留，不被当成三段式变体套进 /api/gen（撤销后底图 400 回归）", () => {
    const blob = "/api/layer-draft/blob?screenId=scr_1&hash=b1c6887c96d66e97";
    expect(resolveLayerUrl(blob)).toBe(blob);
  });
});

/**
 * 像素动作落点路由（笔与选区动作共用的单源）。回归：蒙版编辑态下选区删除曾经落到图层位图上，
 * 把层的像素清掉而不是遮蔽蒙版。node 环境没有 DOM，缓冲只比身份，用占位对象即可。
 */
describe("resolvePixelBuffer 落点路由（蒙版编辑态 → 蒙版缓冲）", () => {
  const fakeCanvas = () => ({}) as unknown as HTMLCanvasElement;
  const layer: EditorLayer = {
    id: "L1",
    name: "层",
    url: "u",
    srcW: 10,
    srcH: 10,
    x: 0,
    y: 0,
    w: 10,
    h: 10,
    opacity: 1,
    visible: true,
  };

  it("蒙版编辑的就是该层 → 落蒙版缓冲，target=mask（不碰位图）", () => {
    const base = fakeCanvas();
    const mask = fakeCanvas();
    const r = resolvePixelBuffer(layer, "L1", new Map([["L1", base]]), new Map([["L1", mask]]));
    expect(r).toEqual({ buf: mask, target: "mask" });
  });

  it("非蒙版编辑 → 落位图缓冲，target=base", () => {
    const base = fakeCanvas();
    const r = resolvePixelBuffer(layer, null, new Map([["L1", base]]), new Map());
    expect(r).toEqual({ buf: base, target: "base" });
  });

  it("蒙版编辑的是别的层 → 本层仍落位图（不串层）", () => {
    const base = fakeCanvas();
    const r = resolvePixelBuffer(layer, "OTHER", new Map([["L1", base]]), new Map([["OTHER", fakeCanvas()]]));
    expect(r).toEqual({ buf: base, target: "base" });
  });

  it("蒙版编辑中但蒙版缓冲缺失 → 明确报错，不静默回落位图", () => {
    const r = resolvePixelBuffer(layer, "L1", new Map([["L1", fakeCanvas()]]), new Map());
    expect(r).toBe("该图层的蒙版还没就绪");
  });

  it("位图缓冲还没载入 → 原因文案", () => {
    expect(resolvePixelBuffer(layer, null, new Map(), new Map())).toBe("该图层像素还在载入");
  });
});
