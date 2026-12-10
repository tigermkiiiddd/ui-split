// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { RestoreOutcome } from "./storage/localBackup";

/**
 * 本地备份按需单界面同步（2026-11-30 修复登录全量同步 Bug）：
 * - 登录后只拉轻量清单，0 自动全量同步；后端为空且只有本地界面时保持未选（activeId=null）；
 * - 仅当用户显式选中某个本地独有界面时，才对那 1 个界面调用 `restoreScreenInBackground`；
 * - 下拉框后缀严格反映真实态：本地 / 同步中 / 同步失败 / 已在后端（无后缀）；
 * - 失败后立即退出同步中态、标「同步失败」、不死循环也不触发 refill；切走再切回可重试；
 * - 下拉框重名项附短 id（去 `scr_` 前缀后取后 8 位）区分。
 */

const apiMocks = vi.hoisted(() => ({
  fetchScreens: vi.fn(),
  createScreen: vi.fn(),
}));
const authState = vi.hoisted(() => ({ me: { linked: true, expired: false } as null | { linked: boolean; expired?: boolean } }));
const seen = vi.hoisted(() => ({
  editor: [] as Array<{ screenId: string; syncing: boolean }>,
  agent: [] as Array<{ screenId: string | null; syncing: boolean; enabled: boolean }>,
}));
const restore = vi.hoisted(() => ({
  localScreens: [] as Array<Record<string, unknown>>,
  resolvers: new Map<string, Array<(o: RestoreOutcome) => void>>(),
  restoreScreenInBackground: vi.fn(),
  refillScreenFromLocal: vi.fn(),
}));

vi.mock("./api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("./api")>();
  return { ...actual, ...apiMocks, clientLog: vi.fn(), sendHeartbeat: vi.fn() };
});
vi.mock("./hooks/useModelscopeAuth", () => ({
  useModelscopeAuth: () => ({
    me: authState.me,
    notice: null,
    busy: false,
    login: () => undefined,
    logout: async () => undefined,
    refresh: async () => null,
    failureParam: "modelscope_login",
  }),
}));
vi.mock("./components/layer-editor/LayerEditor", () => ({
  LayerEditor: (p: { screenId: string; syncing?: boolean; topbarExtras?: unknown }) => {
    seen.editor.push({ screenId: p.screenId, syncing: p.syncing === true });
    return createElement("div", null, p.topbarExtras as never);
  },
}));
vi.mock("./components/agent/AgentConversationContext", () => ({
  AgentConversationProvider: (p: { children: unknown; screenId: string | null; syncing?: boolean; enabled?: boolean }) => {
    seen.agent.push({ screenId: p.screenId, syncing: p.syncing === true, enabled: p.enabled === true });
    return p.children;
  },
}));
vi.mock("./hooks/useServerEvents", () => ({ useServerEvents: () => undefined, useReconnectOnLogin: () => undefined }));
vi.mock("./storage/localBackup", () => ({
  localScreenMetas: async () => restore.localScreens,
  restoreScreenInBackground: (id: string) => restore.restoreScreenInBackground(id),
  refillScreenFromLocal: (id: string) => restore.refillScreenFromLocal(id),
  snapshotScreen: async () => {},
  deleteScreenEverywhere: async () => {},
}));

import App from "./App";

let root: Root | null = null;
let host: HTMLDivElement;

async function flush() {
  for (let i = 0; i < 6; i += 1) await act(async () => {});
}

function getSelect(): HTMLSelectElement {
  return document.body.querySelector<HTMLSelectElement>(".le-head-screen select")!;
}

function optionTexts(): Record<string, string> {
  const out: Record<string, string> = {};
  for (const opt of Array.from(getSelect().options)) {
    if (opt.value) out[opt.value] = opt.textContent ?? "";
  }
  return out;
}

function chooseScreen(screenId: string) {
  act(() => {
    const sel = getSelect();
    sel.value = screenId;
    sel.dispatchEvent(new Event("change", { bubbles: true }));
  });
}

function resolveRestore(screenId: string, outcome: RestoreOutcome) {
  const queue = restore.resolvers.get(screenId);
  const fn = queue?.shift();
  if (!fn) throw new Error(`no pending restore resolver for ${screenId}`);
  fn(outcome);
}

