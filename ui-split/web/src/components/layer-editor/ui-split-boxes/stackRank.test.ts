import { describe, expect, it } from "vitest";
import type { UiSplitElementView } from "../useUiSplitJob";
import { stackRankOf } from "./UiSplitBoxesOverlay";

const el = (id: string, z: number): UiSplitElementView =>
  ({ id, name: id, category: "panel", bbox: { x: 0, y: 0, w: 10, h: 10 }, z, state: "todo", extractable: true, liveState: "todo", blockedBy: [], attempts: [], erasedBy: [], refVariantId: null }) as UiSplitElementView;

describe("stackRankOf", () => {
  it("按元素自带的 z 叠：z 高的在上，清单顺序不影响", () => {
    const rank = stackRankOf([el("e01", 30), el("e02", 10), el("e03", 20)]);
    expect(rank.get("e02")).toBe(1);
    expect(rank.get("e03")).toBe(2);
    expect(rank.get("e01")).toBe(3);
  });

  it("z 相同：清单靠后的在上", () => {
    const rank = stackRankOf([el("e01", 5), el("e02", 5)]);
    expect(rank.get("e02")!).toBeGreaterThan(rank.get("e01")!);
  });
});
