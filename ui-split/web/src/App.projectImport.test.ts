// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

/**
 * 顶栏「导入工程」入口的接线回归：它是**独立入口**（不复用「导入图片」按钮/隐藏 input），
 * 选文件后调 importProjectFile 并把界面切到导入的那个。
 */

const importProjectFile = vi.hoisted(() => vi.fn(async () => ({
  screenId: "scr_restored",
  versionKey: "v-restored",
  name: "导入的界面",
  width: 8,
  height: 6,
  screenCreated: true,
  versionCreated: true,
  layoutRestored: false,
  assetCount: 3,
  draftHasChanges: true,
})));

vi.mock("./api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("./api")>();
  return {
    ...actual,
    importProjectFile,
    fetchScreens: vi.fn(async () => [
      { screenId: "scr_1", name: "原界面", currentVersionId: "v1", layoutJson: null, createdAt: "", updatedAt: "" },
      { screenId: "scr_restored", name: "导入的界面", currentVersionId: "v-restored", layoutJson: null, createdAt: "", updatedAt: "" },
    ]),
    clientLog: vi.fn(),
  };
});
// 编辑器本体这里不关心（它有自己的一整套测试），桩成只渲染宿主入口的薄壳，避免拉草稿/任务等重链路。
vi.mock("./components/layer-editor/LayerEditor", () => ({
  LayerEditor: (p: { topbarExtras?: unknown }) =>
    createElement("div", { className: "le-menu-bar" }, p.topbarExtras as never),
}));
vi.mock("./hooks/useServerEvents", () => ({ useServerEvents: () => undefined, useReconnectOnLogin: () => undefined }));
// 本地快照（IndexedDB）在 happy-dom 里不存在：桩掉，启动恢复 / 回灌 = 无事可做
vi.mock("./storage/localBackup", () => ({
  localScreenMetas: async () => [],
  restoreScreenInBackground: async () => ({ ok: true }),
  refillScreenFromLocal: async () => "none",
  snapshotScreen: async () => {},
  deleteScreenEverywhere: async () => {},
}));
// 顶栏的魔搭登录态本用例不关心（它会去 /me 回源，测试里没有后端）。
vi.mock("./hooks/useModelscopeAuth", () => ({
  useModelscopeAuth: () => ({
    me: { linked: true, expired: false },
    notice: null,
    busy: false,
    login: () => undefined,
    logout: async () => undefined,
    refresh: async () => null,
    failureParam: "modelscope_login",
  }),
}));
// Agent 会话 Provider 会自己去拉会话列表（测试里无需真网络请求）。
vi.mock("./components/agent/AgentConversationContext", () => ({
  AgentConversationProvider: ({ children }: { children: unknown }) => children,
  useAgentConversationAvailable: () => false,
}));

import App from "./App";

let root: Root | null = null;
let host: HTMLDivElement;

function mountApp() {
  act(() => {
    root = createRoot(host);
    root.render(createElement(App));
  });
}

function buttonByText(text: string): HTMLButtonElement | undefined {
  return Array.from(document.body.querySelectorAll<HTMLButtonElement>("button.le-head-act")).find(
    (b) => b.textContent === text
  );
}

describe("顶栏导入工程", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    window.localStorage.clear();
    host = document.createElement("div");
    document.body.appendChild(host);
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    vi.unstubAllGlobals();
    vi.clearAllMocks();
  });

  it("「导入工程」与「导入图片」是两个独立按钮，各带自己的 file input", async () => {
    mountApp();
    await act(async () => {});
    expect(buttonByText("导入图片")).toBeDefined();
    expect(buttonByText("导入工程")).toBeDefined();
    const inputs = Array.from(document.body.querySelectorAll<HTMLInputElement>('input[type="file"]'));
    // 一个收图片（accept 是图片 MIME），一个收工程 zip
    expect(inputs.some((i) => i.accept.includes("image/png"))).toBe(true);
    expect(inputs.some((i) => i.accept.includes(".zip"))).toBe(true);
  });

  it("选工程文件后调 importProjectFile；档位按导入结果切换界面并提示", async () => {
    mountApp();
    await act(async () => {});
    const zipInput = Array.from(document.body.querySelectorAll<HTMLInputElement>('input[type="file"]')).find((i) =>
      i.accept.includes(".zip")
    )!;
    const file = new File([new Uint8Array([0x50, 0x4b, 3, 4])], "工程.uisp.zip", { type: "application/zip" });
    Object.defineProperty(zipInput, "files", { value: [file], configurable: true });
    await act(async () => {
      zipInput.dispatchEvent(new Event("change", { bubbles: true }));
      // 等 arrayBuffer + importProjectFile + refresh 链走完
      await new Promise((r) => setTimeout(r, 0));
      await new Promise((r) => setTimeout(r, 0));
    });
    expect(importProjectFile).toHaveBeenCalledTimes(1);
    const [calledName, calledBytes] = importProjectFile.mock.calls[0] as unknown as [string, ArrayBuffer];
    expect(calledName).toBe("工程.uisp.zip");
    expect(new Uint8Array(calledBytes)[0]).toBe(0x50);
    const select = document.body.querySelector<HTMLSelectElement>(".le-head-screen select")!;
    expect(select.value).toBe("scr_restored");
    expect(document.body.querySelector(".le-head-notice")?.textContent ?? "").toContain("导入的界面");
  });
});
