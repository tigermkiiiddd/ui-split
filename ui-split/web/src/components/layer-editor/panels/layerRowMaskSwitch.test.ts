// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { EditorLayer } from "../../../image/layerDoc";
import { LayerRow } from "./LayerRow";

/** 蒙版缩略图角上的启停小开关：一点即切，不连带「进入蒙版编辑」。 */

let root: Root | null = null;
let host: HTMLDivElement | null = null;

afterEach(() => {
  act(() => root?.unmount());
  host?.remove();
  root = null;
  host = null;
});

function mount(layer: Partial<EditorLayer>) {
  const handlers = { onToggleMask: vi.fn(), onPickMask: vi.fn(), onPickBitmap: vi.fn() };
  host = document.createElement("div");
  document.body.appendChild(host);
  root = createRoot(host);
  act(() =>
    root!.render(
      createElement(LayerRow, {
        layer: { id: "L1", name: "image", visible: true, opacity: 1, ...layer } as EditorLayer,
        selected: true,
        buffer: undefined,
        maskBuffer: undefined,
        maskEditing: false,
        loadError: undefined,
        pixelVersion: 0,
        dragging: false,
        renaming: false,
        onStartRename: () => {},
        onCommitRename: () => {},
        onCancelRename: () => {},
        ...handlers,
      })
    )
  );
  return handlers;
}

function switchEl(): HTMLButtonElement | null {
  return host!.querySelector<HTMLButtonElement>('[data-role="mask-toggle"]');
}

describe("蒙版启停小开关", () => {
  it("没挂蒙版：没有开关", () => {
    mount({ hasMask: false });
    expect(switchEl()).toBeNull();
  });

  it("蒙版启用：开关是开着的；点它只切启停，不进入蒙版编辑", () => {
    const h = mount({ hasMask: true });
    const sw = switchEl()!;
    expect(sw.getAttribute("aria-pressed")).toBe("true");
    expect(sw.classList.contains("on")).toBe(true);
    act(() => sw.dispatchEvent(new MouseEvent("click", { bubbles: true })));
    expect(h.onToggleMask).toHaveBeenCalledTimes(1);
    expect(h.onPickMask).not.toHaveBeenCalled();
  });

  it("蒙版停用：开关是关着的（缩略图打叉时它常显，见 app.css）", () => {
    mount({ hasMask: true, maskDisabled: true });
    const sw = switchEl()!;
    expect(sw.getAttribute("aria-pressed")).toBe("false");
    expect(sw.classList.contains("on")).toBe(false);
    expect(host!.querySelector('[data-role="thumb-mask"]')!.classList.contains("off")).toBe(true);
  });
});
