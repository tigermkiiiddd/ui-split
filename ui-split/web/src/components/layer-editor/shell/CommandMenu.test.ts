// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CommandMenu } from "./CommandMenu";
import { clampToViewport, visibleMenuItems, type CommandMenuItem } from "./commandMenuModel";
import type { CommandDef } from "./contract";

/** 通用弹出菜单：整理菜单项（纯函数）+ 渲染 / 置灰 / 隐藏 / 关闭 / 视口回收（组件）。 */

function cmd(id: string, over: Partial<CommandDef> = {}): CommandDef {
  return { id, title: `命令 ${id}`, run: vi.fn(), ...over };
}

describe("visibleMenuItems", () => {
  it("隐藏的命令不出现", () => {
    const a = cmd("a");
    const b = cmd("b", { hidden: true });
    expect(visibleMenuItems([a, b]).map((i) => (i === "separator" ? "-" : i.id))).toEqual(["a"]);
  });

  it("命令被隐藏后，开头 / 结尾 / 连续的分隔线都丢掉，只留夹在两条命令之间的", () => {
    const items: CommandMenuItem[] = [
      "separator",
      cmd("a"),
      "separator",
      cmd("hidden1", { hidden: true }),
      "separator",
      cmd("b"),
      "separator",
      cmd("hidden2", { hidden: true }),
    ];
    expect(visibleMenuItems(items).map((i) => (i === "separator" ? "-" : i.id))).toEqual(["a", "-", "b"]);
  });

  it("全是隐藏命令 → 空", () => {
    expect(visibleMenuItems([cmd("a", { hidden: true }), "separator"])).toEqual([]);
  });
});

describe("clampToViewport", () => {
  const view = { w: 1000, h: 600 };
  const size = { w: 200, h: 300 };
  it("视口内的位置原样不动", () => {
    expect(clampToViewport({ x: 100, y: 100 }, size, view)).toEqual({ x: 100, y: 100 });
  });
  it("右 / 下沿越界往回收，整个菜单落在视口内", () => {
    expect(clampToViewport({ x: 950, y: 500 }, size, view)).toEqual({ x: 800, y: 300 });
  });
  it("菜单比视口还大：贴左上角，不出现负坐标", () => {
    expect(clampToViewport({ x: 50, y: 50 }, { w: 1200, h: 800 }, view)).toEqual({ x: 0, y: 0 });
  });
});

let root: Root | null = null;
let host: HTMLDivElement;
const rectSpy = vi.spyOn(HTMLElement.prototype, "getBoundingClientRect");

function mount(items: CommandMenuItem[], onClose: () => void, at = { x: 10, y: 20 }) {
  act(() => {
    root = createRoot(host);
    root.render(createElement(CommandMenu, { items, x: at.x, y: at.y, onClose }));
  });
}

beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  host = document.createElement("div");
  document.body.appendChild(host);
  rectSpy.mockReturnValue({ x: 0, y: 0, left: 0, top: 0, right: 200, bottom: 100, width: 200, height: 100 } as DOMRect);
});

afterEach(() => {
  act(() => root?.unmount());
  root = null;
  host.remove();
  rectSpy.mockReset();
});

function menuEl(): HTMLElement {
  const el = document.body.querySelector<HTMLElement>(".le-cmd-menu");
  if (!el) throw new Error("菜单未渲染");
  return el;
}
function itemEl(id: string): HTMLButtonElement {
  const el = document.body.querySelector<HTMLButtonElement>(`[data-command-id="${id}"]`);
  if (!el) throw new Error(`菜单项 ${id} 未渲染`);
  return el;
}

describe("CommandMenu", () => {
  it("按给定顺序画命令与分隔线，位置取传入坐标", () => {
    mount([cmd("a"), "separator", cmd("b")], () => {});
    expect(Array.from(menuEl().children).map((c) => c.getAttribute("role"))).toEqual([
      "menuitem",
      "separator",
      "menuitem",
    ]);
    expect(menuEl().style.left).toBe("10px");
    expect(menuEl().style.top).toBe("20px");
    expect(itemEl("a").textContent).toContain("命令 a");
  });

  it("隐藏的命令不出现；不可用的命令置灰且点了不执行、不关闭", () => {
    const onClose = vi.fn();
    const off = cmd("off", { enabled: false });
    mount([cmd("a"), cmd("gone", { hidden: true }), off], onClose);
    expect(document.body.querySelector('[data-command-id="gone"]')).toBeNull();
    expect(itemEl("off").disabled).toBe(true);
    act(() => itemEl("off").click());
    expect(off.run).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });

  it("点可用项：先关闭再执行命令", () => {
    const order: string[] = [];
    const a = cmd("a", { run: () => order.push("run") });
    mount([a], () => order.push("close"));
    act(() => itemEl("a").click());
    expect(order).toEqual(["close", "run"]);
  });

  it("点菜单外面：关闭；点菜单内（非项目区域）不关闭", () => {
    const onClose = vi.fn();
    mount([cmd("a")], onClose);
    act(() => {
      menuEl().dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));
    });
    expect(onClose).not.toHaveBeenCalled();
    act(() => {
      document.body.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));
    });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("Esc 关闭，并把这个键吞掉（不落到编辑器的关闭级联上）", () => {
    const onClose = vi.fn();
    mount([cmd("a")], onClose);
    const ev = new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true });
    act(() => {
      window.dispatchEvent(ev);
    });
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(ev.defaultPrevented).toBe(true);
  });

  it("弹出点靠近视口右下角：菜单位置往回收，整个菜单留在视口内", () => {
    Object.defineProperty(window, "innerWidth", { value: 1000, configurable: true });
    Object.defineProperty(window, "innerHeight", { value: 600, configurable: true });
    mount([cmd("a")], () => {}, { x: 950, y: 580 });
    expect(menuEl().style.left).toBe("800px");
    expect(menuEl().style.top).toBe("500px");
  });
});
