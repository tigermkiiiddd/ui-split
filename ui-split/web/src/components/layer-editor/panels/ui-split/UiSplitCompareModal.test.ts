// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UiSplitAttemptView, UiSplitElementView } from "../../useUiSplitJob";
import { UiSplitElementDetail } from "./UiSplitElementDetail";
import { ATTEMPT_STATE } from "./uiSplitViewModel";

function makeAttempt(over: Partial<UiSplitAttemptView> = {}): UiSplitAttemptView {
  return {
    seq: 1,
    op: "extract",
    taskId: "t1",
    variantId: "cut-v1",
    removalVariantId: "rem-v1",
    sourceVariantId: "src-v1",
    state: ATTEMPT_STATE.adopted,
    cutoutPrompt: "icon",
    removePrompt: "",
    placeRect: { x: 100, y: 100, w: 200, h: 100 },
    ...over,
  };
}

function makeElement(over: Partial<UiSplitElementView> = {}): UiSplitElementView {
  return {
    id: "e01",
    name: "双剑徽章",
    category: "icon",
    bbox: { x: 100, y: 100, w: 200, h: 100 },
    z: 1,
    state: "done",
    extractable: true,
    liveState: "done",
    accepted: { seq: 2 },
    abandonReason: null,
    blockedBy: [],
    attempts: [
      makeAttempt({ seq: 1, variantId: "cut-v1", removalVariantId: "rem-v1", sourceVariantId: "src-v1", state: ATTEMPT_STATE.replaced }),
      makeAttempt({ seq: 2, variantId: "cut-v2", removalVariantId: "rem-v2", sourceVariantId: "src-v2", state: ATTEMPT_STATE.adopted }),
    ],
    erasedBy: [],
    refVariantId: "bg-cur",
    ...over,
  };
}

