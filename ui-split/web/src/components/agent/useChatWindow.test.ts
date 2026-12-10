// @vitest-environment happy-dom
import { act, createElement, createRef } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AgentChatMessage } from "../../api";
import { CHAT_WINDOW_PAGE, useChatWindow } from "./useChatWindow";

const mk = (n: number): AgentChatMessage[] =>
  Array.from({ length: n }, (_, i) => ({ id: `m${i}`, role: "assistant", text: String(i) }) as unknown as AgentChatMessage);

type Handle = ReturnType<typeof useChatWindow>;

describe("聊天历史窗口", () => {
  let root: Root | null = null;
  let handle: Handle | null = null;
  const scrollRef = createRef<HTMLElement>();

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  });
  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    handle = null;
  });

  const mount = async (initial: AgentChatMessage[]) => {
    const host = document.createElement("div");
    root = createRoot(host);
    let current = initial;
    // Probe 必须是稳定的组件类型：每次新建函数会被 React 当成新组件卸载重挂，状态丢失
    function Probe() {
      handle = useChatWindow(current, scrollRef);
      return null;
    }
    const render = async (messages: AgentChatMessage[]) => {
      current = messages;
      await act(async () => root!.render(createElement(Probe)));
    };
    await render(initial);
    return render;
  };

  it("首屏只渲染尾部一页，其余折叠", async () => {
    await mount(mk(200));
    expect(handle!.shown.length).toBe(CHAT_WINDOW_PAGE);
    expect(handle!.hiddenCount).toBe(200 - CHAT_WINDOW_PAGE);
    expect(handle!.shown[0].id).toBe(`m${200 - CHAT_WINDOW_PAGE}`);
  });

  it("新消息追加只在底部增长，窗口起点不被挤走", async () => {
    const render = await mount(mk(200));
    const first = handle!.shown[0].id;
    await render(mk(230));
    expect(handle!.shown[0].id).toBe(first);
    expect(handle!.shown.length).toBe(CHAT_WINDOW_PAGE + 30);
  });

  it("向上展开一页并补回滚动位置", async () => {
    const render = await mount(mk(200));
    const el = document.createElement("div");
    let h = 1000;
    Object.defineProperty(el, "scrollHeight", { get: () => h });
    (scrollRef as { current: HTMLElement | null }).current = el;
    el.scrollTop = 50;
    await act(async () => {
      handle!.loadEarlier(); // 此刻记下高度 1000
      h = 1900; // 提交时多出一页的高度
    });
    expect(handle!.shown.length).toBe(CHAT_WINDOW_PAGE * 2);
    expect(el.scrollTop).toBe(50 + 900);
    void render;
  });

  it("起点消失（换会话/截断）回落到末尾一页", async () => {
    const render = await mount(mk(200));
    await render(mk(100).map((m) => ({ ...m, id: `x${m.id}` })));
    expect(handle!.shown.length).toBe(CHAT_WINDOW_PAGE);
    expect(handle!.shown[0].id).toBe(`xm${100 - CHAT_WINDOW_PAGE}`);
  });
});
