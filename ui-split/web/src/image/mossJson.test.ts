import { describe, expect, it } from "vitest";
import {
  applyOcclusion,
  checkLayout,
  clampMoveRect,
  clampRect,
  emptyLayoutDoc,
  newItem,
  nextItemId,
  overlapPairs,
  parseLayoutDoc,
  rescaleBoxes,
  resizeRect,
  serializeDoc,
  snapRect,
  type LayoutDoc,
} from "./mossJson";

describe("mossJson 结构化版面", () => {
  it("parseLayoutDoc 解析结构化 LayoutDoc，保留所有标准字段并剥离非法散键", () => {
    const raw = JSON.stringify({
      width: 384,
      height: 816,
      style: "flat",
      vertical: false,
      characters: ["hero"],
      summary: { caption: "登录页", meta: ["ui"], canvas: "single", palette: ["#112233"] },
      items: [
        {
          id: "m01",
          label: "text",
          caption: "Title",
          rect: { x: 40, y: 32, w: 300, h: 48 },
          text: "PLAY",
          tags: ["title"],
          palette: ["#fff", "#000"],
          note: "主标题",
          size: 32,
          font: "sans-serif",
          bubble: "none",
          extraJunk: "should-be-dropped",
        },
        {
          id: "m02",
          label: "character",
          caption: "Hero",
          rect: { x: 80, y: 120, w: 200, h: 300 },
          character: "hero",
          characterTag: "c1",
          camera: "medium",
        },
      ],
    });
    const res = parseLayoutDoc(raw);
    expect(res.error).toBeUndefined();
    expect(res.parsed?.foreign).toBe(false);
    if (!res.parsed || res.parsed.foreign) throw new Error("expected structured doc");
    const { doc } = res.parsed;
    expect(doc.width).toBe(384);
    expect(doc.height).toBe(816);
    expect(doc.style).toBe("flat");
    expect(doc.vertical).toBe(false);
    expect(doc.characters).toEqual(["hero"]);
    expect(doc.items[0]).toEqual({
      id: "m01",
      label: "text",
      caption: "Title",
      rect: { x: 40, y: 32, w: 300, h: 48 },
      text: "PLAY",
      tags: ["title"],
      palette: ["#fff", "#000"],
      note: "主标题",
      size: 32,
      font: "sans-serif",
      bubble: "none",
    });
    expect("extraJunk" in doc.items[0]).toBe(false);
    expect(doc.items[1].characterTag).toBe("c1");
    expect(JSON.parse(serializeDoc(doc))).toEqual(doc);
  });

  it("parseLayoutDoc 拒绝缺少 rect 的非结构化输入（不留旧格式兼容垫片）", () => {
    const legacy = JSON.stringify({
      width: 384,
      height: 816,
      summary: { caption: "old" },
      items: [{ label: "object", caption: "old-item", legacyBox: [0, 0, 100, 100] }],
    });
    const res = parseLayoutDoc(legacy);
    expect(res.parsed?.foreign).toBe(true);
  });

  it("parseLayoutDoc 传目标画布尺寸时等比重映射 rect 与 size", () => {
    const raw = JSON.stringify({
      width: 512,
      height: 512,
      summary: { caption: "s" },
      items: [{ id: "m01", label: "text", caption: "t", text: "hi", size: 20, rect: { x: 10, y: 20, w: 100, h: 40 } }],
    });
    const res = parseLayoutDoc(raw, { w: 1024, h: 1024 });
    if (!res.parsed || res.parsed.foreign) throw new Error("expected structured doc");
    expect(res.parsed.doc.width).toBe(1024);
    expect(res.parsed.doc.items[0].rect).toEqual({ x: 20, y: 40, w: 200, h: 80 });
    expect(res.parsed.doc.items[0].size).toBe(40);
  });

  it("nextItemId 与 newItem 分配不冲突的 mNN 编号", () => {
    expect(nextItemId([])).toBe("m01");
    expect(nextItemId([{ id: "m01" }, { id: "m02" }])).toBe("m03");
    expect(nextItemId([{ id: "m01" }, { id: "m05" }])).toBe("m06");
    expect(nextItemId([{ id: "m09" }])).toBe("m10");

    const doc = emptyLayoutDoc(512, 512);
    const a = newItem(doc, "object");
    expect(a.id).toBe("m01");
    expect(a.rect.w).toBeGreaterThan(0);
    expect(a.rect.h).toBeGreaterThan(0);

    const b = newItem({ ...doc, items: [a] }, "text");
    expect(b.id).toBe("m02");
    expect(b.text).toBe("");
  });

  it("clampRect / clampMoveRect / resizeRect / snapRect 直接操作 rect", () => {
    expect(clampRect({ x: -10, y: 20, w: 50, h: 30 }, 100, 100)).toEqual({ x: 0, y: 20, w: 40, h: 30 });
    // 移动贴边时保持宽高不压扁
    expect(clampMoveRect({ x: 80, y: 90, w: 40, h: 30 }, 100, 100)).toEqual({ x: 60, y: 70, w: 40, h: 30 });
    // 缩放西边 +10：x+10, w-10
    expect(resizeRect({ x: 20, y: 30, w: 80, h: 50 }, "w", 10, 0)).toEqual({ x: 30, y: 30, w: 70, h: 50 });
    // 吸附到画布中线（w=200 → 中线 100）
    const snapped = snapRect({ x: 48, y: 10, w: 100, h: 40 }, null, [], 200, 200, 6);
    expect(snapped.rect).toEqual({ x: 50, y: 10, w: 100, h: 40 });
    expect(snapped.guides).toContainEqual({ x: 100 });
  });

  it("rescaleBoxes / overlapPairs / applyOcclusion / checkLayout 使用 rect", () => {
    const doc: LayoutDoc = {
      width: 512,
      height: 512,
      summary: { caption: "scene" },
      items: [
        { id: "m01", label: "object", caption: "bg", rect: { x: 0, y: 0, w: 512, h: 512 } },
        { id: "m02", label: "object", caption: "big", rect: { x: 40, y: 40, w: 200, h: 200 } },
        { id: "m03", label: "text", caption: "small", text: "OK", rect: { x: 180, y: 180, w: 120, h: 60 } },
      ],
    };
    const scaled = rescaleBoxes(doc.items, { w: 512, h: 512 }, { w: 1024, h: 512 });
    expect(scaled[1].rect).toEqual({ x: 80, y: 40, w: 400, h: 200 });
    expect(scaled[1].id).toBe("m02");

    const pairs = overlapPairs(doc);
    expect(pairs).toEqual([{ front: 1, back: 2 }]);
    const occluded = applyOcclusion(doc, 1, 2);
    expect(occluded.items[1].caption).toContain("In front of the text block #3");

    const chk = checkLayout(doc);
    expect(chk.errors).toEqual([]);
    expect(chk.warnings).toEqual([]);
  });
});