describe("按需单界面同步与下拉框真实状态", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    seen.editor.length = 0;
    seen.agent.length = 0;
    restore.localScreens = [];
    restore.resolvers.clear();
    restore.restoreScreenInBackground.mockReset().mockImplementation(
      (id: string) =>
        new Promise<RestoreOutcome>((resolve) => {
          const list = restore.resolvers.get(id) ?? [];
          list.push(resolve);
          restore.resolvers.set(id, list);
        })
    );
    restore.refillScreenFromLocal.mockReset().mockResolvedValue("none");
    apiMocks.fetchScreens.mockReset();
    apiMocks.createScreen.mockReset();
    host = document.createElement("div");
    document.body.appendChild(host);
  });

  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    host.remove();
  });

  it("登录后后端为空、只有本地界面：0 自动全量同步，保持未选，下拉框标「（本地）」", async () => {
    apiMocks.fetchScreens.mockResolvedValue([]);
    restore.localScreens = [
      { screenId: "scr_L1", name: "本地一", versionKey: "v1" },
      { screenId: "scr_L2", name: "本地二", versionKey: "v1" },
    ];

    act(() => {
      root = createRoot(host);
      root.render(createElement(App));
    });
    await flush();

    expect(restore.restoreScreenInBackground).not.toHaveBeenCalled();
    expect(restore.refillScreenFromLocal).not.toHaveBeenCalled();
    expect(apiMocks.createScreen).not.toHaveBeenCalled();
    expect(getSelect().value).toBe("");
    expect(optionTexts()).toEqual({
      scr_L1: "本地一（本地）",
      scr_L2: "本地二（本地）",
    });
    expect(seen.editor.at(-1)).toEqual({ screenId: "default", syncing: false });
    expect(seen.agent.at(-1)).toMatchObject({ screenId: null, syncing: false, enabled: false });
  });

  it("仅选中某本地界面时同步该界面，不碰其它本地界面；完成后切到真界面并去后缀", async () => {
    apiMocks.fetchScreens.mockResolvedValue([]);
    restore.localScreens = [
      { screenId: "scr_L1", name: "本地一", versionKey: "v1" },
      { screenId: "scr_L2", name: "本地二", versionKey: "v1" },
    ];

    act(() => {
      root = createRoot(host);
      root.render(createElement(App));
    });
    await flush();
    expect(restore.restoreScreenInBackground).not.toHaveBeenCalled();

    // 用户显式选中 scr_L1
    chooseScreen("scr_L1");
    await flush();

    expect(restore.restoreScreenInBackground).toHaveBeenCalledTimes(1);
    expect(restore.restoreScreenInBackground).toHaveBeenCalledWith("scr_L1");
    expect(optionTexts()).toEqual({
      scr_L1: "本地一（同步中）",
      scr_L2: "本地二（本地）",
    });
    expect(seen.editor.at(-1)).toEqual({ screenId: "default", syncing: true });
    expect(seen.agent.at(-1)).toMatchObject({ screenId: null, syncing: true, enabled: false });

    // 后端已补齐 scr_L1，恢复返回 ok
    apiMocks.fetchScreens.mockResolvedValue([
      { screenId: "scr_L1", name: "本地一", currentVersionId: "v1", layoutJson: null, createdAt: "", updatedAt: "" },
    ]);
    await act(async () => {
      resolveRestore("scr_L1", { ok: true });
    });
    await flush();

    expect(restore.restoreScreenInBackground).toHaveBeenCalledTimes(1);
    expect(optionTexts()).toEqual({
      scr_L1: "本地一",
      scr_L2: "本地二（本地）",
    });
    expect(seen.editor.at(-1)).toEqual({ screenId: "scr_L1", syncing: false });
    expect(seen.agent.at(-1)).toMatchObject({ screenId: "scr_L1", syncing: false, enabled: true });
  });

  it("同步失败后退出同步中态并标「（同步失败）」，不自动死循环也不走 refill；切回可重试", async () => {
    apiMocks.fetchScreens.mockResolvedValue([
      { screenId: "scr_B", name: "后端界面", currentVersionId: null, layoutJson: null, createdAt: "", updatedAt: "" },
    ]);
    restore.localScreens = [{ screenId: "scr_L1", name: "本地一", versionKey: "v1" }];

    act(() => {
      root = createRoot(host);
      root.render(createElement(App));
    });
    await flush();

    // 默认选后端界面，不触发本地同步
    expect(getSelect().value).toBe("scr_B");
    expect(restore.restoreScreenInBackground).not.toHaveBeenCalled();

    // 切到本地界面触发同步
    chooseScreen("scr_L1");
    await flush();
    expect(restore.restoreScreenInBackground).toHaveBeenCalledTimes(1);
    expect(optionTexts().scr_L1).toBe("本地一（同步中）");
    expect(seen.editor.at(-1)).toEqual({ screenId: "default", syncing: true });

    // 同步失败
    await act(async () => {
      resolveRestore("scr_L1", { ok: false, reason: "上传超时" });
    });
    await flush();

    // 立即退出同步中态，标「同步失败」，不自动重复触发，也不对本地界面发 refill
    expect(restore.restoreScreenInBackground).toHaveBeenCalledTimes(1);
    expect(restore.refillScreenFromLocal).not.toHaveBeenCalledWith("scr_L1");
    expect(optionTexts().scr_L1).toBe("本地一（同步失败）");
    expect(seen.editor.at(-1)).toEqual({ screenId: "default", syncing: false });
    expect(seen.agent.at(-1)).toMatchObject({ screenId: null, syncing: false, enabled: false });
    expect(document.body.querySelector(".le-head-notice")?.textContent ?? "").toContain("上传超时");

    // 切走再切回 scr_L1：清掉失败态并重新触发恢复
    chooseScreen("scr_B");
    await flush();
    expect(optionTexts().scr_L1).toBe("本地一（同步失败）");

    chooseScreen("scr_L1");
    await flush();
    expect(restore.restoreScreenInBackground).toHaveBeenCalledTimes(2);
    expect(optionTexts().scr_L1).toBe("本地一（同步中）");
    expect(seen.editor.at(-1)).toEqual({ screenId: "default", syncing: true });
  });

  it("下拉框重名项附短 id（去 scr_ 前缀后取后 8 位）区分，非重名项不附", async () => {
    apiMocks.fetchScreens.mockResolvedValue([
      { screenId: "scr_ccfc5c9c", name: "录屏幕测试", currentVersionId: null, layoutJson: null, createdAt: "", updatedAt: "" },
      { screenId: "scr_unique01", name: "独立命名", currentVersionId: null, layoutJson: null, createdAt: "", updatedAt: "" },
    ]);
    restore.localScreens = [
      { screenId: "scr_20261130_99aa11bb", name: "录屏幕测试", versionKey: "v1" },
    ];

    act(() => {
      root = createRoot(host);
      root.render(createElement(App));
    });
    await flush();

    expect(optionTexts()).toEqual({
      scr_ccfc5c9c: "录屏幕测试 · ccfc5c9c",
      scr_unique01: "独立命名",
      scr_20261130_99aa11bb: "录屏幕测试 · 99aa11bb（本地）",
    });
    expect(restore.restoreScreenInBackground).not.toHaveBeenCalled();
  });
});
