// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

/**
 * 「没画布还是不能聊天」回归：没有选定界面（screenId=null）时 Agent 输入框必须可用，
 * 发消息按既有占位身份 "default" 落到后端会话——agent 要在「什么都没有」时就能先聊需求。
 *
 * 断言口径：
 * - 输入层门控解除：textarea 不 disabled；
 * - 发送真的发出：agentRunStart 被调到，且 projectId（ui-split 后端里承载 screenId）为 "default"；
 * - 选定界面时行为不变：同样能发，projectId 是该界面 id。
 */

const apiMocks = vi.hoisted(() => {
  const sessionOf = (projectId: string) => ({
    sessionId: "as_new",
    projectId,
    title: "新对话",
    canvasId: null,
    createdAt: 1,
    updatedAt: 1,
    total: 0,
    reset: true,
    messages: [],
    compactionState: "idle",
    canCompact: false,
  });
  return {
    sessionOf,
    listAgentSessions: vi.fn(async () => []),
    createAgentSession: vi.fn(async (projectId: string) => sessionOf(projectId)),
    getAgentSession: vi.fn(async (projectId: string) => sessionOf(projectId)),
    fetchProviders: vi.fn(async () => ({
      providers: [],
      adapters: { image: [], imageTask: [], video: [], text: [] },
      defaults: null,
      configManaged: false,
    })),
    agentRunStart: vi.fn(async (projectId: string) => ({
      ok: true,
      runId: "run_1",
      sessionId: "as_new",
      status: "running",
      projectId,
    })),
    agentRunCancel: vi.fn(async () => ({ ok: true, status: "cancelling" })),
    agentRunUsageGet: vi.fn(async () => ({ runId: "run_1", status: "running", usage: null })),
    compactAgentSession: vi.fn(async () => ({ ok: true, status: "nothing_to_compact", canCompact: false })),
    truncateAgentSession: vi.fn(async () => ({ ok: true })),
    deleteAgentSession: vi.fn(async () => ({ ok: true })),
    postAgentSessionMessage: vi.fn(async () => ({ ok: true })),
  };
});

vi.mock("../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api")>();
  return { ...actual, ...apiMocks };
});
// SSE 单通道在测试里不建连；只记下订阅回调，需要时由用例手动推事件。
const sse = vi.hoisted(() => ({ handler: null as null | ((ev: Record<string, unknown>) => void) }));
vi.mock("../../hooks/useServerEvents", () => ({
  useServerEvents: (h: (ev: Record<string, unknown>) => void) => {
    sse.handler = h;
  },
}));
// run 瞬态仓是模块级单例（真实现跨用例串状态，前一条 run 会把后面每条都算成 busy）。
// 本用例只验证「能不能发」，用恒空的注册表把 busy 固定为 false。
vi.mock("../../hooks/useAgentRuns", () => ({
  useAgentRunRegistry: () => ({
    runningSessionIds: [],
    beginRun: () => undefined,
    attachRunId: () => undefined,
    applyTokenDelta: () => undefined,
    stopRun: () => undefined,
    endRun: () => undefined,
    getRun: () => null,
    listRuns: () => [],
    findSessionByRunId: () => null,
  }),
  useAgentRunState: () => null,
}));
// 魔搭登录态本用例不关心；避免它去 /me 拉网络。
vi.mock("../../hooks/useModelscopeAuth", () => ({
  useModelscopeAuth: () => ({
    me: null,
    notice: null,
    busy: false,
    login: () => undefined,
    logout: async () => undefined,
    refresh: async () => null,
  }),
}));

import { AgentConversationProvider, AGENT_NO_SCREEN_SCOPE } from "./AgentConversationContext";
import { AgentChatView } from "./AgentChatView";
import { loadLastAgentSessionId } from "../../session";

let root: Root | null = null;
let host: HTMLDivElement;

function mount(screenId: string | null, onScreenMoved?: (id: string) => void) {
  act(() => {
    root = createRoot(host);
    root.render(
      createElement(AgentConversationProvider, { screenId, onScreenMoved, children: createElement(AgentChatView) })
    );
  });
}

async function flush() {
  for (let i = 0; i < 4; i += 1) await act(async () => {});
}

function textarea(): HTMLTextAreaElement {
  const el = host.querySelector<HTMLTextAreaElement>("textarea.agent-form textarea") ??
    host.querySelector<HTMLTextAreaElement>("textarea");
  if (!el) throw new Error("composer textarea missing");
  return el;
}

/** 真打字：写 value + 派发 input（React 的 onChange 由它触发），再按 Enter 提交。 */
function typeAndSend(text: string) {
  const ta = textarea();
  const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")?.set;
  act(() => {
    setter?.call(ta, text);
    ta.dispatchEvent(new Event("input", { bubbles: true }));
    ta.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", bubbles: true, cancelable: true }));
  });
}

describe("Agent 无界面也能聊天", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    window.localStorage.clear();
    host = document.createElement("div");
    document.body.appendChild(host);
    apiMocks.agentRunStart.mockClear();
    apiMocks.listAgentSessions.mockClear();
    apiMocks.createAgentSession.mockClear();
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    vi.unstubAllGlobals();
    vi.clearAllMocks();
  });

  it("screenId=null 时输入框不禁用（没有界面也放行输入）", async () => {
    mount(null);
    await flush();
    expect(textarea().disabled).toBe(false);
  });

  it("screenId=null 时能发出消息，会话按占位身份 default 寻址", async () => {
    mount(null);
    await flush();
    typeAndSend("做一个游戏主菜单 UI");
    await flush();
    expect(apiMocks.agentRunStart).toHaveBeenCalledTimes(1);
    const [projectId, body] = apiMocks.agentRunStart.mock.calls[0] as unknown as [
      string,
      { message: string; sessionId?: string },
    ];
    expect(projectId).toBe(AGENT_NO_SCREEN_SCOPE);
    expect(projectId).toBe("default");
    expect(body.message).toBe("做一个游戏主菜单 UI");
    expect(body.sessionId).toBe("as_new");
  });

  it("选定界面时行为不变：消息按该界面 id 发出", async () => {
    mount("scr_42");
    await flush();
    expect(textarea().disabled).toBe(false);
    typeAndSend("拆这个界面");
    await flush();
    expect(apiMocks.agentRunStart).toHaveBeenCalledTimes(1);
    expect((apiMocks.agentRunStart.mock.calls[0] as unknown[])[0]).toBe("scr_42");
  });

  it("agent 新建界面后（moved 事件）跟过去，并记住新界面上的这个会话", async () => {
    const moved = vi.fn();
    mount(null, moved);
    await flush();
    // 别的会话的 moved 不理
    act(() => sse.handler?.({ scope: "agent", screenId: "default", agentKind: "moved", commandId: "as_other", payload: '{"screenId":"scr_x"}' }));
    expect(moved).not.toHaveBeenCalled();
    act(() => sse.handler?.({ scope: "agent", screenId: "default", agentKind: "moved", commandId: "as_new", payload: '{"screenId":"scr_new"}' }));
    expect(moved).toHaveBeenCalledWith("scr_new");
    expect(loadLastAgentSessionId("scr_new")).toBe("as_new");
  });
});
