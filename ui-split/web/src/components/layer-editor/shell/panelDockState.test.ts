// @vitest-environment happy-dom
import { describe, expect, it } from "vitest";
import { PANEL_DOCK } from "../../../config/settings";
import {
  clampDockWidth,
  defaultDockState,
  isPanelCollapsed,
  loadDockState,
  resizeDock,
  saveDockState,
  togglePanel,
  toggleDockHidden,
  type DockState,
} from "./panelDockState";

const STORAGE_KEY = "sprite-pipeline.le-dock.v1";

/** 假存储：只实现读写，内容放在 Map 里，不碰真实 localStorage。 */
function fakeStorage(initial?: string, key: string = STORAGE_KEY): { getItem: (k: string) => string | null; setItem: (k: string, v: string) => void; map: Map<string, string> } {
  const map = new Map<string, string>();
  if (initial !== undefined) map.set(key, initial);
  return {
    map,
    getItem: (k) => map.get(k) ?? null,
    setItem: (k, v) => {
      map.set(k, v);
    },
  };
}

const PANEL_A = { id: "a", defaultCollapsed: false };
const PANEL_B = { id: "b", defaultCollapsed: true };

describe("defaultDockState", () => {
  it("宽度等于 settings 默认宽，不隐藏，无折叠记录", () => {
    expect(defaultDockState()).toEqual({ width: PANEL_DOCK.defaultWidthPx, hidden: false, collapsed: {} });
  });
});

describe("clampDockWidth", () => {
  it("夹进 [min, max]", () => {
    expect(clampDockWidth(10)).toBe(PANEL_DOCK.minWidthPx);
    expect(clampDockWidth(99999)).toBe(PANEL_DOCK.maxWidthPx);
    expect(clampDockWidth(333)).toBe(333);
  });

  it("取整", () => {
    expect(clampDockWidth(300.6)).toBe(301);
    expect(clampDockWidth(300.4)).toBe(300);
  });

  it("NaN 回退到默认宽", () => {
    expect(clampDockWidth(NaN)).toBe(PANEL_DOCK.defaultWidthPx);
  });
});

describe("loadDockState", () => {
  it("无存储（getItem 返回 null）→ 默认状态", () => {
    expect(loadDockState(fakeStorage())).toEqual(defaultDockState());
  });

  it("存储抛错 → 默认状态", () => {
    const broken = {
      getItem: () => {
        throw new Error("denied");
      },
    };
    expect(loadDockState(broken)).toEqual(defaultDockState());
  });

  it("非 JSON → 默认状态", () => {
    expect(loadDockState(fakeStorage("{not json"))).toEqual(defaultDockState());
  });

  it("形状不对（顶层非对象 / width 非数字 / collapsed 缺失）→ 默认状态", () => {
    expect(loadDockState(fakeStorage("[1,2]"))).toEqual(defaultDockState());
    expect(loadDockState(fakeStorage(JSON.stringify({ width: "abc", hidden: false, collapsed: {} })))).toEqual(defaultDockState());
    expect(loadDockState(fakeStorage(JSON.stringify({ width: 300, hidden: false })))).toEqual(defaultDockState());
  });

  it("合法：宽度夹取、hidden 取布尔、collapsed 只保留布尔值的键", () => {
    const raw = JSON.stringify({ width: 9999, hidden: true, collapsed: { a: true, b: "x", c: false } });
    expect(loadDockState(fakeStorage(raw))).toEqual({
      width: PANEL_DOCK.maxWidthPx,
      hidden: true,
      collapsed: { a: true, c: false },
    });
  });

  it("缺省 storage 时读 globalThis.localStorage", () => {
    const raw = JSON.stringify({ width: 280, hidden: false, collapsed: { z: true } });
    localStorage.setItem(STORAGE_KEY, raw);
    try {
      expect(loadDockState()).toEqual({ width: 280, hidden: false, collapsed: { z: true } });
    } finally {
      localStorage.removeItem(STORAGE_KEY);
    }
  });
});

describe("saveDockState / loadDockState 往返", () => {
  it("save 后 load 得到同一状态", () => {
    const store = fakeStorage();
    const state: DockState = { width: 412, hidden: true, collapsed: { a: true, b: false } };
    saveDockState(state, store);
    expect(loadDockState(store)).toEqual(state);
  });

  it("写入落在坞自己的键上", () => {
    const store = fakeStorage();
    const state: DockState = { width: 320, hidden: false, collapsed: {} };
    saveDockState(state, store);
    expect(store.map.get(STORAGE_KEY)).toBe(JSON.stringify(state));
  });

  it("写失败静默，不抛", () => {
    const broken = {
      setItem: () => {
        throw new Error("quota");
      },
    };
    expect(() => saveDockState(defaultDockState(), broken)).not.toThrow();
  });
});

describe("isPanelCollapsed", () => {
  it("state.collapsed 里有该 id → 用它的值", () => {
    const state: DockState = { width: 300, hidden: false, collapsed: { b: false, a: true } };
    expect(isPanelCollapsed(state, PANEL_B)).toBe(false);
    expect(isPanelCollapsed(state, PANEL_A)).toBe(true);
  });

  it("没动过 → 以 defaultCollapsed 为准", () => {
    const state = defaultDockState();
    expect(isPanelCollapsed(state, PANEL_B)).toBe(true);
    expect(isPanelCollapsed(state, PANEL_A)).toBe(false);
  });
});

describe("togglePanel", () => {
  it("翻转该面板且返回新对象、不修改入参", () => {
    const before = defaultDockState();
    const after = togglePanel(before, PANEL_A);
    expect(after).not.toBe(before);
    expect(after.collapsed).toEqual({ a: true });
    expect(before.collapsed).toEqual({});
  });

  it("defaultCollapsed 为 true 的面板第一次翻转得到展开", () => {
    const once = togglePanel(defaultDockState(), PANEL_B);
    expect(isPanelCollapsed(once, PANEL_B)).toBe(false);
    const twice = togglePanel(once, PANEL_B);
    expect(isPanelCollapsed(twice, PANEL_B)).toBe(true);
  });
});

describe("toggleDockHidden", () => {
  it("翻转 hidden，不修改入参", () => {
    const before = defaultDockState();
    const after = toggleDockHidden(before);
    expect(after.hidden).toBe(true);
    expect(before.hidden).toBe(false);
    expect(toggleDockHidden(after).hidden).toBe(false);
  });
});

describe("resizeDock", () => {
  it("dx 为负（指针向左）= 变宽", () => {
    const state = defaultDockState();
    expect(resizeDock(state, 300, -60).width).toBe(360);
  });

  it("dx 为正（指针向右）= 变窄", () => {
    expect(resizeDock(defaultDockState(), 300, 60).width).toBe(240);
  });

  it("夹取上下限且不修改入参", () => {
    const state = defaultDockState();
    expect(resizeDock(state, 300, -10000).width).toBe(PANEL_DOCK.maxWidthPx);
    expect(resizeDock(state, 300, 10000).width).toBe(PANEL_DOCK.minWidthPx);
    expect(state.width).toBe(PANEL_DOCK.defaultWidthPx);
  });
});
