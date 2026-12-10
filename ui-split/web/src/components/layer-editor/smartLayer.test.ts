import { describe, expect, it } from "vitest";
import {
  emptyDoc,
  isSmartLayer,
  layerAt,
  layerById,
  newSmartLayer,
  rasterizeSmartLayerDoc,
  updateLayer,
} from "../../image/layerDoc";
import { findMaskBoundingBox } from "../../image/removeSplit";
import { pendingLayerBuffers } from "../../image/layerCompose";

describe("智能图层模型与生命周期 (Smart Layer)", () => {
  it("newSmartLayer 构造具有独立高清分辨率与非破坏性特性的智能图层", () => {
    const doc = emptyDoc(1000, 1000);
    const { doc: nextDoc, layer } = newSmartLayer(doc, {
      name: "抠图主体",
      url: "/api/gen?id=cutout.png",
      sourceUrl: "/api/gen?id=cutout_2.5k.png",
      srcW: 2560,
      srcH: 2560,
      x: 100,
      y: 150,
      w: 300,
      h: 300,
      smartParams: { workflowId: "remove-split", maxSampleEdge: 2560 },
    });

    expect(layer.kind).toBe("smart");
    expect(isSmartLayer(layer)).toBe(true);
    expect(layer.sourceUrl).toBe("/api/gen?id=cutout_2.5k.png");
    expect(layer.srcW).toBe(2560);
    expect(layer.srcH).toBe(2560);
    expect(layer.w).toBe(300);
    expect(layer.h).toBe(300);
    expect(layer.smartParams?.workflowId).toBe("remove-split");
    expect(nextDoc.selectedId).toBe(layer.id);
  });

  it("非破坏性缩放：拉大手柄改变画布显示矩形时，原生高清分辨率与原图 URL 丝毫不丢", () => {
    const doc = emptyDoc(1000, 1000);
    const { doc: docWithSmart, layer } = newSmartLayer(doc, {
      name: "智能主体",
      url: "/api/gen?id=cutout.png",
      sourceUrl: "/api/gen?id=cutout_2k.png",
      srcW: 2048,
      srcH: 2048,
      x: 50,
      y: 50,
      w: 200,
      h: 200,
    });

    // 用户在画布上拖拽缩放手柄，将画布显示宽高拉大到 800x800
    const scaledDoc = updateLayer(docWithSmart, layer.id, {
      w: 800,
      h: 800,
      x: 100,
      y: 100,
    });

    const scaledLayer = layerById(scaledDoc, layer.id);
    expect(scaledLayer).toBeDefined();
    expect(scaledLayer?.w).toBe(800);
    expect(scaledLayer?.h).toBe(800);
    // 高清物理源尺寸依然保持 2048x2048，sourceUrl 完好无损
    expect(scaledLayer?.srcW).toBe(2048);
    expect(scaledLayer?.srcH).toBe(2048);
    expect(scaledLayer?.sourceUrl).toBe("/api/gen?id=cutout_2k.png");
    expect(scaledLayer?.kind).toBe("smart");
  });

  it("rasterizeSmartLayerDoc 将智能图层栅格化为普通 pixel 图层，固化为当前画布尺寸", () => {
    const doc = emptyDoc(800, 600);
    const { doc: docWithSmart, layer } = newSmartLayer(doc, {
      name: "智能角色",
      url: "/api/gen?id=cutout.png",
      sourceUrl: "/api/gen?id=cutout_2k.png",
      srcW: 2048,
      srcH: 2048,
      x: 50,
      y: 60,
      w: 250,
      h: 350,
    });

    const rasterizedDoc = rasterizeSmartLayerDoc(docWithSmart, layer.id);
    const rasterizedLayer = layerById(rasterizedDoc, layer.id);

    expect(rasterizedLayer).toBeDefined();
    expect(rasterizedLayer?.kind).toBe("pixel");
    expect(isSmartLayer(rasterizedLayer)).toBe(false);
    expect(rasterizedLayer?.sourceUrl).toBeUndefined();
    expect(rasterizedLayer?.smartParams).toBeUndefined();
    // 物理分辨率固化为当前画布上的显示尺寸 (250x350)
    expect(rasterizedLayer?.srcW).toBe(250);
    expect(rasterizedLayer?.srcH).toBe(350);
    expect(rasterizedLayer?.w).toBe(250);
    expect(rasterizedLayer?.h).toBe(350);
    expect(rasterizedLayer?.edited).toBe(true);
  });

  it("pendingLayerBuffers 能够识别未载入缓冲的智能图层", () => {
    const doc = emptyDoc(500, 500);
    const { doc: docWithSmart } = newSmartLayer(doc, {
      name: "未就绪智能层",
      url: "u",
      srcW: 2048,
      srcH: 2048,
      x: 0,
      y: 0,
      w: 100,
      h: 100,
    });

    // 尚未装入 buffers 时，pendingLayerBuffers 拦截该层
    expect(pendingLayerBuffers(docWithSmart, new Map()).map((l) => l.name)).toEqual(["未就绪智能层"]);

    // 装入缓冲后通过
    const readyBuffers = new Map([[docWithSmart.layers[0].id, {} as HTMLCanvasElement]]);
    expect(pendingLayerBuffers(docWithSmart, readyBuffers)).toEqual([]);
  });

  it("layerAt 能够命中测试智能图层", () => {
    const doc = emptyDoc(800, 600);
    const { doc: docWithSmart, layer } = newSmartLayer(doc, {
      name: "智能物体",
      url: "u",
      srcW: 2048,
      srcH: 2048,
      x: 100,
      y: 100,
      w: 200,
      h: 200,
    });

    // 命中物体内部
    expect(layerAt(docWithSmart, 150, 150)?.id).toBe(layer.id);
    // 未命中物体外部
    expect(layerAt(docWithSmart, 50, 50)).toBeUndefined();
  });
});

