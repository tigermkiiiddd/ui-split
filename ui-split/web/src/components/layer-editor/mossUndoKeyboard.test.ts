// @vitest-environment happy-dom
import { act, createElement, type ComponentProps } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { LayoutDoc } from "../../image/mossJson";

/**
 * 真实编辑器状态下：选中并拖动 MOSS 框后，焦点在 json-canvas 上按 Ctrl+Z 必须撤销这次拖动。
 * 复现（浏览器）：拖框 → Ctrl+Z 无效；菜单「撤销」有效；点画布外再 Ctrl+Z 有效。
 */

const LAYOUT_TEXT = JSON.stringify({
  width: 384,
  height: 816,
  summary: { caption: "test", canvas: "single" },
  items: [
    { id: "m01", label: "text", caption: "Header_Title", text: "Title", rect: { x: 64, y: 48, w: 256, h: 40 } },
    { id: "m02", label: "object", caption: "Action_Button", rect: { x: 96, y: 364, w: 192, h: 80 } },
  ],
});

const saveScreenLayout = vi.hoisted(() => vi.fn(async (_screenId: string, _layout: LayoutDoc) => undefined));

vi.mock("../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api")>();
  return {
    ...actual,
    saveScreenLayout,
    fetchScreen: vi.fn(async () => ({
      screen: { screenId: "scr_1", name: "测试界面", currentVersionId: "v1", layoutJson: LAYOUT_TEXT, createdAt: "", updatedAt: "" },
      versions: [],
    })),
    openLayerDraft: vi.fn(async () => ({
      screenId: "scr_1", versionKey: "v1", revision: 1, cursor: 0, updatedAt: 0,
      doc: { canvas: { w: 32, h: 24, bg: null }, layers: [] },
      stepCount: 0, hasChanges: false,
    })),
    fetchLayerDraft: vi.fn(async () => ({ draft: null, session: null })),
    clientLog: vi.fn(),
  };
});
// 舞台（画布本体）在 jsdom 里无 canvas 能力：桩成只渲染叠加层，叠加层（MOSS 框）照常挂载
vi.mock("./LayerStage", async () => {
  const React = await import("react");
  return {
    LayerStage: (p: { overlays?: { id: string; render: (a: { toScreen: (x: number, y: number) => { x: number; y: number }; zoom: number }) => unknown }[] }) =>
      React.createElement(
        "div",
        { className: "le-stage" },
        (p.overlays ?? []).map((o) => React.createElement("div", { key: o.id }, o.render({ toScreen: (x, y) => ({ x, y }), zoom: 1 }) as never)),
      ),
  };
});
vi.mock("../../hooks/useServerEvents", () => ({ useServerEvents: () => undefined }));

import { LayerEditor } from "./LayerEditor";

let root: Root | null = null;
let host: HTMLDivElement;

function mountEditor() {
  const props: ComponentProps<typeof LayerEditor> = { screenId: "scr_1" };
  act(() => {
    root = createRoot(host);
    root.render(createElement(LayerEditor, props));
  });
}

async function settle() {
  for (let i = 0; i < 6; i += 1) await act(async () => {});
}

function ptr(type: string, target: EventTarget, x: number, y: number) {
  const ev = new MouseEvent(type, { clientX: x, clientY: y, button: 0, bubbles: true, cancelable: true });
  act(() => {
    target.dispatchEvent(ev);
  });
}

function ctrlZOn(target: EventTarget) {
  const ev = new KeyboardEvent("keydown", { key: "z", code: "KeyZ", ctrlKey: true, bubbles: true, cancelable: true });
  act(() => {
    target.dispatchEvent(ev);
  });
  return ev;
}

describe("MOSS 框拖动后的 Ctrl+Z（真实 LayerEditor 状态）", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    window.localStorage.clear();
    saveScreenLayout.mockClear();
    host = document.createElement("div");
    document.body.appendChild(host);
    (Element.prototype as unknown as { scrollIntoView?: () => void }).scrollIntoView = vi.fn();
    // json-canvas 的画布坐标 = 384×816（缩放 1），按它换算拖动距离
    const real = Element.prototype.getBoundingClientRect;
    vi.spyOn(Element.prototype, "getBoundingClientRect").mockImplementation(function (this: Element) {
      if (this.classList.contains("json-canvas")) return { left: 0, top: 0, width: 384, height: 816, right: 384, bottom: 816, x: 0, y: 0, toJSON() {} } as DOMRect;
      return real.call(this);
    });
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("选中并拖动 MOSS 框 → 焦点在 json-canvas 上 Ctrl+Z 撤回这次拖动", async () => {
    mountEditor();
    await settle();
    const canvas = document.querySelector<HTMLElement>(".json-canvas");
    expect(canvas, "MOSS 画布应已挂载").not.toBeNull();
    const boxes = document.querySelectorAll<HTMLElement>(".json-box");
    expect(boxes.length).toBe(2);

    // 拖动第二块（object）：向右 +20、向下 +100（离中线远，避开吸附）
    ptr("pointerdown", boxes[1], 200, 400);
    ptr("pointermove", window, 220, 500);
    ptr("pointerup", window, 220, 500);
    // 框仍选中，焦点在画布上；松手后立即 Ctrl+Z（不等落库防抖）
    canvas!.focus();
    expect(canvas!.classList.contains("has-selection")).toBe(true);
    const ev = ctrlZOn(canvas!);
    await act(() => new Promise((r) => setTimeout(r, 350)));

    // 期望：Ctrl+Z 被编辑器接住并撤销 → 落库回到拖动前的 rect 且保留 id
    expect(ev.defaultPrevented).toBe(true);
    expect(saveScreenLayout).toHaveBeenCalled();
    const restored = saveScreenLayout.mock.calls.at(-1)?.[1] as LayoutDoc;
    expect(restored.items[1].id).toBe("m02");
    expect(restored.items[1].rect).toEqual({ x: 96, y: 364, w: 192, h: 80 });
  });
});
