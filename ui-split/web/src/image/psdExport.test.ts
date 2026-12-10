import { beforeAll, describe, expect, it } from "vitest";
import { initializeCanvas, readPsd } from "ag-psd";
import { encodePsd, verifyPsdBytes } from "./psdExport";
import { buildPsdDocument, type PsdPixel } from "./psdLayers";
import { addLayer, emptyDoc, updateLayer, type LayerDoc } from "./layerDoc";

/**
 * 读回验证在 node 环境跑（与其它纯函数测试同环境）：ag-psd 的读取端默认用
 * document.createElement('canvas') 造 ImageData，这里注入一个最小实现——
 * **只用于测试读回**，产品代码在浏览器里用真 canvas（psdExport.downloadPsd/pixelOfCanvas）。
 */
beforeAll(() => {
  initializeCanvas(
    (w: number, h: number) => ({ width: w, height: h, getContext: () => null }) as unknown as HTMLCanvasElement,
    (w: number, h: number) => ({ width: w, height: h, data: new Uint8ClampedArray(w * h * 4) }) as ImageData
  );
});

/**
 * PSD 字节级回归：写出的字节要能被真正的 PSD 解读器（ag-psd 的 readPsd，与 Photoshop 同格式）
 * 读回同样的画布尺寸、层序、层名、显隐、不透明度、位置、像素、蒙版与曲线调整。
 *
 * 这层测试的意义：psdLayers 只证明"映射对"，这里证明"写出来的**格式**也对"——
 * 曾经最可能的翻车是层序方向（PSD 里 children 自下而上）与 PSD 最小层尺寸校验。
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

function docOf(layers: Parameters<typeof addLayer>[1][], w = 16, h = 12): LayerDoc {
  let doc = emptyDoc(w, h);
  for (const l of layers) doc = addLayer(doc, l).doc;
  return doc;
}

function readBack(bytes: Uint8Array) {
  return readPsd(bytes, { useImageData: true });
}

describe("encodePsd：写出的 PSD 能被读回", () => {
  it("画布尺寸 / 层序 / 层名 / 显隐 / 不透明度 / 位置 / 像素逐层保持", () => {
    const doc = docOf([
      { name: "底", url: "u1", srcW: 16, srcH: 12, x: 0, y: 0, w: 16, h: 12, opacity: 1, visible: true },
      { name: "红块", url: "u2", srcW: 4, srcH: 3, x: 3, y: 2, w: 4, h: 3, opacity: 0.5, visible: true },
      { name: "隐藏", url: "u3", srcW: 2, srcH: 2, x: -1, y: 5, w: 2, h: 2, opacity: 1, visible: false },
    ]);
    const pixels = new Map<string, PsdPixel>([
      [doc.layers[0].id, pixel(16, 12, [0, 255, 0, 255])],
      [doc.layers[1].id, pixel(4, 3, [255, 0, 0, 200])],
      [doc.layers[2].id, pixel(2, 2, [0, 0, 255, 255])],
    ]);
    const bytes = encodePsd(buildPsdDocument(doc, pixels));
    const psd = readBack(bytes);

    expect(psd.width).toBe(16);
    expect(psd.height).toBe(12);
    expect(psd.children?.map((c) => c.name)).toEqual(["底", "红块", "隐藏"]);

    const [bottom, red, hidden] = psd.children!;
    expect(bottom).toMatchObject({ left: 0, top: 0, right: 16, bottom: 12, opacity: 1, hidden: false });
    // 不透明度是 0..255 存盘 → 读回 128/255
    expect(red.opacity).toBeCloseTo(0.5, 2);
    expect(red).toMatchObject({ left: 3, top: 2, right: 7, bottom: 5 });
    expect(hidden).toMatchObject({ left: -1, top: 5, hidden: true });

    // 像素内容逐层保持（含半透明 alpha 与负坐标层）
    const redPixels = red.imageData!;
    expect([redPixels.width, redPixels.height]).toEqual([4, 3]);
    expect([redPixels.data[0], redPixels.data[1], redPixels.data[2], redPixels.data[3]]).toEqual([255, 0, 0, 200]);
    const hiddenPixels = hidden.imageData!;
    expect([hiddenPixels.data[0], hiddenPixels.data[1], hiddenPixels.data[2]]).toEqual([0, 0, 255]);
  });

  it("图层蒙版随层写出并能读回（灰度值与位置）", () => {
    let doc = docOf([{ name: "带蒙版", url: "u1", srcW: 4, srcH: 4, x: 2, y: 1, w: 4, h: 4, opacity: 1, visible: true }]);
    const id = doc.layers[0].id;
    doc = updateLayer(doc, id, { hasMask: true });
    const pixels = new Map([[id, pixel(4, 4, [9, 9, 9, 255])]]);
    // 蒙版缓冲：白 + alpha 口径（左半透明显影、右半遮蔽）——PSD 读第 0 通道即显影度
    const maskData = new Uint8ClampedArray(4 * 4 * 4);
    for (let y = 0; y < 4; y += 1) {
      for (let x = 0; x < 4; x += 1) {
        const v = x < 2 ? 255 : 0;
        const i = (y * 4 + x) * 4;
        maskData[i] = v;
        maskData[i + 1] = v;
        maskData[i + 2] = v;
        maskData[i + 3] = 255;
      }
    }
    const masks = new Map([[id, { width: 4, height: 4, data: maskData }]]);
    const bytes = encodePsd(buildPsdDocument(doc, pixels, masks));
    const psd = readBack(bytes);

    const layer = psd.children![0];
    expect(layer.mask).toBeDefined();
    expect(layer.mask).toMatchObject({ left: 2, top: 1, right: 6, bottom: 5 });
    const maskPixels = layer.mask!.imageData!;
    expect([maskPixels.width, maskPixels.height]).toEqual([4, 4]);
    // 灰度通道：左半 255（显露）、右半 0（遮蔽）
    expect(maskPixels.data[0]).toBe(255);
    expect(maskPixels.data[3 * 4]).toBe(0);
  });

  it("曲线调整层写入 adjustment（LUT 256 项），读回 type=curves", () => {
    let doc = emptyDoc(8, 8);
    doc = addLayer(doc, {
      name: "提亮", kind: "curve", curvePoints: [{ x: 0, y: 0 }, { x: 0.5, y: 0.75 }, { x: 1, y: 1 }],
      url: "", srcW: 0, srcH: 0, x: 0, y: 0, w: 8, h: 8, opacity: 1, visible: true,
    }).doc;
    const bytes = encodePsd(buildPsdDocument(doc, new Map()));
    const psd = readBack(bytes);
    const layer = psd.children![0];
    expect(layer.name).toBe("提亮");
    expect(layer.adjustment?.type).toBe("curves");
    const adjustment = layer.adjustment as { type: string; values?: number[][] };
    expect(adjustment.values?.[0]?.length).toBe(256);
    expect(adjustment.values?.[0]?.[0]).toBe(0);
    expect(adjustment.values?.[0]?.[128]).toBeGreaterThan(160);
    expect(adjustment.values?.[0]?.[255]).toBe(255);
  });

  it("空文档（没有层）：写出合法 PSD、尺寸正确；ag-psd 会补一个空占位层（格式要求层列表非空）", () => {
    const doc = emptyDoc(6, 5);
    const bytes = encodePsd(buildPsdDocument(doc, new Map()));
    const psd = readBack(bytes);
    expect(psd.width).toBe(6);
    expect(psd.height).toBe(5);
    // ag-psd 在层列表为空时补一个占位层（PSD 的图层信息段不允许 0 层）；
    // 它没有像素、没有名字，不是我们伪造出来的内容层。
    expect((psd.children ?? []).length).toBeLessThanOrEqual(1);
    for (const child of psd.children ?? []) expect(child.imageData).toBeUndefined();
  });
});

describe("verifyPsdBytes：写回自检", () => {
  it("尺寸与层名一致 = 通过", () => {
    const doc = docOf([
      { name: "a", url: "u1", srcW: 4, srcH: 4, x: 0, y: 0, w: 4, h: 4, opacity: 1, visible: true },
    ]);
    const node = buildPsdDocument(doc, new Map([[doc.layers[0].id, pixel(4, 4, [1, 1, 1, 255])]]));
    const bytes = encodePsd(node);
    expect(() => verifyPsdBytes(bytes, { width: 16, height: 12, layerNames: ["a"] })).not.toThrow();
  });

  it("期望与实际不符 = 报错（错误不吞）", () => {
    const doc = docOf([{ name: "a", url: "u1", srcW: 4, srcH: 4, x: 0, y: 0, w: 4, h: 4, opacity: 1, visible: true }]);
    const bytes = encodePsd(buildPsdDocument(doc, new Map([[doc.layers[0].id, pixel(4, 4, [1, 1, 1, 255])]])));
    expect(() => verifyPsdBytes(bytes, { width: 99, height: 12, layerNames: ["a"] })).toThrow(/自检失败/);
    expect(() => verifyPsdBytes(bytes, { width: 16, height: 12, layerNames: ["b"] })).toThrow(/自检失败/);
  });
});
