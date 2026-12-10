// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { LayoutDoc } from "../../../image/mossJson";

/**
 * 回归：后端 /api/screen 的 layoutJson 是结构化 LayoutDoc JSON 文本（screens.layout_json 字符串）。
 * 验证解析、拖拽/微调/增删/调层序直接操作 rect 并保留稳定 id，且撤销与 SSE 回源一致。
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

const sse = vi.hoisted(() => ({
  handler: null as null | ((ev: { scope: string; screenId?: string }) => void),
  served: "",
}));

vi.mock("../../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../../api")>();
  return {
    ...actual,
    clientLog: vi.fn(),
    saveScreenLayout: vi.fn(async () => undefined),
    fetchScreen: vi.fn(async () => ({
      screen: { screenId: "scr_1", name: "t", currentVersionId: null, layoutJson: sse.served, createdAt: "", updatedAt: "" },
      versions: [],
    })),
  };
});
vi.mock("../../../hooks/useServerEvents", () => ({
  useServerEvents: (h: typeof sse.handler) => {
    sse.handler = h;
  },
}));

import { saveScreenLayout } from "../../../api";
import { useMossBoxes } from "./useMossBoxes";
import { MossBoxesOverlay } from "./MossBoxesOverlay";
import type { UndoEntry } from "../useEditorLoop";

let root: Root | null = null;
let host: HTMLDivElement;
let captured: ReturnType<typeof useMossBoxes> | null = null;
let saveErrors: string[] = [];

let recorded: UndoEntry[] = [];

function Probe() {
  const state = useMossBoxes("scr_1", (reason) => saveErrors.push(reason), (e) => recorded.push(e));
  captured = state;
  return state.doc
    ? createElement(MossBoxesOverlay, { doc: state.doc, state, toScreen: (x: number, y: number) => ({ x, y }), zoom: 1 })
    : null;
}

const flush = async (ms = 0) => {
  await act(() => new Promise((r) => setTimeout(r, ms)));
};

function mount() {
  act(() => {
    root = createRoot(host);
    root.render(createElement(Probe));
  });
}

describe("useMossBoxes 读后端版面", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    host = document.createElement("div");
    document.body.appendChild(host);
    sse.served = LAYOUT_TEXT;
    // 画布 384×816 原样铺满：指针换算取 1:1（happy-dom 的布局恒为 0）
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({
      left: 0, top: 0, right: 384, bottom: 816, width: 384, height: 816, x: 0, y: 0, toJSON() { return {}; },
    } as DOMRect);
  });
  afterEach(() => {
    act(() => root?.unmount());
    host.remove();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("layoutJson 是 JSON 文本时照样解析出全部框（rect + id）", async () => {
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    expect(captured?.doc?.items.map((it) => ({ id: it.id, rect: it.rect }))).toEqual([
      { id: "m01", rect: { x: 64, y: 48, w: 256, h: 40 } },
      { id: "m02", rect: { x: 96, y: 364, w: 192, h: 80 } },
    ]);
  });

  it("落库被后端拒绝时，把后端原因交给提示条回调", async () => {
    saveErrors = [];
    vi.mocked(saveScreenLayout).mockRejectedValueOnce(new Error("只允许 MOSS 版面 JSON"));
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    act(() => captured?.patchItem(0, { rect: { x: 1, y: 2, w: 30, h: 40 } }));
    await flush(350);
    expect(saveErrors).toEqual(["只允许 MOSS 版面 JSON"]);
  });

  it("整图描述与画风走同一条防抖落库", async () => {
    vi.mocked(saveScreenLayout).mockClear();
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    act(() => captured?.patchDoc({ summary: { caption: "夜雨街角", canvas: "single" }, style: "noir" }));
    await flush(350);
    expect(saveScreenLayout).toHaveBeenCalledTimes(1);
    const saved = vi.mocked(saveScreenLayout).mock.calls[0][1] as LayoutDoc;
    expect(saved.summary.caption).toBe("夜雨街角");
    expect(saved.style).toBe("noir");
    expect(saved.items).toHaveLength(2);
    expect(saved.items.map((it) => it.id)).toEqual(["m01", "m02"]);
  });

  it("拖动一次 = 一条撤销；撤销/重做经同一条落库路径写回版面且保留 id", async () => {
    recorded = [];
    vi.mocked(saveScreenLayout).mockClear();
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    const before = captured!.doc!;
    const moved = before.items.map((it, i) => (i === 0 ? { ...it, rect: { x: 70, y: 50, w: 256, h: 40 } } : it));
    act(() => captured?.setItems(moved));
    expect(recorded).toHaveLength(1);
    const entry = recorded[0];
    if (entry.kind !== "moss") throw new Error("expected moss entry");
    expect(entry.before).toBe(before);
    expect(entry.after.items[0].id).toBe("m01");
    expect(entry.after.items[0].rect).toEqual({ x: 70, y: 50, w: 256, h: 40 });

    act(() => entry.write(entry.before));
    await flush(350);
    expect(vi.mocked(saveScreenLayout).mock.calls.at(-1)?.[1]).toMatchObject({ items: before.items });

    act(() => entry.write(entry.after));
    await flush(350);
    expect(vi.mocked(saveScreenLayout).mock.calls.at(-1)?.[1]).toMatchObject({ items: moved });
  });

  it("框内逐键输入合并成一条，失焦时入栈且保留 id", async () => {
    recorded = [];
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    act(() => captured?.typeItem(1, { caption: "a" }));
    act(() => captured?.typeItem(1, { caption: "ab" }));
    act(() => captured?.typeItem(1, { caption: "abc" }));
    expect(recorded).toHaveLength(0);
    act(() => captured?.endTyping());
    expect(recorded).toHaveLength(1);
    const entry = recorded[0];
    if (entry.kind !== "moss") throw new Error("expected moss entry");
    expect(entry.before.items[1].caption).toBe("Action_Button");
    expect(entry.after.items[1].caption).toBe("abc");
    expect(entry.after.items[1].id).toBe("m02");
    await flush(350); // 收掉输入期间的防抖落库，不让它漏进下一个用例的计数
  });

  it("新建块分配不冲突的 mNN id，调层序保留 id", async () => {
    recorded = [];
    vi.mocked(saveScreenLayout).mockClear();
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    act(() => captured?.addItem("character", { x: 20, y: 20, w: 80, h: 120 }));
    expect(captured?.doc?.items.map((it) => it.id)).toEqual(["m01", "m02", "m03"]);
    expect(captured?.selected).toBe(2);

    act(() => captured?.moveLayer(-1));
    expect(captured?.doc?.items.map((it) => it.id)).toEqual(["m01", "m03", "m02"]);
    expect(captured?.selected).toBe(1);
    await flush(350);
  });

  it("拖框松手后：落库回显 + SSE 回源重取不产生撤销条目（历史深度保持 1）", async () => {
    recorded = [];
    vi.mocked(saveScreenLayout).mockClear();
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    const before = captured!.doc!;

    // 真实拖动：指针按在第 1 块上 → 移动 20px → 松手
    const box = host.querySelectorAll(".json-box")[0] as HTMLElement;
    act(() => {
      box.dispatchEvent(new MouseEvent("pointerdown", { clientX: 100, clientY: 60, bubbles: true }));
    });
    act(() => {
      window.dispatchEvent(new MouseEvent("pointermove", { clientX: 120, clientY: 60 }));
    });
    act(() => {
      window.dispatchEvent(new MouseEvent("pointerup", { clientX: 120, clientY: 60 }));
    });
    expect(recorded).toHaveLength(1);
    const dragged = captured!.doc!.items[0].rect;
    expect(captured!.doc!.items[0].id).toBe("m01");

    // 防抖落库完成，后端把同一份版面推回来（SSE screens → 回源重取）
    sse.served = JSON.stringify(captured!.doc);
    await flush(350);
    expect(saveScreenLayout).toHaveBeenCalledTimes(1);
    act(() => sse.handler?.({ scope: "screens", screenId: "scr_1" }));
    await flush(10);
    expect(captured!.doc!.items[0].rect).toEqual(dragged);
    expect(recorded).toHaveLength(1);

    // 一次撤销 = 回到拖动前
    const entry = recorded[0];
    if (entry.kind !== "moss") throw new Error("expected moss entry");
    expect(entry.before).toBe(before);
    act(() => entry.write(entry.before));
    await flush(350);
    expect(vi.mocked(saveScreenLayout).mock.calls.at(-1)?.[1]).toMatchObject({ items: before.items });
  });

  it("没有实际位移的按下松开不产生撤销条目", async () => {
    recorded = [];
    vi.mocked(saveScreenLayout).mockClear();
    mount();
    for (let i = 0; i < 4; i += 1) await act(async () => {});
    // 第 1 块按下松开不动
    const box = host.querySelectorAll(".json-box")[0] as HTMLElement;
    act(() => {
      box.dispatchEvent(new MouseEvent("pointerdown", { clientX: 100, clientY: 60, bubbles: true }));
    });
    act(() => {
      window.dispatchEvent(new MouseEvent("pointermove", { clientX: 100, clientY: 60 }));
    });
    act(() => {
      window.dispatchEvent(new MouseEvent("pointerup", { clientX: 100, clientY: 60 }));
    });
    expect(recorded).toHaveLength(0);
    expect(saveScreenLayout).not.toHaveBeenCalled();
  });
});
