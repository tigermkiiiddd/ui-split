import { describe, expect, it } from "vitest";
import { buildPsdDocument, psdFileNameOf, PsdExportError, type PsdPixel } from "./psdLayers";
import { addLayer, emptyDoc, updateLayer, type LayerDoc } from "./layerDoc";

/**
 * PSD 层映射的纯函数回归：层序方向、不透明度、显隐、位置、蒙版、曲线层、缺像素拒绝。
 * 这些错了不会报错，只会导出一张层序颠倒/少了蒙版的 PSD——所以逐项钉死。
 */

function pixel(w: number, h: number, rgba: [number, number, number, number]): PsdPixel {
  const data = new Uint8ClampedArray(w * h * 4);
  for (let i = 0; i < w * h; i += 1) {
    data[i * 4] = rgba[0];
    data[i * 4 + 1] = rgba[1];
    data[i * 4 + 2] = rgba[2];
    data[i * 4 + 3] = rgba[3];
  }
  return { width: w, height: h, data };
}

function docOf(layers: Parameters<typeof addLayer>[1][], w = 128, h = 96): LayerDoc {
  let doc = emptyDoc(w, h);
  for (const l of layers) doc = addLayer(doc, l).doc;
  return doc;
}

describe("buildPsdDocument：文档 → PSD 层树", () => {
  it("画布尺寸取文档画布；层序自下而上原样（不反转）", () => {
    const doc = docOf([
      { name: "底", url: "u1", srcW: 8, srcH: 8, x: 0, y: 0, w: 8, h: 8, opacity: 1, visible: true },
      { name: "中", url: "u2", srcW: 8, srcH: 8, x: 10, y: 10, w: 8, h: 8, opacity: 1, visible: true },
      { name: "顶", url: "u3", srcW: 8, srcH: 8, x: 20, y: 20, w: 8, h: 8, opacity: 1, visible: true },
    ]);
    const pixels = new Map<string, PsdPixel>([
      [doc.layers[0].id, pixel(8, 8, [1, 2, 3, 255])],
      [doc.layers[1].id, pixel(8, 8, [4, 5, 6, 255])],
      [doc.layers[2].id, pixel(8, 8, [7, 8, 9, 255])],
    ]);
    const node = buildPsdDocument(doc, pixels);
    expect(node.width).toBe(128);
    expect(node.height).toBe(96);
    expect(node.layers.map((l) => l.name)).toEqual(["底", "中", "顶"]);
  });

  it("层名 / 不透明度 / 显隐原样带过去", () => {
    const doc = docOf([
      { name: "半透明隐藏层", url: "u1", srcW: 4, srcH: 4, x: 0, y: 0, w: 4, h: 4, opacity: 0.35, visible: false },
    ]);
    const node = buildPsdDocument(doc, new Map([[doc.layers[0].id, pixel(4, 4, [0, 0, 0, 255])]]));
    expect(node.layers[0]).toMatchObject({ name: "半透明隐藏层", opacity: 0.35, hidden: true });
  });

  it("不透明度越界/NaN 钳到 0..1（PSD 只认 0..1）", () => {
    let doc = docOf([{ name: "a", url: "u1", srcW: 2, srcH: 2, x: 0, y: 0, w: 2, h: 2, opacity: 1, visible: true }]);
    doc = updateLayer(doc, doc.layers[0].id, { opacity: 3 });
    const node = buildPsdDocument(doc, new Map([[doc.layers[0].id, pixel(2, 2, [0, 0, 0, 255])]]));
    expect(node.layers[0].opacity).toBe(1);
    doc = updateLayer(doc, doc.layers[0].id, { opacity: Number.NaN });
    const node2 = buildPsdDocument(doc, new Map([[doc.layers[0].id, pixel(2, 2, [0, 0, 0, 255])]]));
    expect(node2.layers[0].opacity).toBe(1);
  });

  it("位置取层框左上角（可为负，出画布），right/bottom = 左上 + **像素缓冲真实尺寸**", () => {
    const doc = docOf([
      // 显示框被放大 2×（w=16），缓冲仍是 8×8：PSD 要的是像素尺寸
      { name: "放大层", url: "u1", srcW: 8, srcH: 8, x: -5, y: 12, w: 16, h: 16, opacity: 1, visible: true },
    ]);
    const node = buildPsdDocument(doc, new Map([[doc.layers[0].id, pixel(8, 8, [0, 0, 0, 255])]]));
    expect(node.layers[0]).toMatchObject({ left: -5, top: 12, right: 3, bottom: 20 });
  });

  it("缺像素的层明确抛错（绝不静默丢层）", () => {
    const doc = docOf([{ name: "没载入", url: "u1", srcW: 8, srcH: 8, x: 0, y: 0, w: 8, h: 8, opacity: 1, visible: true }]);
    expect(() => buildPsdDocument(doc, new Map())).toThrow(PsdExportError);
    expect(() => buildPsdDocument(doc, new Map())).toThrow(/没载入/);
  });

  it("隐藏层照样导出（PSD 是工程，不是合成图）；但同样要求像素就绪", () => {
    const doc = docOf([{ name: "藏", url: "u1", srcW: 4, srcH: 4, x: 0, y: 0, w: 4, h: 4, opacity: 1, visible: false }]);
    expect(() => buildPsdDocument(doc, new Map())).toThrow(PsdExportError);
  });

  it("蒙版：启用的蒙版随层导出；停用的蒙版不导出（与显影口径一致）", () => {
    let doc = docOf([
      { name: "带蒙版", url: "u1", srcW: 4, srcH: 4, x: 0, y: 0, w: 4, h: 4, opacity: 1, visible: true },
    ]);
    const id = doc.layers[0].id;
    doc = updateLayer(doc, id, { hasMask: true });
    const pixels = new Map([[id, pixel(4, 4, [0, 0, 0, 255])]]);
    const masks = new Map([[id, pixel(4, 4, [255, 255, 255, 255])]]);
    const withMask = buildPsdDocument(doc, pixels, masks);
    expect(withMask.layers[0].mask?.pixel.width).toBe(4);

    doc = updateLayer(doc, id, { maskDisabled: true });
    const disabled = buildPsdDocument(doc, pixels, masks);
    expect(disabled.layers[0].mask).toBeUndefined();
  });

  it("曲线层导出成调整层（LUT 由 curvePoints 现算），不需要像素", () => {
    let doc = emptyDoc(64, 64);
    doc = addLayer(doc, {
      name: "提亮曲线", kind: "curve", curvePoints: [{ x: 0, y: 0 }, { x: 0.5, y: 0.75 }, { x: 1, y: 1 }],
      url: "", srcW: 0, srcH: 0, x: 0, y: 0, w: 64, h: 64, opacity: 1, visible: true,
    }).doc;
    const node = buildPsdDocument(doc, new Map());
    expect(node.layers[0].curvesLut).toBeDefined();
    // 中间调提亮：输入 128 的输出明显高于 128，端点不动
    expect(node.layers[0].curvesLut![0]).toBe(0);
    expect(node.layers[0].curvesLut![128]).toBeGreaterThan(160);
    expect(node.layers[0].curvesLut![255]).toBe(255);
  });

  it("恒等曲线（不生效）不带 LUT：导出成普通空层，不伪造调整", () => {
    let doc = emptyDoc(8, 8);
    doc = addLayer(doc, {
      name: "恒等", kind: "curve", curvePoints: [{ x: 0, y: 0 }, { x: 1, y: 1 }],
      url: "", srcW: 0, srcH: 0, x: 0, y: 0, w: 8, h: 8, opacity: 1, visible: true,
    }).doc;
    const node = buildPsdDocument(doc, new Map());
    expect(node.layers[0].curvesLut).toBeUndefined();
  });
});

describe("psdFileNameOf", () => {
  it("带 .psd 后缀、非法字符换下划线；空名用兜底", () => {
    expect(psdFileNameOf("主界面")).toBe("主界面.psd");
    expect(psdFileNameOf("a/b:c")).toBe("a_b_c.psd");
    expect(psdFileNameOf("x.PSD")).toBe("x.PSD");
    expect(psdFileNameOf("   ")).toBe("画布.psd");
  });
});
