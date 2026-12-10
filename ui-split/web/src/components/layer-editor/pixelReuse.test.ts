import { describe, expect, it } from "vitest";
import type { EditorLayer, LayerDoc } from "../../image/layerDoc";
import {
  bitmapSourceChanged,
  canReuseBitmap,
  canReuseMask,
  maskReusableIds,
  maskSourceChanged,
  retainPixelBuffers,
} from "./pixelReuse";

/**
 * 像素缓冲复用判定回归。
 *
 * 这组测试锁的是 replaceDoc 的核心承诺：来源没变的层拿到**同一个 canvas 对象**（引用相等），
 * 来源变了 / 有未落盘编辑 / 已被删除的层不被沿用。改字段表或判据时必须同步改这里。
 */

function layer(over: Partial<EditorLayer> & { id: string }): EditorLayer {
  return {
    name: over.id,
    url: `/api/gen?id=${over.id}`,
    srcW: 10,
    srcH: 10,
    x: 0,
    y: 0,
    w: 10,
    h: 10,
    opacity: 1,
    visible: true,
    ...over,
  };
}

function doc(layers: EditorLayer[]): LayerDoc {
  return { canvas: { w: 100, h: 100, bg: null }, layers, selectedId: null } as unknown as LayerDoc;
}

/** 判定函数只比身份、不调方法，用普通对象充当 canvas 即可。 */
function fakeCanvas(tag: string): HTMLCanvasElement {
  return { tag } as unknown as HTMLCanvasElement;
}

describe("bitmapSourceChanged：位图来源字段表", () => {
  it("url / sourceUrl / kind 任一不同即变化", () => {
    const base = layer({ id: "a" });
    expect(bitmapSourceChanged(base, layer({ id: "a", url: "/other" }))).toBe(true);
    expect(bitmapSourceChanged(base, layer({ id: "a", sourceUrl: "/hi-res" }))).toBe(true);
    expect(bitmapSourceChanged(base, layer({ id: "a", kind: "smart" }))).toBe(true);
  });

  it("kind 缺省等于 pixel，二者不算变化", () => {
    expect(bitmapSourceChanged(layer({ id: "a" }), layer({ id: "a", kind: "pixel" }))).toBe(false);
  });

  it("只改位置、透明度、名字等非像素字段不算变化", () => {
    const base = layer({ id: "a" });
    expect(bitmapSourceChanged(base, layer({ id: "a", x: 50, opacity: 0.3, name: "改名", visible: false }))).toBe(false);
  });

  it("文字层：重渲染换 url 即视为变化", () => {
    const text = layer({ id: "t", kind: "text", url: "/api/gen?id=r1" });
    expect(bitmapSourceChanged(text, layer({ id: "t", kind: "text", url: "/api/gen?id=r2" }))).toBe(true);
  });
});

describe("maskSourceChanged：蒙版来源字段表", () => {
  it("hasMask 开关或 maskUrl 变化即变化", () => {
    const m = layer({ id: "a", hasMask: true, maskUrl: "/m1" });
    expect(maskSourceChanged(m, layer({ id: "a", hasMask: true, maskUrl: "/m2" }))).toBe(true);
    expect(maskSourceChanged(m, layer({ id: "a", hasMask: false, maskUrl: "/m1" }))).toBe(true);
  });
});

describe("canReuseBitmap / canReuseMask：本地未落盘编辑优先", () => {
  it("旧层不存在（新增层）不能沿用", () => {
    expect(canReuseBitmap(undefined, layer({ id: "a" }))).toBe(false);
  });

  it("来源未变且无编辑可沿用；本地有 edited 则必须重载", () => {
    expect(canReuseBitmap(layer({ id: "a" }), layer({ id: "a" }))).toBe(true);
    expect(canReuseBitmap(layer({ id: "a", edited: true }), layer({ id: "a" }))).toBe(false);
  });

  it("蒙版要求新旧两侧都挂着蒙版，且 maskUrl 不变、无编辑", () => {
    const withMask = layer({ id: "a", hasMask: true, maskUrl: "/m" });
    expect(canReuseMask(withMask, layer({ id: "a", hasMask: true, maskUrl: "/m" }))).toBe(true);
    expect(canReuseMask(withMask, layer({ id: "a", hasMask: true, maskUrl: "/m2" }))).toBe(false);
    expect(canReuseMask(withMask, layer({ id: "a" }))).toBe(false);
    expect(canReuseMask(layer({ id: "a" }), layer({ id: "a", hasMask: true, maskUrl: "/m" }))).toBe(false);
    expect(canReuseMask({ ...withMask, edited: true }, layer({ id: "a", hasMask: true, maskUrl: "/m" }))).toBe(false);
  });
});