describe("UiSplitCompareModal 四格大图对比弹窗", () => {
  let root: Root;
  let host: HTMLDivElement;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
  });

  afterEach(() => {
    act(() => root.unmount());
    host.remove();
  });

  const renderDetail = (
    element: UiSplitElementView,
    attemptPick: number | null = null,
    onPickAttempt = vi.fn()
  ) => {
    act(() => {
      root.render(
        createElement(UiSplitElementDetail, {
          element,
          source: { variantId: "src-main", width: 1000, height: 500 },
          attemptPick,
          onPickAttempt,
          onLocate: () => {},
          drafts: {},
          onDraftChange: () => {},
        })
      );
    });
    return onPickAttempt;
  };

  it("点非空小格以 portal 弹出单图大图，原图分辨率不带缩略 w 参数；空槽不可点", () => {
    const partial = makeElement({
      attempts: [makeAttempt({ seq: 1, variantId: "cut-hd", removalVariantId: null })],
    });
    renderDetail(partial);

    // 移除底图格为空槽：必须是不可点击的 div，不是 button
    const emptyRemoval = host.querySelector('[data-slot="removal"]')!;
    expect(emptyRemoval.tagName).toBe("DIV");

    // 抠图格有图：是 button，点击后经 createPortal 挂在 document.body（不在 host 内）
    const cutoutThumb = host.querySelector('button[data-slot="cutout"]') as HTMLButtonElement;
    expect(cutoutThumb).toBeTruthy();
    expect(cutoutThumb.title).toContain("点击查看大图");

    act(() => {
      cutoutThumb.click();
    });

    const dialog = document.body.querySelector('.ui-split-cmp-modal[role="dialog"]');
    expect(dialog).toBeTruthy();
    expect(host.contains(dialog)).toBe(false);

    // 默认单图模式展示所点格（cutout），且取原图（不带 w=256）
    const stage = dialog!.querySelector('.ui-split-cmp-stage[data-slot="cutout"]')!;
    expect(stage).toBeTruthy();
    expect(stage.classList.contains("ui-split-checker-lg")).toBe(true);
    const img = stage.querySelector("img") as HTMLImageElement;
    expect(img.getAttribute("src")).toBe("/api/gen?id=cut-hd");
    expect(img.getAttribute("src")).not.toContain("w=");
  });

  it("单图支持 ←/→ 切格、一键切四格 2×2 并排（参照与移除严格同 viewBox 对齐）、顶栏切尝试与 ESC/遮罩关闭", () => {
    const el = makeElement();
    const onPickAttempt = renderDetail(el, 1);

    const refThumb = host.querySelector('button[data-slot="ref"]') as HTMLButtonElement;
    act(() => refThumb.click());

    const dialog = () => document.body.querySelector('.ui-split-cmp-modal[role="dialog"]')!;
    expect(dialog().querySelector('.ui-split-cmp-stage[data-slot="ref"]')).toBeTruthy();

    // 键盘 → 切到 cutout，再 → 切到 alpha
    act(() => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }));
    });
    expect(dialog().querySelector('.ui-split-cmp-stage[data-slot="cutout"]')).toBeTruthy();

    act(() => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }));
    });
    const alphaStage = dialog().querySelector('.ui-split-cmp-stage[data-slot="alpha"]')!;
    expect(alphaStage).toBeTruthy();
    expect(alphaStage.classList.contains("ui-split-alpha")).toBe(true);
    expect(alphaStage.querySelector("img")!.getAttribute("src")).toBe("/api/gen?id=cut-v2");

    // 键盘 ← 回到 cutout
    act(() => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowLeft", bubbles: true }));
    });
    expect(dialog().querySelector('.ui-split-cmp-stage[data-slot="cutout"]')).toBeTruthy();

    // 切到四格 2×2 模式：4 张格同屏显示，参照裁片与移除底图 viewBox 严格一致（含 15% 余量）
    const modeBtns = dialog().querySelectorAll(".ui-split-cmp-mode-btn");
    act(() => (modeBtns[1] as HTMLButtonElement).click());

    const grid = dialog().querySelector('.ui-split-cmp-grid[data-mode="grid"]')!;
    expect(grid).toBeTruthy();
    const refSvg = grid.querySelector('[data-slot="ref"] svg.ui-split-cmp-crop-svg')!;
    const remSvg = grid.querySelector('[data-slot="removal"] svg.ui-split-cmp-crop-svg')!;
    expect(refSvg.getAttribute("viewBox")).toBe("70 85 260 130");
    expect(remSvg.getAttribute("viewBox")).toBe(refSvg.getAttribute("viewBox"));
    expect(refSvg.querySelector("clipPath rect")?.getAttribute("width")).toBe("260");
    expect(remSvg.querySelector("clipPath rect")?.getAttribute("height")).toBe("130");
    expect(refSvg.querySelector("image")!.getAttribute("href")).toBe("/api/gen?id=src-v2");
    expect(remSvg.querySelector("image")!.getAttribute("href")).toBe("/api/gen?id=rem-v2");

    // 2×2 中点任意有图卡片可切回单图并聚焦该格
    const remCardBtn = grid.querySelector('[data-slot="removal"] button.ui-split-cmp-card-btn') as HTMLButtonElement;
    act(() => remCardBtn.click());
    expect(dialog().querySelector('.ui-split-cmp-stage[data-slot="removal"]')).toBeTruthy();

    // 顶栏切到第 1 次尝试
    const attBtns = dialog().querySelectorAll(".ui-split-cmp-att-btn");
    expect(attBtns).toHaveLength(2);
    act(() => (attBtns[0] as HTMLButtonElement).click());
    expect(onPickAttempt).toHaveBeenCalledWith(0);

    // ESC 关闭弹窗
    act(() => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    });
    expect(document.body.querySelector(".ui-split-cmp-modal")).toBeNull();

    // 重新打开后点遮罩关闭，再打开点右上角关闭按钮关闭
    act(() => refThumb.click());
    const mask = document.body.querySelector(".ui-split-cmp-mask") as HTMLDivElement;
    expect(mask).toBeTruthy();
    act(() => mask.click());
    expect(document.body.querySelector(".ui-split-cmp-modal")).toBeNull();

    act(() => refThumb.click());
    const closeBtn = dialog().querySelector(".ui-split-cmp-close") as HTMLButtonElement;
    expect(closeBtn).toBeTruthy();
    act(() => closeBtn.click());
    expect(document.body.querySelector(".ui-split-cmp-modal")).toBeNull();
  });
});
