import { describe, expect, it } from "vitest";
import type { LayerDoc } from "./layerDoc";
import { mergeStepDoc } from "./layerDraftMerge";

function layer(id: string, name: string, opacity = 1) {
  return { id, name, visible: true, opacity, x: 0, y: 0, w: 10, h: 10, url: `/u/${id}`, srcW: 10, srcH: 10 };
}
function doc(layers: ReturnType<typeof layer>[], extra: Partial<LayerDoc> = {}): LayerDoc {
  return { canvas: { w: 100, h: 100, bg: null }, layers, selectedId: layers[0]?.id, ...extra } as unknown as LayerDoc;
}
const ids = (d: LayerDoc) => d.layers.map((l) => l.id);

describe("mergeStepDoc（草稿 CAS 冲突三方合并）", () => {
  it("别人在别的图层上推过步：本步的改动保留，别人新增的图层也保留", () => {
    const base = doc([layer("A", "底图")]);
    const local = doc([layer("A", "底图", 0.5)]); // 人只改了 A 的透明度
    const server = doc([layer("A", "底图"), layer("B", "agent 加的")]); // agent 加了 B
    const r = mergeStepDoc(base, local, server);
    expect(ids(r.doc)).toEqual(["A", "B"]);
    expect(r.doc.layers[0].opacity).toBe(0.5);
    expect(r.conflicts).toEqual([]);
  });

  it("同一图层两边都改了：以本地为准，并记入冲突（图层名）", () => {
    const base = doc([layer("A", "底图")]);
    const local = doc([layer("A", "底图", 0.5)]);
    const server = doc([layer("A", "底图", 0.2)]);
    const r = mergeStepDoc(base, local, server);
    expect(r.doc.layers[0].opacity).toBe(0.5);
    expect(r.conflicts).toEqual(["底图"]);
  });

  it("只有别处改了的图层取最新，本地没碰", () => {
    const base = doc([layer("A", "底图"), layer("B", "b")]);
    const local = doc([layer("A", "底图", 0.5), layer("B", "b")]);
    const server = doc([layer("A", "底图"), layer("B", "b-agent")]);
    const r = mergeStepDoc(base, local, server);
    expect(r.doc.layers.find((l) => l.id === "A")!.opacity).toBe(0.5);
    expect(r.doc.layers.find((l) => l.id === "B")!.name).toBe("b-agent");
  });

  it("本地删除的图层：别处没改则删掉", () => {
    const base = doc([layer("A", "a"), layer("B", "b")]);
    const local = doc([layer("A", "a")]);
    const server = doc([layer("A", "a"), layer("B", "b")]);
    expect(ids(mergeStepDoc(base, local, server).doc)).toEqual(["A"]);
  });

  it("本地改了顺序取本地顺序；没改顺序取最新顺序", () => {
    const base = doc([layer("A", "a"), layer("B", "b")]);
    const reordered = doc([layer("B", "b"), layer("A", "a")]);
    expect(ids(mergeStepDoc(base, reordered, base).doc)).toEqual(["B", "A"]);
    const serverNew = doc([layer("A", "a"), layer("B", "b"), layer("C", "c")]);
    expect(ids(mergeStepDoc(base, base, serverNew).doc)).toEqual(["A", "B", "C"]);
  });

  it("画布尺寸只在本地改了时取本地", () => {
    const base = doc([layer("A", "a")]);
    const local = doc([layer("A", "a")], { canvas: { w: 200, h: 100, bg: null } } as Partial<LayerDoc>);
    const r = mergeStepDoc(base, local, base);
    expect(r.doc.canvas.w).toBe(200);
  });
});
