// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { MenuModel } from "./commands";
import { MenuBar } from "./MenuBar";

/** 下拉菜单栏：渲染、展开/切换、子菜单、点击执行、可用性、外部点击与 Escape 收起、onOpenChange。 */

let root: Root | null = null;
let host: HTMLDivElement;

function mount(props: Record<string, unknown>) {
  act(() => {
    root = createRoot(host);
    root.render(createElement(MenuBar, props as never));
  });
}

function rerender(props: Record<string, unknown>) {
  act(() => {
    root?.render(createElement(MenuBar, props as never));
  });
}

function q<T extends Element = HTMLElement>(sel: string): T {
  const el = document.body.querySelector<T>(sel);
  if (!el) throw new Error(`未找到 ${sel}`);
  return el;
}

function qa(sel: string): HTMLElement[] {
  return Array.from(document.body.querySelectorAll<HTMLElement>(sel));
}

function titleBtn(id: string): HTMLElement {
  return q(`.le-menu[data-menu-id="${id}"] > .le-menu-title`);
}

function click(el: HTMLElement) {
  act(() => {
    el.dispatchEvent(new MouseEvent("click", { bubbles: true }));
  });
}

function hover(el: HTMLElement) {
  act(() => {
    el.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
  });
}

function pointerDown(target: EventTarget) {
  act(() => {
    target.dispatchEvent(new Event("pointerdown", { bubbles: true }));
  });
}

function keyDown(key: string): KeyboardEvent {
  const ev = new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true });
  act(() => {
    window.dispatchEvent(ev);
  });
  return ev;
}

function makeMenus(): MenuModel[] {
  return [
    {
      id: "ai",
      title: "AI",
      entries: [
        {
          kind: "command",
          command: { id: "file.save", title: "保存", shortcut: "Ctrl+S", run: vi.fn() },
        },
      ],
    },
    {
      id: "edit",
      title: "编辑",
      entries: [
        {
          kind: "command",
          command: {
            id: "edit.undo",
            title: "撤销",
            shortcut: "Ctrl+Z",
            hint: "撤销上一步",
            swatch: "#ff0000",
            run: vi.fn(),
          },
        },
        { kind: "separator" },
        {
          kind: "command",
          command: { id: "edit.ruler", title: "标尺", checked: true, run: vi.fn() },
        },
        {
          kind: "command",
          command: { id: "edit.off", title: "禁用项", enabled: false, checked: false, run: vi.fn() },
        },
        {
          kind: "submenu",
          title: "底色",
          entries: [
            {
              kind: "command",
              command: { id: "edit.bg.white", title: "白色", run: vi.fn() },
            },
          ],
        },
      ],
    },
    { id: "image", title: "图像", entries: [] },
  ];
}

function menuItemById(id: string): HTMLElement {
  return q(`[data-command-id="${id}"]`);
}

