// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { PANEL_DOCK } from "../../../config/settings";
import type { CommandDef, PanelDef } from "./contract";
import { PanelDock } from "./PanelDock";

/** 面板坞组件测试：挂载用 createRoot + act，不依赖任何具体面板。单列坞（原版口径）。 */

const STORAGE_KEY = "sprite-pipeline.le-dock.v1";

function makePanels(overrides: Partial<PanelDef>[] = []): PanelDef[] {
  const base: PanelDef[] = [
    { id: "alpha", title: "甲面板", order: 1, render: () => createElement("span", null, "甲内容") },
    { id: "beta", title: "乙面板", order: 2, render: () => createElement("span", null, "乙内容") },
  ];
  return base.map((p, i) => ({ ...p, ...(overrides[i] ?? {}) }));
}

let root: Root | null = null;
let host: HTMLDivElement;

function mount(panels: PanelDef[], commands: CommandDef[] = []) {
  act(() => {
    root = createRoot(host);
    root.render(createElement(PanelDock, { panels, commands }));
  });
}

function unmount() {
  act(() => {
    root?.unmount();
  });
  root = null;
}

function dockEl(): HTMLElement | null {
  return document.body.querySelector<HTMLElement>(".le-dock");
}

function requireDock(): HTMLElement {
  const el = dockEl();
  if (!el) throw new Error("面板坞未渲染");
  return el;
}

function sectionEl(id: string): HTMLElement | null {
  return document.body.querySelector<HTMLElement>(`[data-panel-id="${id}"]`);
}

function headEl(id: string): HTMLButtonElement {
  const el = sectionEl(id)?.querySelector<HTMLButtonElement>(".le-dock-panel-head");
  if (!el) throw new Error(`面板 ${id} 的标题按钮未渲染`);
  return el;
}

function toggleBtn(): HTMLButtonElement {
  const el = requireDock().querySelector<HTMLButtonElement>(".le-dock-toggle");
  if (!el) throw new Error("收起按钮未渲染");
  return el;
}

function resizeHandle(): HTMLElement {
  const el = requireDock().querySelector<HTMLElement>(".le-dock-resize");
  if (!el) throw new Error("拖拽条未渲染");
  return el;
}

function click(el: HTMLElement) {
  act(() => {
    el.dispatchEvent(new MouseEvent("click", { bubbles: true }));
  });
}

function pointer(el: HTMLElement, type: string, clientX: number) {
  const Ctor = (globalThis as { PointerEvent?: typeof PointerEvent }).PointerEvent ?? MouseEvent;
  act(() => {
    el.dispatchEvent(new Ctor(type, { bubbles: true, clientX, pointerId: 1 } as PointerEventInit));
  });
}

function loadStoredState(): { width: number; hidden: boolean } | undefined {
  const raw = localStorage.getItem(STORAGE_KEY);
  return raw ? (JSON.parse(raw) as { width: number; hidden: boolean }) : undefined;
}

beforeEach(() => {
  localStorage.removeItem(STORAGE_KEY);
  host = document.createElement("div");
  document.body.appendChild(host);
});

afterEach(() => {
  unmount();
  host.remove();
  localStorage.removeItem(STORAGE_KEY);
});