describe("retainPixelBuffers：replaceDoc 的缓冲保留", () => {
  it("来源未变的层沿用同一个 canvas 对象（引用相等）", () => {
    const prevLayers = [layer({ id: "a" }), layer({ id: "b" })];
    const bufA = fakeCanvas("a");
    const bufB = fakeCanvas("b");
    const kept = retainPixelBuffers({
      prev: doc(prevLayers),
      next: doc([layer({ id: "a", x: 9 }), layer({ id: "b" })]),
      buffers: new Map([["a", bufA], ["b", bufB]]),
      masks: new Map(),
    });
    expect(kept.buffers.get("a")).toBe(bufA);
    expect(kept.buffers.get("b")).toBe(bufB);
  });

  it("url 变了的层不沿用（由装载 effect 重载）；其它层不受影响", () => {
    const bufA = fakeCanvas("a");
    const bufB = fakeCanvas("b");
    const kept = retainPixelBuffers({
      prev: doc([layer({ id: "a" }), layer({ id: "b" })]),
      next: doc([layer({ id: "a", url: "/new" }), layer({ id: "b" })]),
      buffers: new Map([["a", bufA], ["b", bufB]]),
      masks: new Map(),
    });
    expect(kept.buffers.has("a")).toBe(false);
    expect(kept.buffers.get("b")).toBe(bufB);
  });

  it("新增层没有旧缓冲可沿用；已删除的层缓冲随之释放", () => {
    const bufGone = fakeCanvas("gone");
    const kept = retainPixelBuffers({
      prev: doc([layer({ id: "gone" })]),
      next: doc([layer({ id: "new" })]),
      buffers: new Map([["gone", bufGone]]),
      masks: new Map(),
    });
    expect(kept.buffers.size).toBe(0);
  });

  it("本地有未落盘编辑的层即使 url 没变也重载", () => {
    const buf = fakeCanvas("dirty");
    const kept = retainPixelBuffers({
      prev: doc([layer({ id: "a", edited: true })]),
      next: doc([layer({ id: "a" })]),
      buffers: new Map([["a", buf]]),
      masks: new Map(),
    });
    expect(kept.buffers.has("a")).toBe(false);
  });

  it("蒙版：来源未变则沿用；restoredMasks（草稿恢复）优先", () => {
    const prevMask = fakeCanvas("mask-old");
    const restored = fakeCanvas("mask-restored");
    const prev = doc([layer({ id: "a", hasMask: true, maskUrl: "/m" }), layer({ id: "b", hasMask: true, maskUrl: "/m-b" })]);
    const next = doc([layer({ id: "a", hasMask: true, maskUrl: "/m" }), layer({ id: "b", hasMask: true, maskUrl: "/m-b" })]);
    const kept = retainPixelBuffers({
      prev,
      next,
      buffers: new Map(),
      masks: new Map([["a", prevMask], ["b", fakeCanvas("mask-b")]]),
      restoredMasks: new Map([["b", restored]]),
    });
    expect(kept.masks.get("a")).toBe(prevMask);
    expect(kept.masks.get("b")).toBe(restored);
  });
});

describe("maskReusableIds：applyDraft 据此跳过重复下载蒙版", () => {
  it("来源未变且编辑器里已有蒙版的层进入可复用集合", () => {
    const prev = doc([
      layer({ id: "a", hasMask: true, maskUrl: "/m" }),
      layer({ id: "b", hasMask: true, maskUrl: "/m-old" }),
    ]);
    const next = doc([
      layer({ id: "a", hasMask: true, maskUrl: "/m" }),
      layer({ id: "b", hasMask: true, maskUrl: "/m-new" }),
      layer({ id: "c", hasMask: true, maskUrl: "/m-c" }),
    ]);
    const ids = maskReusableIds({ prev, next, masks: new Map([["a", fakeCanvas("a")], ["b", fakeCanvas("b")]]) });
    expect([...ids]).toEqual(["a"]);
  });

  it("编辑器里没有该层蒙版缓冲时不可复用（即使 url 相同）", () => {
    const prev = doc([layer({ id: "a", hasMask: true, maskUrl: "/m" })]);
    const next = doc([layer({ id: "a", hasMask: true, maskUrl: "/m" })]);
    expect(maskReusableIds({ prev, next, masks: new Map() }).size).toBe(0);
  });
});
