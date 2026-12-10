import { describe, expect, it } from "vitest";
import type { LayoutDoc } from "../../../image/mossJson";
import { addBox, moveBoxLayer, patchBox, removeBox } from "./mossBoxModel";

const doc: LayoutDoc = {
  width: 1024,
  height: 768,
  summary: { caption: "x" },
  items: [
    { id: "m01", label: "object", caption: "a", rect: { x: 0, y: 0, w: 100, h: 100 } },
    { id: "m02", label: "text", caption: "b", rect: { x: 10, y: 10, w: 40, h: 40 }, text: "hi" },
  ],
};

describe("mossBoxModel", () => {
  it("新块自动分配不冲突的 mNN id，既有块原样保留", () => {
    const r = addBox(doc, "character", { x: 1, y: 2, w: 29, h: 38 });
    expect(r.index).toBe(2);
    expect(r.doc.items[2]).toEqual({
      id: "m03",
      label: "character",
      caption: "",
      rect: { x: 1, y: 2, w: 29, h: 38 },
    });
    expect(r.doc.items[0]).toBe(doc.items[0]);

    // 删除中间项后再新建，不复用已存在的最大编号、绝不冲突
    const withGap = removeBox(r.doc, 1); // 剩 m01, m03
    const next = addBox(withGap, "object");
    expect(next.doc.items[2].id).toBe("m04");
  });

  it("删除、上下层与字段改动只换 items，全程保留每个元素的 id", () => {
    expect(removeBox(doc, 0).items.map((i) => i.id)).toEqual(["m02"]);

    const up = moveBoxLayer(doc, 0, 1);
    expect(up.index).toBe(1);
    expect(up.doc.items.map((i) => ({ id: i.id, caption: i.caption }))).toEqual([
      { id: "m02", caption: "b" },
      { id: "m01", caption: "a" },
    ]);
    expect(moveBoxLayer(doc, 1, 1).doc).toBe(doc); // 越界不动

    const p = patchBox(doc, 1, { text: "yo", rect: { x: 20, y: 30, w: 50, h: 60 } });
    expect(p.items[1]).toMatchObject({
      id: "m02",
      label: "text",
      text: "yo",
      rect: { x: 20, y: 30, w: 50, h: 60 },
    });
    expect(p.width).toBe(1024);
  });
});
