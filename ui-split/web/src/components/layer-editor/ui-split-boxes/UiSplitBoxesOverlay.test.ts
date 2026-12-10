// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { CropRect } from "../../../image/crop";
import type { UiSplitElementView } from "../useUiSplitJob";
import type { UndoEntry } from "../useEditorLoop";
import { UiSplitBoxesOverlay } from "./UiSplitBoxesOverlay";

const flush = () => new Promise((r) => setTimeout(r, 0));

function element(bbox: CropRect): UiSplitElementView {
  return {
    id: "e24",
    name: "按钮",
    category: "button",
    bbox: { ...bbox },
    z: 1,
    state: "todo",
    extractable: true,
    liveState: "todo",
    blockedBy: [],
    attempts: [],
    erasedBy: [],
    refVariantId: null,
  } as UiSplitElementView;
}

/** 在节点上派发指针事件（坐标即屏幕坐标；缩放为 1）。 */
function fire(node: Element, type: string, x: number, y: number) {
  act(() => {
    node.dispatchEvent(new MouseEvent(type, { bubbles: true, clientX: x, clientY: y, button: 0 }));
  });
}

describe("拆 UI 元素框：拖动必须从元素当前矩形出发", () => {
  let root: Root;
  let host: HTMLDivElement;
  const moveBox = vi.fn((..._args: unknown[]) => Promise.resolve());
  const record = vi.fn((_entry: UndoEntry) => {});

  const render = async (bbox: CropRect) => {
    await act(async () => {
      root.render(
        createElement(UiSplitBoxesOverlay, {
          elements: [element(bbox)],
          selectedElementId: "e24",
          onPickElement: () => {},
          toScreen: (x: number, y: number) => ({ x, y }),
          zoom: 1,
          bounds: { w: 1000, h: 1000 },
          canMove: true,
          moveBox,
          record,
        }),
      );
    });
  };

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    HTMLElement.prototype.setPointerCapture ??= () => {};
    moveBox.mockClear();
    record.mockClear();
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
  });

  afterEach(() => {
    act(() => root.unmount());
    host.remove();
  });

  it("缩放后立刻拖动：第二次 moveBox 仍带缩放后的 w/h（即使回源还没追上）", async () => {
    await render({ x: 100, y: 100, w: 96, h: 96 });

    // 1) 拖右下手柄缩放 +49/+53
    const handle = host.querySelector('[data-handle="se"]')!;
    fire(handle, "pointerdown", 196, 196);
    fire(handle, "pointermove", 245, 249);
    fire(handle, "pointerup", 245, 249);
    await act(async () => {
      await flush();
    });
    expect(moveBox).toHaveBeenCalledTimes(1);
    expect(moveBox.mock.calls[0]).toEqual(["e24", 100, 100, 145, 149]);

    // 2) 回源还没到：props 仍是缩放前的 96×96（settled 保持缩放后的矩形）
    await render({ x: 100, y: 100, w: 96, h: 96 });

    // 3) 平移 +20/+10
    const box = host.querySelector('div[role="button"]')!;
    fire(box, "pointerdown", 150, 150);
    fire(box, "pointermove", 170, 160);
    fire(box, "pointerup", 170, 160);
    await act(async () => {
      await flush();
    });
    expect(moveBox).toHaveBeenCalledTimes(2);
    expect(moveBox.mock.calls[1]).toEqual(["e24", 120, 110, 145, 149]);
    // 撤销栈 before/after 同源于手势起点与终点
    expect(record.mock.calls[1]![0]).toMatchObject({
      kind: "splitBox",
      before: { x: 100, y: 100, w: 145, h: 149 },
      after: { x: 120, y: 110, w: 145, h: 149 },
    });
  });
});
