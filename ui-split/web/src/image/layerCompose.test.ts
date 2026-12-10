import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { composeDocPngBytes, tightenCanvas } from "./layerCompose";
import { addLayer, emptyDoc, type LayerDoc } from "./layerDoc";

/**
 * 合成本身要 canvas 2d（happy-dom 未启用图形后端），这里只覆盖不依赖 canvas 的
 * 决策函数：紧边画布是纯几何，错一点就会把图层画到界外，值得逐格钉死。
 */

function docOf(layers: Partial<{ x: number; y: number; w: number; h: number; visible: boolean }>[], w = 200, h = 200): LayerDoc {
  let doc = emptyDoc(w, h);
  for (const l of layers) {
    doc = addLayer(doc, {
      name: "层",
      url: `u${doc.layers.length + 1}`,
      srcW: 10,
      srcH: 10,
      x: l.x ?? 0,
      y: l.y ?? 0,
      w: l.w ?? 10,
      h: l.h ?? 10,
      opacity: 1,
      visible: l.visible ?? true,
    }).doc;
  }
  return doc;
}

describe("tightenCanvas 收紧画布", () => {
  it("按可见内容的包围盒收紧，并把坐标平移回原点", () => {
    const doc = docOf([
      { x: 20, y: 30, w: 40, h: 50 },
      { x: 80, y: 10, w: 20, h: 20 },
    ]);
    const next = tightenCanvas(doc);
    // 包围盒 x: 20..100 (w=80)、y: 10..80 (h=70)
    expect(next.canvas).toMatchObject({ w: 80, h: 70 });
    expect(next.layers[0]).toMatchObject({ x: 0, y: 20 });
    expect(next.layers[1]).toMatchObject({ x: 60, y: 0 });
  });

  it("padding 四周各留出，坐标随之平移", () => {
    const doc = docOf([{ x: 20, y: 30, w: 40, h: 50 }]);
    const next = tightenCanvas(doc, 5);
    expect(next.canvas).toMatchObject({ w: 50, h: 60 });
    expect(next.layers[0]).toMatchObject({ x: 5, y: 5 });
  });

  it("隐藏层不参与收紧（不把不可见内容算成画布）", () => {
    const doc = docOf([
      { x: 20, y: 30, w: 40, h: 50 },
      { x: 150, y: 150, w: 40, h: 40, visible: false },
    ]);
    expect(tightenCanvas(doc).canvas).toMatchObject({ w: 40, h: 50 });
  });

  it("没有可见层时原样返回（绝不产出 0 尺寸画布）", () => {
    const doc = docOf([{ x: 10, y: 10, w: 20, h: 20, visible: false }]);
    expect(tightenCanvas(doc)).toBe(doc);
    const empty = emptyDoc(100, 100);
    expect(tightenCanvas(empty)).toBe(empty);
  });

  it("画布底色与选中态保留", () => {
    const doc: LayerDoc = { ...docOf([{ x: 5, y: 5, w: 10, h: 10 }]), canvas: { w: 200, h: 200, bg: "#123456" } };
    expect(tightenCanvas(doc).canvas.bg).toBe("#123456");
  });
});

type DrawOp = { src: string; composite: string; args: number[] };

let drawOps: DrawOp[] = [];

/** 桩 canvas：只记录 drawImage 调用（源标签 + 合成模式 + 坐标），足以断言蒙版是否参与绘制。 */
function makeCanvas(label = "", width = 0, height = 0): HTMLCanvasElement {
  const ctx = {
    globalAlpha: 1,
    globalCompositeOperation: "source-over",
    imageSmoothingEnabled: true,
    imageSmoothingQuality: "low",
    fillStyle: "",
    fillRect() {},
    drawImage(src: { label?: string }, ...args: number[]) {
      drawOps.push({ src: src.label ?? "", composite: ctx.globalCompositeOperation, args });
    },
  };
  const canvas = {
    width,
    height,
    label,
    getContext: () => ctx,
    toBlob: (cb: (b: unknown) => void) => cb({ arrayBuffer: async () => new ArrayBuffer(8) }),
  };
  return canvas as unknown as HTMLCanvasElement;
}

describe("composeDocPngBytes 蒙版取用口径（hasMask 是唯一判据）", () => {
  beforeEach(() => {
    drawOps = [];
    vi.stubGlobal("document", { createElement: () => makeCanvas() });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  function oneLayerDoc(hasMask: boolean): { doc: LayerDoc; id: string } {
    const doc = docOf([{ x: 0, y: 0, w: 10, h: 10 }]);
    const layers = doc.layers.map((l) => ({ ...l, hasMask }));
    return { doc: { ...doc, layers }, id: layers[0].id };
  }

  it("hasMask 为假时，蒙版缓冲残留在 Map 里也不参与合成（与无蒙版导出的绘制序列一致）", async () => {
    const { doc, id } = oneLayerDoc(false);
    const buffers = new Map([[id, makeCanvas("buf", 10, 10)]]);
    const masks = new Map([[id, makeCanvas("mask", 10, 10)]]);

    await composeDocPngBytes(doc, buffers, masks);
    const withResidualMask = drawOps;
    drawOps = [];
    await composeDocPngBytes(doc, buffers);
    const withoutMask = drawOps;

    expect(withResidualMask.some((op) => op.src === "mask")).toBe(false);
    expect(withResidualMask).toEqual(withoutMask);
  });

  it("正向对照：hasMask 为真时蒙版确实以 destination-in 参与合成", async () => {
    const { doc, id } = oneLayerDoc(true);
    const buffers = new Map([[id, makeCanvas("buf", 10, 10)]]);
    const masks = new Map([[id, makeCanvas("mask", 10, 10)]]);

    await composeDocPngBytes(doc, buffers, masks);

    expect(drawOps.some((op) => op.src === "mask" && op.composite === "destination-in")).toBe(true);
  });

  it("蒙版停用（maskDisabled）时不参与合成：保存出来的图与没有蒙版时一致", async () => {
    const { doc, id } = oneLayerDoc(true);
    const disabled: LayerDoc = { ...doc, layers: doc.layers.map((l) => ({ ...l, maskDisabled: true })) };
    const buffers = new Map([[id, makeCanvas("buf", 10, 10)]]);
    const masks = new Map([[id, makeCanvas("mask", 10, 10)]]);

    await composeDocPngBytes(disabled, buffers, masks);
    const withDisabledMask = drawOps;
    drawOps = [];
    await composeDocPngBytes(disabled, buffers);
    const withoutMask = drawOps;

    expect(withDisabledMask.some((op) => op.src === "mask")).toBe(false);
    expect(withDisabledMask).toEqual(withoutMask);
  });
});
