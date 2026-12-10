// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UiSplitElementView, UiSplitJobAttemptView } from "../../useUiSplitJob";
import { UiSplitElementDetail } from "./UiSplitElementDetail";
import { UiSplitJobAttempts } from "./UiSplitJobAttempts";

function makeTextElement(over: Partial<UiSplitElementView> = {}): UiSplitElementView {
  return {
    id: "e30",
    name: "出击文字",
    category: "text",
    bbox: { x: 100, y: 200, w: 120, h: 40 },
    text: "出 击",
    z: 3,
    state: "todo",
    extractable: false,
    liveState: "todo",
    accepted: null,
    abandonReason: null,
    blockedBy: [],
    attempts: [],
    erasedBy: [],
    refVariantId: "bg-cur",
    ...over,
  };
}

function makeJobAttempt(over: Partial<UiSplitJobAttemptView> = {}): UiSplitJobAttemptView {
  return {
    seq: 1,
    op: "edit",
    taskId: "task_89",
    sourceVariantId: "bg-0",
    rect: { x: 10, y: 20, w: 100, h: 40 },
    adopted: false,
    at: "2026-12-10T15:00:00Z",
    note: "移除",
    lastTask: {
      taskId: "task_89",
      status: "done",
      resultVariantIds: ["bg-edited-1"],
    },
    ...over,
  };
}

let host: HTMLDivElement;
let root: Root;

beforeEach(() => {
  host = document.createElement("div");
  document.body.appendChild(host);
  root = createRoot(host);
});

afterEach(() => {
  act(() => {
    root.unmount();
  });
  host.remove();
});

describe("UiSplitJobAttempts", () => {
  it("renders pending jobAttempt with apply button and calls onApplyTask", async () => {
    const onApplyTask = vi.fn().mockResolvedValue(undefined);
    await act(async () => {
      root.render(
        createElement(UiSplitJobAttempts, {
          attempts: [
            makeJobAttempt({ seq: 1, taskId: "task_89", adopted: true }),
            makeJobAttempt({ seq: 2, taskId: "task_90", adopted: false }),
          ],
          source: { variantId: "bg-0", width: 1000, height: 800 },
          running: true,
          onApplyTask,
        })
      );
    });

    const buttons = host.querySelectorAll<HTMLButtonElement>(".ui-split-job-attempt-apply");
    expect(buttons.length).toBe(1);

    await act(async () => {
      buttons[0]!.click();
    });
    expect(onApplyTask).toHaveBeenCalledTimes(1);
    expect(onApplyTask).toHaveBeenCalledWith("task_90");
  });

  it("shows error when onApplyTask rejects", async () => {
    const onApplyTask = vi.fn().mockRejectedValue(new Error("already applied"));
    await act(async () => {
      root.render(
        createElement(UiSplitJobAttempts, {
          attempts: [makeJobAttempt({ seq: 1, taskId: "task_91", adopted: false })],
          source: { variantId: "bg-0", width: 1000, height: 800 },
          running: true,
          onApplyTask,
        })
      );
    });

    const btn = host.querySelector<HTMLButtonElement>(".ui-split-job-attempt-apply")!;
    await act(async () => {
      btn.click();
    });

    const err = host.querySelector('[role="alert"]');
    expect(err?.textContent).toContain("already applied");
  });
});

describe("UiSplitElementDetail text rebuild form", () => {
  it("renders text rebuild form for non-extractable text element and triggers full + text-only actions", async () => {
    const onRemoveAndRebuildText = vi.fn().mockResolvedValue(undefined);
    const onRebuildText = vi.fn().mockResolvedValue(undefined);
    const element = makeTextElement();

    await act(async () => {
      root.render(
        createElement(UiSplitElementDetail, {
          element,
          source: { variantId: "bg-0", width: 1000, height: 800 },
          attemptPick: null,
          onPickAttempt: () => {},
          onLocate: () => {},
          onExtract: async () => {},
          onRemoveAndRebuildText,
          onRebuildText,
          drafts: {},
          onDraftChange: () => {},
        })
      );
    });

    const primaryBtn = host.querySelector<HTMLButtonElement>(".ui-split-extract-go")!;
    const secondaryBtn = host.querySelector<HTMLButtonElement>(".ui-split-text-secondary")!;
    expect(primaryBtn).toBeTruthy();
    expect(secondaryBtn).toBeTruthy();

    await act(async () => {
      primaryBtn.click();
    });
    expect(onRemoveAndRebuildText).toHaveBeenCalledWith(
      "e30",
      expect.objectContaining({
        content: "出 击",
        fontSize: 29,
        color: "#FFFFFF",
        removePrompt: "移除图像中的绿色区域中的文字「出 击」",
      })
    );

    await act(async () => {
      secondaryBtn.click();
    });
    expect(onRebuildText).toHaveBeenCalledWith(
      "e30",
      expect.objectContaining({
        content: "出 击",
        fontSize: 29,
        color: "#FFFFFF",
      })
    );
  });

  it("retries text attempt with null taskId via rebuild-only button", async () => {
    const onRemoveAndRebuildText = vi.fn().mockResolvedValue(undefined);
    const onRebuildText = vi.fn().mockResolvedValue(undefined);
    const element = makeTextElement({
      state: "done",
      liveState: "done",
      accepted: { seq: 1 },
      attempts: [
        {
          seq: 1,
          op: "text",
          taskId: null,
          variantId: "uist_1234",
          removalVariantId: null,
          sourceVariantId: null,
          state: "已采用",
          cutoutPrompt: null,
          removePrompt: null,
          placeRect: { x: 100, y: 200, w: 120, h: 40 },
        },
      ],
    });

    await act(async () => {
      root.render(
        createElement(UiSplitElementDetail, {
          element,
          source: { variantId: "bg-0", width: 1000, height: 800 },
          attemptPick: null,
          onPickAttempt: () => {},
          onLocate: () => {},
          onExtract: async () => {},
          onRemoveAndRebuildText,
          onRebuildText,
          drafts: {},
          onDraftChange: () => {},
        })
      );
    });

    const secondaryBtn = host.querySelector<HTMLButtonElement>(".ui-split-text-secondary")!;
    await act(async () => {
      secondaryBtn.click();
    });
    expect(onRebuildText).toHaveBeenCalledTimes(1);
  });
});
