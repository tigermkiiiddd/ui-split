// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { MenuBar } from "./MenuBar";

/** 顶栏中段槽：状态条（GenerationStatus）经 center 渲染在 .le-menu-bar 内，不落进舞台。 */
describe("MenuBar center slot", () => {
  let container: HTMLDivElement;
  let root: Root;

  beforeEach(() => {
    (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
    container = document.createElement("div");
    document.body.appendChild(container);
    root = createRoot(container);
  });

  afterEach(async () => {
    await act(async () => root.unmount());
    container.remove();
  });

  it("center 内容位于顶栏内，且不在舞台容器里", async () => {
    await act(async () => {
      root.render(createElement(MenuBar, { menus: [], center: createElement("span", { className: "probe" }, "状态") }));
    });
    const probe = container.querySelector(".le-menu-bar .le-menu-center .probe");
    expect(probe).not.toBeNull();
    expect(container.querySelector(".le-stage-wrap")).toBeNull();
  });
});