describe("MenuBar 下拉菜单栏", () => {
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

  it("1. 渲染全部菜单标题，顺序与传入一致；初始没有弹层", () => {
    mount({ menus: makeMenus() });
    const titles = qa(".le-menu-titles > .le-menu > .le-menu-title").map((b) => b.textContent);
    expect(titles).toEqual(["AI", "编辑", "图像"]);
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();
    expect(q('[role="menubar"]').classList.contains("le-menu-bar")).toBe(true);
  });

  it("2. 点标题展开，再点收起", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    expect(q(".le-menu-pop").getAttribute("role")).toBe("menu");
    expect(titleBtn("edit").classList.contains("open")).toBe(true);
    expect(titleBtn("edit").getAttribute("aria-expanded")).toBe("true");
    click(titleBtn("edit"));
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();
    expect(titleBtn("edit").getAttribute("aria-expanded")).toBe("false");
  });

  it("3. 展开后命令项带 data-command-id、title 与快捷键文字，分隔线为 .le-menu-sep", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    const undo = menuItemById("edit.undo");
    expect(undo.querySelector(".le-menu-label")?.textContent).toBe("撤销");
    expect(undo.querySelector(".le-menu-shortcut")?.textContent).toBe("Ctrl+Z");
    expect(undo.getAttribute("title")).toBe("撤销上一步");
    expect(q(".le-menu-sep").getAttribute("role")).toBe("separator");
  });

  it("4. 点可用项：run 调用一次，且菜单已收起", () => {
    const menus = makeMenus();
    mount({ menus });
    click(titleBtn("edit"));
    click(menuItemById("edit.undo"));
    const run = (menus[1].entries[0] as unknown as { command: { run: ReturnType<typeof vi.fn> } }).command.run;
    expect(run).toHaveBeenCalledTimes(1);
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();
  });

  it("5. 不可用项有 disabled 属性；点击后 run 未调用，菜单不收起", () => {
    const menus = makeMenus();
    mount({ menus });
    click(titleBtn("edit"));
    const off = menuItemById("edit.off");
    expect(off.hasAttribute("disabled")).toBe(true);
    click(off);
    const run = (menus[1].entries[2] as unknown as { command: { run: ReturnType<typeof vi.fn> } }).command.run;
    expect(run).not.toHaveBeenCalled();
    expect(document.body.querySelector(".le-menu-pop")).not.toBeNull();
  });

  it("6. checked 三种情况的 role / aria-checked / ✓ 标记", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    const ruler = menuItemById("edit.ruler");
    expect(ruler.getAttribute("role")).toBe("menuitemcheckbox");
    expect(ruler.getAttribute("aria-checked")).toBe("true");
    expect(ruler.classList.contains("checked")).toBe(true);
    expect(ruler.querySelector(".le-menu-check")?.textContent).toBe("✓");

    const off = menuItemById("edit.off");
    expect(off.getAttribute("role")).toBe("menuitemcheckbox");
    expect(off.getAttribute("aria-checked")).toBe("false");
    expect(off.classList.contains("checked")).toBe(false);
    expect(off.querySelector(".le-menu-check")?.textContent).toBe("");

    const undo = menuItemById("edit.undo");
    expect(undo.getAttribute("role")).toBe("menuitem");
    expect(undo.hasAttribute("aria-checked")).toBe(false);
  });

  it("7. swatch 有值渲染 .le-menu-swatch，没有则不渲染", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    expect(menuItemById("edit.undo").querySelector(".le-menu-swatch")).not.toBeNull();
    expect(menuItemById("edit.ruler").querySelector(".le-menu-swatch")).toBeNull();
  });

  it("8. 子菜单：初始不渲染子弹层；点子菜单标题后列出子项；点子项执行并全部收起", () => {
    const menus = makeMenus();
    mount({ menus });
    click(titleBtn("edit"));
    expect(document.body.querySelector(".le-menu-subpop")).toBeNull();
    const subTitle = q<HTMLElement>(".le-menu-sub-title");
    expect(subTitle.getAttribute("aria-haspopup")).toBe("menu");
    click(subTitle);
    const subpop = q(".le-menu-subpop");
    expect(subpop.getAttribute("role")).toBe("menu");
    expect(subTitle.getAttribute("aria-expanded")).toBe("true");
    click(menuItemById("edit.bg.white"));
    const run = (menus[1].entries[4] as unknown as { entries: { command: { run: ReturnType<typeof vi.fn> } }[] }).entries[0]
      .command.run;
    expect(run).toHaveBeenCalledTimes(1);
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();
  });

  it("8b. 子菜单标题鼠标悬停也能展开子菜单；悬停同弹层其它项则收起", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    hover(q(".le-menu-sub-title"));
    expect(document.body.querySelector(".le-menu-subpop")).not.toBeNull();
    hover(menuItemById("edit.undo"));
    expect(document.body.querySelector(".le-menu-subpop")).toBeNull();
  });

  it("9. 已展开 A 时悬停 B 的标题 → 切到 B；没有展开时悬停 → 不展开", () => {
    mount({ menus: makeMenus() });
    hover(titleBtn("edit"));
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();

    click(titleBtn("ai"));
    expect(titleBtn("ai").getAttribute("aria-expanded")).toBe("true");
    hover(titleBtn("edit"));
    expect(titleBtn("edit").getAttribute("aria-expanded")).toBe("true");
    expect(titleBtn("ai").getAttribute("aria-expanded")).toBe("false");
    expect(qa(".le-menu-pop")).toHaveLength(1);
  });

  it("10. 展开时 body 上 pointerdown 收起；菜单项上 pointerdown 不收起", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    pointerDown(menuItemById("edit.undo"));
    expect(document.body.querySelector(".le-menu-pop")).not.toBeNull();
    pointerDown(document.body);
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();
  });

  it("11. 展开时 window 上 Escape 收起并 preventDefault；其它键不处理", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    const other = keyDown("a");
    expect(other.defaultPrevented).toBe(false);
    expect(document.body.querySelector(".le-menu-pop")).not.toBeNull();
    const esc = keyDown("Escape");
    expect(esc.defaultPrevented).toBe(true);
    expect(document.body.querySelector(".le-menu-pop")).toBeNull();
  });

  it("12. onOpenChange：展开 true、收起 false；A 切到 B 期间不多发", () => {
    const onOpenChange = vi.fn();
    mount({ menus: makeMenus(), onOpenChange });
    click(titleBtn("ai"));
    expect(onOpenChange.mock.calls).toEqual([[true]]);
    hover(titleBtn("edit"));
    expect(onOpenChange.mock.calls).toEqual([[true]]);
    click(titleBtn("edit"));
    expect(onOpenChange.mock.calls).toEqual([[true], [false]]);
  });

  it("13. right 的内容渲染在 .le-head-right 里", () => {
    mount({ menus: makeMenus(), right: createElement("button", { className: "save-btn" }, "保存") });
    const head = q(".le-head-right");
    expect(head.querySelector(".save-btn")?.textContent).toBe("保存");
    rerender({ menus: [] });
    expect(q(".le-head-right").querySelector(".save-btn")).toBeNull();
  });

  it("14. 卸载后再派发 pointerdown / keydown 不报错", () => {
    mount({ menus: makeMenus() });
    click(titleBtn("edit"));
    act(() => root?.unmount());
    root = null;
    expect(() => {
      window.dispatchEvent(new Event("pointerdown"));
      document.body.dispatchEvent(new Event("pointerdown", { bubbles: true }));
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
    }).not.toThrow();
  });

  it("空菜单数组：渲染空的标题区与右侧区", () => {
    mount({ menus: [] });
    expect(q(".le-menu-titles").children.length).toBe(0);
    expect(q(".le-head-right")).not.toBeNull();
  });
});
