// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ToolModeSwitch } from "./ToolModeSwitch";
import { TOOL_GROUPS, type ToolGroup, type ToolModeId } from "./toolGroups";

let root: Root | null = null;
let host: HTMLDivElement;

const MARQUEE = TOOL_GROUPS.find((g) => g.id === "marquee") as ToolGroup;
const MOVE = TOOL_GROUPS.find((g) => g.id === "move") as ToolGroup;

function mount(props: {
  group: ToolGroup;
  activeMode: ToolModeId;
  onPickMode?: (m: ToolModeId) => void;
}) {
  act(() => {
    root = createRoot(host);
    root.render(
      createElement(ToolModeSwitch, {
        group: props.group,
        activeMode: props.activeMode,
        onPickMode: props.onPickMode ?? (() => {}),
      })
    );
  });
}

function modeBtn(id: string): HTMLButtonElement {
  const el = document.body.querySelector<HTMLButtonElement>(`button[data-mode-id="${id}"]`);
  if (!el) throw new Error(`模式 ${id} 未渲染`);
  return el;
}

describe("ToolModeSwitch 选项栏模式开关", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    host = document.createElement("div");
    document.body.appendChild(host);
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    vi.unstubAllGlobals();
  });

  it("单模式工具渲染为空", () => {
    mount({ group: MOVE, activeMode: "move" });
    expect(host.querySelector(".le-mode-switch")).toBeNull();
    expect(host.innerHTML).toBe("");
  });

  it("多模式工具渲染全部模式，顺序正确", () => {
    mount({ group: MARQUEE, activeMode: "select" });
    const modes = Array.from(document.body.querySelectorAll<HTMLButtonElement>("button.le-mode"));
    expect(modes.map((b) => b.dataset.modeId)).toEqual(MARQUEE.modes.map((m) => m.id));
    expect(document.body.querySelector('[role="radiogroup"]')?.getAttribute("aria-label")).toBe("选区模式");
  });

  it("当前模式 on 且 aria-checked=true，其它为 false", () => {
    mount({ group: MARQUEE, activeMode: "ellipse" });
    expect(modeBtn("ellipse").classList.contains("on")).toBe(true);
    expect(modeBtn("ellipse").getAttribute("aria-checked")).toBe("true");
    expect(modeBtn("select").classList.contains("on")).toBe(false);
    expect(modeBtn("select").getAttribute("aria-checked")).toBe("false");
  });

  it("点击模式调用 onPickMode；点当前已选的模式也回调", () => {
    const onPickMode = vi.fn();
    mount({ group: MARQUEE, activeMode: "select", onPickMode });
    act(() => modeBtn("ellipse").click());
    act(() => modeBtn("select").click());
    expect(onPickMode.mock.calls.map((c) => c[0])).toEqual(["ellipse", "select"]);
  });

  it("title 带快捷键（PS 键位，多模式工具的模式都带键）", () => {
    mount({ group: MARQUEE, activeMode: "select" });
    expect(modeBtn("ellipse").title).toBe("椭圆（M）");
    expect(modeBtn("select").title).toBe("矩形（M）");
  });
});
