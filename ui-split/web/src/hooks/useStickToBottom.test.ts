// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { isAtBottom, useStickToBottom } from "./useStickToBottom";

/** 可控 ResizeObserver：记录观察目标，由用例手动触发回调（happy-dom 不自己派发尺寸变化）。 */
class FakeRO {
  static instances: FakeRO[] = [];
  targets = new Set<Element>();
  constructor(private cb: ResizeObserverCallback) {
    FakeRO.instances.push(this);
  }
  observe(t: Element) {
    this.targets.add(t);
  }
  unobserve(t: Element) {
    this.targets.delete(t);
  }
  disconnect() {
    this.targets.clear();
  }
  fire() {
    this.cb([], this as unknown as ResizeObserver);
  }
}

type Handle = ReturnType<typeof useStickToBottom<HTMLDivElement>>;

describe("聊天流吸底跟随", () => {
  let root: Root | null = null;
  let host: HTMLDivElement | null = null;
  let handle: Handle | null = null;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    FakeRO.instances = [];
    vi.stubGlobal("ResizeObserver", FakeRO);
  });

  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    host?.remove();
    handle = null;
  });

  /** 挂载日志区；happy-dom 不算布局，故用 getter 直接给出滚动几何。 */
  const mount = async (geometry: { scrollHeight: number; clientHeight: number }) => {
    function Probe() {
      handle = useStickToBottom<HTMLDivElement>();
      return createElement("div", { ref: handle.ref as never });
    }
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
    await act(async () => {
      root!.render(createElement(Probe));
    });
    const el = host.querySelector("div") as HTMLDivElement;
    Object.defineProperty(el, "scrollHeight", { get: () => geometry.scrollHeight });
    Object.defineProperty(el, "clientHeight", { get: () => geometry.clientHeight });
    return el;
  };

  const scrollTo = async (el: HTMLDivElement, top: number) => {
    el.scrollTop = top;
    await act(async () => {
      el.dispatchEvent(new Event("scroll"));
    });
  };

  it("滚动条不在最底部：下方继续冒内容不写 scrollTop", async () => {
    const el = await mount({ scrollHeight: 1000, clientHeight: 400 });
    await scrollTo(el, 600); // 先在最底
    await scrollTo(el, 300); // 上滚读到中段
    el.scrollTop = 300;
    FakeRO.instances.at(-1)!.fire(); // 下方新卡/流式增长
    expect(el.scrollTop).toBe(300);
  });

  it("内容增高后的 scroll 事件不能把贴底者误判成阅读者", async () => {
    const geo = { scrollHeight: 1000, clientHeight: 400 };
    const el = await mount(geo);
    await scrollTo(el, 600); // 贴底
    geo.scrollHeight = 1300; // 流式增长，ResizeObserver 尚未回调
    await scrollTo(el, 600); // 期间来了一次 scroll 事件（离底 300）
    FakeRO.instances.at(-1)!.fire();
    expect(el.scrollTop).toBe(1300);
  });

  it("滚轮向上立即脱钩，不等 scroll 事件", async () => {
    const el = await mount({ scrollHeight: 1000, clientHeight: 400 });
    await scrollTo(el, 600);
    await act(async () => {
      el.dispatchEvent(new WheelEvent("wheel", { deltaY: -40 }));
    });
    FakeRO.instances.at(-1)!.fire();
    expect(el.scrollTop).toBe(600);
  });

  it("滚动条拉在最底部：下方冒内容跟到底", async () => {
    const el = await mount({ scrollHeight: 1000, clientHeight: 400 });
    await scrollTo(el, 600); // 贴底
    el.scrollTop = 600;
    FakeRO.instances.at(-1)!.fire();
    expect(el.scrollTop).toBe(1000);
  });

  it("上滚脱钩、拉回最底重新吸附（容差只吃取整误差）", async () => {
    const el = await mount({ scrollHeight: 1000, clientHeight: 400 });
    await scrollTo(el, 600);
    await scrollTo(el, 580); // 离底 20px：不再算「在最底部」
    el.scrollTop = 580;
    FakeRO.instances.at(-1)!.fire();
    expect(el.scrollTop).toBe(580);
    await scrollTo(el, 596); // 离底 4px：取整误差内仍算贴底
    el.scrollTop = 596;
    FakeRO.instances.at(-1)!.fire();
    expect(el.scrollTop).toBe(1000);
  });

  it("提交消息主动吸附：无论此前读到哪里都钉回底部", async () => {
    const el = await mount({ scrollHeight: 1000, clientHeight: 400 });
    await scrollTo(el, 100);
    await act(async () => {
      handle!.stick();
    });
    expect(el.scrollTop).toBe(1000);
    el.scrollTop = 1000;
    FakeRO.instances.at(-1)!.fire();
    expect(el.scrollTop).toBe(1000);
  });

  it("isAtBottom 只认最底部", () => {
    expect(isAtBottom({ scrollTop: 600, scrollHeight: 1000, clientHeight: 400 })).toBe(true);
    expect(isAtBottom({ scrollTop: 597, scrollHeight: 1000, clientHeight: 400 })).toBe(true);
    expect(isAtBottom({ scrollTop: 500, scrollHeight: 1000, clientHeight: 400 })).toBe(false);
    // 内容不满一屏：天然贴底
    expect(isAtBottom({ scrollTop: 0, scrollHeight: 300, clientHeight: 400 })).toBe(true);
  });
});