describe("findMaskBoundingBox 蒙版像素外接矩形探测", () => {
  it("没涂过的蒙版（全白）返回 null", () => {
    // 新建蒙版是全白 alpha 255；黑笔才是「涂过」（alpha 削到 0）。
    // 空白 = 没有任何透明像素 → 没有目标区 → null。
    const w = 100;
    const h = 100;
    const pixels = new Uint8ClampedArray(w * h * 4);
    for (let i = 0; i < w * h; i += 1) {
      pixels[i * 4] = 255;
      pixels[i * 4 + 1] = 255;
      pixels[i * 4 + 2] = 255;
      pixels[i * 4 + 3] = 255;
    }
    const blankMask = {
      width: w,
      height: h,
      getContext: () => ({
        getImageData: () => ({ data: pixels }),
      }),
    };
    const bbox = findMaskBoundingBox(blankMask, { x: 0, y: 0, w: 100, h: 100 });
    expect(bbox).toBeNull();
  });

  it("探测涂过的（透明）像素并映射到图层画布坐标", () => {
    const w = 100;
    const h = 100;
    // 底：全白（未涂）。涂过的区域：从 (20, 30) 到 (59, 79)，alpha 削到 0（黑笔）。
    const pixels = new Uint8ClampedArray(w * h * 4);
    for (let i = 0; i < w * h; i += 1) {
      pixels[i * 4] = 255;
      pixels[i * 4 + 1] = 255;
      pixels[i * 4 + 2] = 255;
      pixels[i * 4 + 3] = 255;
    }
    for (let y = 30; y <= 79; y += 1) {
      for (let x = 20; x <= 59; x += 1) {
        const idx = (y * w + x) * 4;
        pixels[idx + 3] = 0; // 涂过 = 透明 = 要改
      }
    }

    const mockMask = {
      width: w,
      height: h,
      getContext: () => ({
        getImageData: () => ({ data: pixels }),
      }),
    };

    // 图层在画布上坐标为 x: 200, y: 150, 显示尺寸为 200x200 (放大 2 倍)
    const bbox = findMaskBoundingBox(mockMask, { x: 200, y: 150, w: 200, h: 200 });
    expect(bbox).toBeDefined();
    expect(bbox).toEqual({
      x: 240, // 200 + 20 * 2
      y: 210, // 150 + 30 * 2
      w: 80,  // 40 * 2
      h: 100, // 50 * 2
    });
  });
});
