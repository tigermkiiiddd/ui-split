import { describe, expect, it } from "vitest";
import type { UiSplitAttemptView, UiSplitElementView } from "../../useUiSplitJob";
import { batchItemsOf, batchSummary, draftOf } from "./extractDrafts";

function attempt(over: Partial<UiSplitAttemptView> = {}): UiSplitAttemptView {
  return {
    seq: 1,
    op: "extract",
    taskId: "t1",
    variantId: null,
    removalVariantId: null,
    sourceVariantId: null,
    state: "失败",
    cutoutPrompt: "旧抠图词",
    removePrompt: "旧移除词",
    placeRect: null,
    ...over,
  };
}

function el(id: string, over: Partial<UiSplitElementView> = {}): UiSplitElementView {
  return {
    id,
    name: `元素${id}`,
    category: "icon",
    bbox: { x: 0, y: 0, w: 10, h: 10 },
    z: 1,
    state: "todo",
    extractable: true,
    liveState: "todo",
    blockedBy: [],
    attempts: [],
    erasedBy: [],
    refVariantId: null,
    ...over,
  };
}

describe("draftOf", () => {
  it("改过取草稿，没改过取尝试记录，都没有为空", () => {
    expect(draftOf(el("e1"), { e1: { cutout: "新", remove: "" } }, attempt())).toEqual({ cutout: "新", remove: "" });
    expect(draftOf(el("e1"), {}, attempt())).toEqual({ cutout: "旧抠图词", remove: "旧移除词" });
    expect(draftOf(el("e1"), {}, null)).toEqual({ cutout: "", remove: "" });
  });
});

describe("batchItemsOf", () => {
  it("只挑有意提交的：待做、能抠、不在抠、没有待审结果、提示词非空", () => {
    const elements = [
      el("e1"), // 没提示词
      el("e2"), // 有草稿 → 入选
      el("e3", { attempts: [attempt()] }), // 失败过，沿用旧提示词 → 入选
      el("e4", { extractable: false }),
      el("e5", { state: "done" }),
      el("e6", { liveState: "running" }),
      el("e7", { attempts: [attempt({ state: "待判断", variantId: "v1" })] }), // 等你审批
    ];
    const drafts = { e2: { cutout: "金币", remove: "补背景" }, e4: { cutout: "x", remove: "" }, e5: { cutout: "x", remove: "" } };
    const items = batchItemsOf(elements, drafts);
    expect(items.map((i) => i.elementId)).toEqual(["e2", "e3"]);
    expect(items[0]).toEqual({ elementId: "e2", prompt: "金币", removePrompt: "补背景" });
    expect(items[1]).toEqual({ elementId: "e3", prompt: "旧抠图词", removePrompt: "旧移除词" });
  });

  it("纯空白提示词不入选", () => {
    expect(batchItemsOf([el("e1")], { e1: { cutout: "  ", remove: "" } })).toEqual([]);
  });
});

describe("batchSummary", () => {
  it("全成功只说数量，有失败列出后端原因", () => {
    expect(batchSummary([{ elementId: "e1", ok: true }], (id) => id)).toBe("已提交 1 个");
    const s = batchSummary(
      [{ elementId: "e1", ok: true }, { elementId: "e2", ok: false, error: "被上层挡着" }],
      (id) => `名${id}`
    );
    expect(s).toBe("已提交 1 个，1 个没提交：\n· 名e2：被上层挡着");
  });
});
