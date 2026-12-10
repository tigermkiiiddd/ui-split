// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({
  onEvent: null as ((ev: unknown) => void) | null,
  snapshotScreen: vi.fn(() => Promise.resolve()),
}));

vi.mock("../api", () => ({ clientLog: vi.fn() }));
vi.mock("../storage/localBackup", () => ({ snapshotScreen: h.snapshotScreen }));
vi.mock("./useServerEvents", () => ({
  useServerEvents: (cb: (ev: unknown) => void) => {
    h.onEvent = cb;
  },
}));

import { snapshotTargetOf, useLocalBackup } from "./useLocalBackup";

describe("snapshotTargetOf 只快照后端清单里的界面", () => {
  const own = ["scr_mine", "scr_bg"];
  it("别人/已删界面的事件不触发快照（SSE 全站广播，不按访客过滤）", () => {
    expect(snapshotTargetOf({ screenId: "scr_foreign" }, "scr_mine", own)).toBeNull();
    expect(snapshotTargetOf({ screenId: "scr_mine" }, "scr_mine", own)).toBe("scr_mine");
  });
  it("清单里的后台界面（run 在别的界面落定）仍快照", () => {
    expect(snapshotTargetOf({ screenId: "scr_bg" }, "scr_mine", own)).toBe("scr_bg");
  });
  it("无 screenId 的事件（reset）归当前界面；没有当前界面则不快照", () => {
    expect(snapshotTargetOf({ screenId: null }, "scr_mine", own)).toBe("scr_mine");
    expect(snapshotTargetOf({ screenId: null }, null, own)).toBeNull();
  });
});


describe("useLocalBackup 页面隐藏时立即快照", () => {
  let root: Root | null = null;
  let host: HTMLDivElement | null = null;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    h.snapshotScreen.mockClear();
    h.onEvent = null;
  });

  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    host?.remove();
    host = null;
    Reflect.deleteProperty(document, "visibilityState");
    vi.useRealTimers();
  });

  /** 挂载 hook，并触发一次 drafts 事件，使 s1 进入防抖等待。 */
  const mountWithPending = async () => {
    function Probe() {
      useLocalBackup(null, ["s1"]);
      return null;
    }
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
    await act(async () => {
      root!.render(createElement(Probe));
    });
    act(() => {
      h.onEvent!({ scope: "drafts", screenId: "s1" });
    });
  };

  const setVisibility = (state: "hidden" | "visible") => {
    Object.defineProperty(document, "visibilityState", { configurable: true, get: () => state });
  };

  it("visibilitychange 到 hidden 时，待执行的防抖快照立即执行", async () => {
    await mountWithPending();
    expect(h.snapshotScreen).not.toHaveBeenCalled();

    setVisibility("hidden");
    act(() => {
      document.dispatchEvent(new Event("visibilitychange"));
    });
    expect(h.snapshotScreen).toHaveBeenCalledTimes(1);
    expect(h.snapshotScreen).toHaveBeenCalledWith("s1", { sessionsChanged: false });

    // 已经刷过，之后不会再因为原定时器触发第二次
    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(h.snapshotScreen).toHaveBeenCalledTimes(1);
  });

  it("uisplit 作业变更事件也进防抖快照（作业正文随快照存）", async () => {
    function Probe() {
      useLocalBackup(null, ["s1"]);
      return null;
    }
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
    await act(async () => {
      root!.render(createElement(Probe));
    });
    act(() => {
      h.onEvent!({ scope: "uisplit", screenId: "s1" });
    });
    expect(h.snapshotScreen).not.toHaveBeenCalled();

    setVisibility("hidden");
    act(() => {
      document.dispatchEvent(new Event("visibilitychange"));
    });
    expect(h.snapshotScreen).toHaveBeenCalledWith("s1", { sessionsChanged: false });
  });

  it("pagehide 时，待执行的防抖快照立即执行", async () => {
    await mountWithPending();
    act(() => {
      window.dispatchEvent(new Event("pagehide"));
    });
    expect(h.snapshotScreen).toHaveBeenCalledTimes(1);
    expect(h.snapshotScreen).toHaveBeenCalledWith("s1", { sessionsChanged: false });
  });

  it("visibilitychange 到 visible 不触发快照，仍按防抖时间执行", async () => {
    await mountWithPending();
    setVisibility("visible");
    act(() => {
      document.dispatchEvent(new Event("visibilitychange"));
    });
    expect(h.snapshotScreen).not.toHaveBeenCalled();

    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(h.snapshotScreen).toHaveBeenCalledTimes(1);
  });
});
