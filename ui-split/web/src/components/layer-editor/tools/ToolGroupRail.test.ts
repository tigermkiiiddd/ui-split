// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { TOOL_LONG_PRESS_MS, ToolGroupRail } from "./ToolGroupRail";
import { TOOL_GROUPS, groupTooltip, type ToolGroup, type ToolModeId } from "./toolGroups";

let root: Root | null = null;
let host: HTMLDivElement;

function mount(props: {
  activeMode: ToolModeId;
  onPickGroup?: (g: ToolGroup) => void;
  onPickMode?: (m: ToolModeId) => void;
  onFlyoutChange?: (open: boolean) => void;
}) {
  act(() => {
    root = createRoot(host);
    root.render(
      createElement(ToolGroupRail, {
        groups: TOOL_GROUPS,
        activeMode: props.activeMode,
        onPickGroup: props.onPickGroup ?? (() => {}),
        onPickMode: props.onPickMode ?? (() => {}),
        onFlyoutChange: props.onFlyoutChange,
      })
    );
  });
}

function flyoutItems(): HTMLButtonElement[] {
  return Array.from(document.body.querySelectorAll<HTMLButtonElement>(".le-rail-flyout .le-rail-flyout-item"));
}

function rightClick(el: HTMLElement) {
  act(() => {
    el.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true }));
  });
}

function pointer(el: HTMLElement, type: string) {
  act(() => {
    el.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, button: 0 }));
  });
}

function buttons(): HTMLButtonElement[] {
  return Array.from(document.body.querySelectorAll<HTMLButtonElement>("button.le-rail-tool"));
}

function btn(groupId: string): HTMLButtonElement {
  const el = document.body.querySelector<HTMLButtonElement>(`button[data-group-id="${groupId}"]`);
  if (!el) throw new Error(`按钮 ${groupId} 未渲染`);
  return el;
}

describe("ToolGroupRail 图标工具栏", () => {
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

  it("渲染 TOOL_GROUPS 全部按钮，顺序一致（拆层 3 组）", () => {
    mount({ activeMode: "move" });
    expect(buttons().map((b) => b.dataset.groupId)).toEqual(TOOL_GROUPS.map((g) => g.id));
  });

  it("activeMode=ellipse 时只有选区高亮，且显示椭圆模式的图标", () => {
    mount({ activeMode: "ellipse" });
    const on = buttons().filter((b) => b.classList.contains("on"));
    expect(on.map((b) => b.dataset.groupId)).toEqual(["marquee"]);
    expect(btn("marquee").getAttribute("aria-pressed")).toBe("true");
    expect(btn("move").getAttribute("aria-pressed")).toBe("false");
    expect(btn("marquee").querySelector(".le-rail-icon")?.textContent).toBe("◯");
  });

  it("未被选中的工具显示自己的图标", () => {
    mount({ activeMode: "ellipse" });
    expect(btn("text").querySelector(".le-rail-icon")?.textContent).toBe("T");
  });

  it("点击调用 onPickGroup 并传对工具", () => {
    const onPickGroup = vi.fn();
    mount({ activeMode: "move", onPickGroup });
    act(() => btn("text").click());
    expect(onPickGroup).toHaveBeenCalledTimes(1);
    expect(onPickGroup.mock.calls[0][0].id).toBe("text");
  });

  it("多模式工具有 .le-rail-more，单模式工具没有", () => {
    mount({ activeMode: "move" });
    expect(btn("marquee").querySelector(".le-rail-more")).not.toBeNull();
    expect(btn("move").querySelector(".le-rail-more")).toBeNull();
  });

  it("title 以 groupTooltip(group) 开头（多模式工具再提示怎么选模式），并有 aria-label", () => {
    mount({ activeMode: "move" });
    for (const g of TOOL_GROUPS) {
      const b = btn(g.id);
      const tip = groupTooltip(g);
      expect(b.getAttribute("title")).toBe(g.modes.length > 1 ? `${tip}\n按住或右键 = 选模式` : tip);
      expect(b.getAttribute("aria-label")).toBe(g.title);
    }
  });

  describe("备选模式列表（按住或右键弹出）", () => {
    it("右键多模式工具：弹出该工具的全部模式，当前模式高亮；不触发 onPickGroup", () => {
      const onPickGroup = vi.fn();
      mount({ activeMode: "ellipse", onPickGroup });
      expect(flyoutItems()).toHaveLength(0);
      rightClick(btn("marquee"));
      expect(flyoutItems().map((b) => b.dataset.modeId)).toEqual(["select", "ellipse"]);
      expect(flyoutItems().filter((b) => b.classList.contains("on")).map((b) => b.dataset.modeId)).toEqual(["ellipse"]);
      expect(onPickGroup).not.toHaveBeenCalled();
    });

    it("点列表里的模式：回调 onPickMode 并收起", () => {
      const onPickMode = vi.fn();
      mount({ activeMode: "move", onPickMode });
      rightClick(btn("marquee"));
      act(() => flyoutItems()[1].click());
      expect(onPickMode).toHaveBeenCalledWith("ellipse");
      expect(flyoutItems()).toHaveLength(0);
    });

    it("右键单模式工具：不弹列表", () => {
      mount({ activeMode: "move" });
      rightClick(btn("move"));
      expect(flyoutItems()).toHaveLength(0);
    });

    it("按住超过长按时长：弹出列表，随后松手的那次点击不当普通点击", () => {
      vi.useFakeTimers();
      try {
        const onPickGroup = vi.fn();
        mount({ activeMode: "move", onPickGroup });
        pointer(btn("marquee"), "pointerdown");
        act(() => {
          vi.advanceTimersByTime(TOOL_LONG_PRESS_MS + 10);
        });
        expect(flyoutItems().length).toBeGreaterThan(1);
        pointer(btn("marquee"), "pointerup");
        act(() => btn("marquee").click());
        expect(onPickGroup).not.toHaveBeenCalled();
        expect(flyoutItems().length).toBeGreaterThan(1);
      } finally {
        vi.useRealTimers();
      }
    });

    it("按住不到长按时长就松手：是普通点击，不弹列表", () => {
      vi.useFakeTimers();
      try {
        const onPickGroup = vi.fn();
        mount({ activeMode: "move", onPickGroup });
        pointer(btn("marquee"), "pointerdown");
        act(() => {
          vi.advanceTimersByTime(TOOL_LONG_PRESS_MS - 100);
        });
        pointer(btn("marquee"), "pointerup");
        act(() => btn("marquee").click());
        act(() => {
          vi.advanceTimersByTime(TOOL_LONG_PRESS_MS);
        });
        expect(onPickGroup).toHaveBeenCalledTimes(1);
        expect(flyoutItems()).toHaveLength(0);
      } finally {
        vi.useRealTimers();
      }
    });

    it("Esc 与点列表外都收起；开合经 onFlyoutChange 通知容器", () => {
      const onFlyoutChange = vi.fn();
      mount({ activeMode: "move", onFlyoutChange });
      rightClick(btn("marquee"));
      expect(onFlyoutChange).toHaveBeenLastCalledWith(true);
      act(() => {
        window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
      });
      expect(flyoutItems()).toHaveLength(0);
      expect(onFlyoutChange).toHaveBeenLastCalledWith(false);

      rightClick(btn("marquee"));
      expect(flyoutItems().length).toBeGreaterThan(0);
      act(() => {
        document.body.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));
      });
      expect(flyoutItems()).toHaveLength(0);
    });
  });
});