describe("PanelDock", () => {
  it("按传入顺序渲染面板标题与内容（属性与其它面板同列堆叠）", () => {
    mount(makePanels());
    const sections = Array.from(document.body.querySelectorAll<HTMLElement>(".le-dock-panel"));
    expect(sections.map((s) => s.dataset.panelId)).toEqual(["alpha", "beta"]);
    expect(sectionEl("alpha")?.textContent).toContain("甲面板");
    expect(sectionEl("alpha")?.textContent).toContain("甲内容");
    expect(sectionEl("beta")?.textContent).toContain("乙内容");
  });

  it("面板的 render 收到外壳递来的合并命令表（面板里的按钮是命令入口）", () => {
    const commands: CommandDef[] = [{ id: "x.y", title: "某命令", run: () => {} }];
    const seen: string[][] = [];
    mount(
      [
        {
          id: "alpha",
          title: "甲面板",
          order: 1,
          render: (ctx) => {
            seen.push(ctx.commands.map((c) => c.id));
            return createElement("span", null, "甲内容");
          },
        },
      ],
      commands
    );
    expect(seen[0]).toEqual(["x.y"]);
  });

  it("点面板头：内容消失、aria-expanded 为 false、section 带 collapsed 类；再点恢复", () => {
    mount(makePanels());
    click(headEl("alpha"));
    expect(sectionEl("alpha")?.textContent).not.toContain("甲内容");
    expect(headEl("alpha").getAttribute("aria-expanded")).toBe("false");
    expect(sectionEl("alpha")?.classList.contains("collapsed")).toBe(true);

    click(headEl("alpha"));
    expect(sectionEl("alpha")?.textContent).toContain("甲内容");
    expect(headEl("alpha").getAttribute("aria-expanded")).toBe("true");
    expect(sectionEl("alpha")?.classList.contains("collapsed")).toBe(false);
  });

  it("defaultCollapsed 为 true 的面板初始不渲染内容", () => {
    mount(makePanels([{ defaultCollapsed: true }]));
    expect(sectionEl("alpha")?.textContent).not.toContain("甲内容");
    expect(headEl("alpha").getAttribute("aria-expanded")).toBe("false");
    expect(sectionEl("beta")?.textContent).toContain("乙内容");
  });

  it("折叠后卸载再重新挂载：折叠状态保留（写入坞键）", () => {
    mount(makePanels());
    click(headEl("alpha"));
    unmount();
    expect(localStorage.getItem(STORAGE_KEY)).not.toBeNull();

    mount(makePanels());
    expect(sectionEl("alpha")?.textContent).not.toContain("甲内容");
    expect(headEl("alpha").getAttribute("aria-expanded")).toBe("false");
  });

  it("grow 面板展开时 section 带 grow 类，折叠后没有", () => {
    mount(makePanels([{ grow: true }]));
    expect(sectionEl("alpha")?.classList.contains("grow")).toBe(true);
    click(headEl("alpha"));
    expect(sectionEl("alpha")?.classList.contains("grow")).toBe(false);
  });

  it("点收起按钮：根带 hidden 类、不渲染任何面板、按钮仍在且 title 变「展开面板」；再点恢复", () => {
    mount(makePanels());
    click(toggleBtn());
    expect(requireDock().classList.contains("hidden")).toBe(true);
    expect(document.body.querySelectorAll(".le-dock-panel").length).toBe(0);
    expect(toggleBtn().title).toBe("展开面板");
    expect(toggleBtn().textContent).toBe("«");
    expect(toggleBtn().getAttribute("aria-expanded")).toBe("false");

    click(toggleBtn());
    expect(requireDock().classList.contains("hidden")).toBe(false);
    expect(document.body.querySelectorAll(".le-dock-panel").length).toBe(2);
    expect(toggleBtn().title).toBe("收起面板");
    expect(toggleBtn().textContent).toBe("»");
  });

  it("展开时根元素内联宽度等于默认宽；拖拽条 pointerdown→pointermove→pointerup 后宽度 = 默认宽 + 60", () => {
    mount(makePanels());
    expect(requireDock().style.width).toBe(`${PANEL_DOCK.defaultWidthPx}px`);

    const handle = resizeHandle();
    pointer(handle, "pointerdown", 500);
    pointer(handle, "pointermove", 440);
    pointer(handle, "pointerup", 440);

    expect(requireDock().style.width).toBe(`${PANEL_DOCK.defaultWidthPx + 60}px`);
    expect(loadStoredState()?.width).toBe(PANEL_DOCK.defaultWidthPx + 60);
  });

  it("有独占面板：整列只放它、不带折叠标题；独占面板撤掉后其余面板原样回来", () => {
    mount(makePanels([{}, { exclusive: true, grow: true }]));
    const sections = Array.from(document.body.querySelectorAll<HTMLElement>(".le-dock-panel"));
    expect(sections.map((s) => s.dataset.panelId)).toEqual(["beta"]);
    expect(sectionEl("beta")?.classList.contains("exclusive")).toBe(true);
    expect(sectionEl("beta")?.querySelector(".le-dock-panel-head")).toBeNull();
    expect(sectionEl("beta")?.textContent).toContain("乙内容");

    act(() => root!.render(createElement(PanelDock, { panels: makePanels(), commands: [] })));
    const back = Array.from(document.body.querySelectorAll<HTMLElement>(".le-dock-panel"));
    expect(back.map((s) => s.dataset.panelId)).toEqual(["alpha", "beta"]);
  });

  it("没有面板时整坞不渲染", () => {
    mount([]);
    expect(dockEl()).toBeNull();
    expect(document.body.querySelector(".le-dock")).toBeNull();
  });
});
