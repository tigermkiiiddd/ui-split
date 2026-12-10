// @vitest-environment happy-dom
import { act, createElement, type ComponentProps } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { closeMenus, openMenuItem } from "./menuTestKit";

vi.mock("./LayerStage", () => ({ LayerStage: () => null }));
// 编辑器挂载即订阅 SSE（草稿 drafts 回源）；jsdom 无 EventSource，测试里桩掉订阅
vi.mock("../../hooks/useServerEvents", () => ({ useServerEvents: () => undefined }));

import { LayerEditor } from "./LayerEditor";

/**
 * 顶栏菜单接线（LayerEditor 整体挂载）：命令登记 → 菜单树 → 右端按钮 → 快捷键 同一份登记。
 * 各命令自己的可用条件在 plugins/*.test.ts 锁；这里只锁接线：菜单标题、右端按钮、菜单与按键共用同一条命令、
 * 菜单展开时编辑器快捷键让路。
 */

function props(extra?: Partial<ComponentProps<typeof LayerEditor>>): ComponentProps<typeof LayerEditor> {
  return {
    screenId: "scr_1",
    ...extra,
  };
}

let root: Root | null = null;
let host: HTMLDivElement;

function mountEditor(extra?: Partial<ComponentProps<typeof LayerEditor>>) {
  const p = props(extra);
  act(() => {
    root = createRoot(host);
    root.render(createElement(LayerEditor, p));
  });
  return p;
}

function pressKey(key: string, code: string, init: KeyboardEventInit = {}) {
  act(() => {
    window.dispatchEvent(new KeyboardEvent("keydown", { key, code, bubbles: true, cancelable: true, ...init }));
  });
}

function statusText(): string {
  return document.body.querySelector(".le-status")?.textContent ?? "";
}

function rightButton(text: string): HTMLButtonElement | undefined {
  return Array.from(document.body.querySelectorAll<HTMLButtonElement>(".le-head-right button")).find(
    (b) => b.textContent === text
  );
}

describe("LayerEditor 顶栏菜单接线", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    window.localStorage.clear();
    host = document.createElement("div");
    document.body.appendChild(host);
    (Element.prototype as unknown as { scrollIntoView?: () => void }).scrollIntoView = vi.fn();
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    delete (Element.prototype as unknown as { scrollIntoView?: unknown }).scrollIntoView;
    vi.unstubAllGlobals();
  });

  it("顶栏菜单标题：编辑 / 图像 / 图层 / 选择 / 视图（没有「文件」菜单；AI 不进顶栏；没有命令的「窗口」不出现）", () => {
    mountEditor();
    const titles = Array.from(document.body.querySelectorAll(".le-menu-title")).map((b) => b.textContent);
    expect(titles).toEqual(["编辑", "图像", "图层", "选择", "视图"]);
  });

  it("右端区域 = 下载素材包 / 导出工程（常驻可见）；没有关闭按钮（产品就是编辑器）", () => {
    mountEditor();
    expect(document.body.querySelector(".le-head-right .le-label")).toBeNull();
    // M2 从占位空白文档起编（LAYER_EDITOR.newCanvasSidePx）；文档装载链路 M3 随 screens 契约接回
    expect(document.body.querySelector(".le-foot .le-status-size")?.textContent).toBe("1024×1024");
    const labels = Array.from(document.body.querySelectorAll(".le-head-right button")).map((b) => b.textContent);
    // 导出两钮（魔搭登录已随登录机制拆除）
    expect(labels).toHaveLength(2);
    expect(labels[0]).toBe("下载素材包");
    expect(labels[1]).toBe("导出工程");
  });

  it("没有右端「关闭」按钮，图层菜单里也没有「关闭」命令（删除壳层：关掉会退回空界面）", () => {
    mountEditor();
    expect(rightButton("关闭")).toBeUndefined();
    expect(() => openMenuItem("图层", "file.close")).toThrow();
    closeMenus();
  });

  it("没有失败层：图层菜单里没有「重试载入」", () => {
    mountEditor();
    expect(() => openMenuItem("图层", "file.retryFailedLayers")).toThrow();
    closeMenus();
  });

  it("菜单项与快捷键走同一条命令：菜单「全选」与 Ctrl+A 效果一致", () => {
    mountEditor();
    expect(statusText()).toBe("无选区");
    const item = openMenuItem("选择", "select.all");
    act(() => item.click());
    expect(statusText()).toContain("选区 1024×1024");
    // 取消选择（Ctrl+D）后再用 Ctrl+A
    pressKey("d", "KeyD", { ctrlKey: true });
    expect(statusText()).toBe("无选区");
    pressKey("a", "KeyA", { ctrlKey: true });
    expect(statusText()).toContain("选区 1024×1024");
  });

  it("反选在无选区时置灰；全选后可用", () => {
    mountEditor();
    expect(openMenuItem("选择", "select.invert").disabled).toBe(true);
    closeMenus();
    pressKey("a", "KeyA", { ctrlKey: true });
    expect(openMenuItem("选择", "select.invert").disabled).toBe(false);
    closeMenus();
  });

  it("视图菜单的勾选型命令反映真实状态：标尺默认开，Ctrl+R 切换后菜单项取消勾选", () => {
    mountEditor();
    expect(openMenuItem("视图", "view.ruler").getAttribute("aria-checked")).toBe("true");
    closeMenus();
    pressKey("r", "KeyR", { ctrlKey: true });
    expect(openMenuItem("视图", "view.ruler").getAttribute("aria-checked")).toBe("false");
    closeMenus();
  });

  it("菜单展开期间编辑器快捷键让路：Ctrl+A 不全选；收起后恢复", () => {
    mountEditor();
    openMenuItem("图层", "layer.newBlank"); // 只为展开菜单
    pressKey("a", "KeyA", { ctrlKey: true });
    expect(statusText()).toBe("无选区");
    closeMenus();
    pressKey("a", "KeyA", { ctrlKey: true });
    expect(statusText()).toContain("选区 1024×1024");
  });

  it("图像 → 底色 → 自定义…：点击会点开隐藏取色器", () => {
    mountEditor();
    const input = document.body.querySelector<HTMLInputElement>('input[type="color"][style*="display: none"]');
    expect(input).not.toBeNull();
    const click = vi.spyOn(input as HTMLInputElement, "click");
    const item = openMenuItem("图像", "image.bg.custom", "底色");
    act(() => item.click());
    expect(click).toHaveBeenCalledTimes(1);
  });
});
