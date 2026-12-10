// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { SubagentSidebar, SubagentTranscript } from "./SubagentList";
import type { SubagentGroup, SubagentProgressItem } from "./subagentProgress";
import { applySubagentToken, clearSubagentStream } from "./subagentStream";

const item = (id: string, kind: string, text = id): SubagentProgressItem => ({ id, kind, text, step: null });

const group = (over: Partial<SubagentGroup> = {}): SubagentGroup => ({
  agentId: "sub_a",
  title: "叙事专家·第3集镜头表",
  status: "done",
  segments: [
    { segment: 1, status: "done", items: [item("i1", "start", "已派出"), item("i2", "tool", "read_node {}")] },
  ],
  itemCount: 2,
  toolCount: 1,
  lastReturn: null,
  lastAt: 1,
  ...over,
});

describe("SubagentSidebar", () => {
  let root: Root | null = null;
  let host: HTMLDivElement | null = null;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
  });

  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    host?.remove();
    host = null;
  });

  const render = async (over: {
    groups: SubagentGroup[];
    activeId: string | null;
    onSelect: (id: string | null) => void;
  }) => {
    await act(async () => {
      root!.render(
        createElement(SubagentSidebar, {
          groups: over.groups,
          activeId: over.activeId,
          onSelect: over.onSelect,
        })
      );
    });
  };

  it("渲染「主对话」+ 每位专家一行，带段数/条数/步数与状态徽标", async () => {
    await render({ groups: [group()], activeId: null, onSelect: () => {} });

    const rows = [...host!.querySelectorAll(".agent-subagent-row")];
    expect(rows.length).toBe(2);
    // 首行 = 主对话，且当前激活（主区显示对话）
    expect(rows[0]!.classList.contains("main")).toBe(true);
    expect(rows[0]!.classList.contains("active")).toBe(true);
    expect(rows[0]!.textContent).toContain("主对话");
    // 专家行：标题、段数/条数/步数、状态徽标
    expect(rows[1]!.textContent).toContain("叙事专家·第3集镜头表");
    expect(rows[1]!.textContent).toContain("1 段 · 2 条 · 1 步工具");
    expect(host!.querySelector(".agent-subagent-badge.done")!.textContent).toBe("已完成");
  });

  it("列表行预览最新返回正文", async () => {
    await render({
      groups: [group({ lastReturn: "共 12 镜，机位与光线基调已对齐上集结尾。" })],
      activeId: null,
      onSelect: () => {},
    });
    const preview = host!.querySelector(".agent-subagent-row-preview");
    expect(preview?.textContent).toBe("共 12 镜，机位与光线基调已对齐上集结尾。");

    // 还没有返回（刚派出）→ 不占位
    await render({ groups: [group({ lastReturn: null })], activeId: null, onSelect: () => {} });
    expect(host!.querySelector(".agent-subagent-row-preview")).toBeNull();
  });

  it("点专家行回调 agentId；点主对话回调 null", async () => {
    const selected: (string | null)[] = [];
    await render({ groups: [group()], activeId: null, onSelect: (id) => selected.push(id) });

    const rows = [...host!.querySelectorAll(".agent-subagent-row")] as HTMLButtonElement[];
    await act(async () => rows[1]!.click());
    await act(async () => rows[0]!.click());

    expect(selected).toEqual(["sub_a", null]);
  });

  it("选中态跟随 activeId（并发多专家各占一行，只有被选的激活）", async () => {
    const groups = [
      group({ agentId: "sub_x", title: "叙事专家·第3集", status: "running", itemCount: 3, toolCount: 1 }),
      group({ agentId: "sub_y", title: "叙事专家·第4集", status: "reported", itemCount: 2, toolCount: 0 }),
    ];
    await render({ groups, activeId: "sub_y", onSelect: () => {} });

    const rows = [...host!.querySelectorAll(".agent-subagent-row")];
    expect(rows.map((r) => r.classList.contains("active"))).toEqual([false, false, true]);
    // 主对话行不带状态徽标，专家行各带自己的
    expect(host!.querySelectorAll(".agent-subagent-badge").length).toBe(2);
    expect(host!.querySelectorAll(".agent-subagent-badge.reported").length).toBe(1);
  });
});

describe("SubagentTranscript", () => {
  let root: Root | null = null;
  let host: HTMLDivElement | null = null;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
  });

  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    host?.remove();
    host = null;
  });

  const render = async (g: SubagentGroup, live = false) => {
    await act(async () => {
      root!.render(createElement(SubagentTranscript, { group: g, live }));
    });
  };

  it("按段落分隔，说明文字走 thought 卡、其余走 step 卡（主 Agent 同套样式）", async () => {
    await render(
      group({
        segments: [
          {
            segment: 1,
            status: "reported",
            items: [item("i1", "start", "已派出"), item("i2", "narration", "先看画布有什么"), item("i3", "tool", "list_canvases {}"), item("i4", "report", "上报：要哪张画布")],
          },
          { segment: 2, status: "running", items: [item("i5", "start", "已派出")] },
        ],
      })
    );

    const segs = [...host!.querySelectorAll(".agent-subagent-segment")];
    expect(segs.length).toBe(2);
    expect(segs[0]!.querySelector(".agent-subagent-segline")!.textContent).toContain("第 1 段");
    expect(segs[0]!.querySelector(".agent-subagent-segline")!.textContent).toContain("已上报·等回复");
    expect(segs[1]!.querySelector(".agent-subagent-segline")!.textContent).toContain("第 2 段");
    // 说明文字 = thought 卡；开始/工具 = step 卡；上报正文 = 气泡（内容事件不进 step 卡）
    expect(segs[0]!.querySelectorAll(".agent-msg.thought").length).toBe(1);
    expect(segs[0]!.querySelector(".agent-msg.thought")!.textContent).toContain("先看画布有什么");
    expect(segs[0]!.querySelectorAll(".agent-msg.step").length).toBe(2);
    expect(segs[0]!.querySelectorAll(".agent-subagent-exchange").length).toBe(1);
    expect(segs[0]!.querySelector(".agent-subagent-exchange")!.textContent).toContain("上报：要哪张画布");
    // 头部：专家名 + 状态徽标
    expect(host!.querySelector(".agent-transcript-head")!.textContent).toContain("叙事专家·第3集镜头表");
  });

  it("进行中的专家在跑时显示工作指示，跑完不显示", async () => {
    await render(group({ status: "running" }), true);
    expect(host!.querySelector(".agent-subagent-live-hint")).not.toBeNull();

    await render(group({ status: "done" }), true);
    expect(host!.querySelector(".agent-subagent-live-hint")).toBeNull();
  });

  it("token 到达即刷新段尾流式卡：不靠落盘回源换 props，也不靠本页发起过 run（live=false）", async () => {
    vi.useFakeTimers();
    try {
      const running = group({
        agentId: "sub_stream",
        status: "running",
        segments: [{ segment: 1, status: "running", items: [item("i1", "in", "任务书")] }],
      });
      await render(running, false);
      expect(host!.querySelector(".agent-streaming")).toBeNull();

      const token = (contentDelta: string) =>
        applySubagentToken(JSON.stringify({ agentId: "sub_stream", segment: 1, step: 1, contentDelta }));
      await act(async () => {
        token("先看");
        vi.advanceTimersByTime(150);
      });
      expect(host!.querySelector(".agent-stream-text")!.textContent).toBe("先看");

      await act(async () => {
        token("画布");
        vi.advanceTimersByTime(150);
      });
      expect(host!.querySelector(".agent-stream-text")!.textContent).toBe("先看画布");
    } finally {
      clearSubagentStream("sub_stream");
      vi.useRealTimers();
    }
  });

  it("主 Agent 指令与子代理返回渲染成气泡（入站靠右、出站靠左，带角色标签）", async () => {
    await render(
      group({
        segments: [
          {
            segment: 1,
            status: "done",
            items: [
              item("i0", "in", "任务书：把第3集镜头表做一下。"),
              item("i1", "start", "已派出"),
              item("i2", "reply", "## 已完成\n\n共 12 镜，机位与光线基调已对齐上集结尾。"),
              item("i3", "done", "完成（第 1 段）"),
            ],
          },
        ],
      })
    );

    const exchanges = [...host!.querySelectorAll(".agent-subagent-exchange")];
    expect(exchanges.length).toBe(2);
    // 入站：靠右 + 用户气泡 + 「主 Agent 指令」标签
    expect(exchanges[0]!.classList.contains("in")).toBe(true);
    expect(exchanges[0]!.querySelector(".agent-msg.user")).not.toBeNull();
    expect(exchanges[0]!.querySelector(".agent-subagent-exchange-tag")!.textContent).toBe("主 Agent 指令");
    expect(exchanges[0]!.textContent).toContain("任务书：把第3集镜头表做一下。");
    // 出站：靠左 + bot 气泡 + 「交付」标签，且走 Markdown（标题渲染成 h2）
    expect(exchanges[1]!.classList.contains("out")).toBe(true);
    expect(exchanges[1]!.querySelector(".agent-msg.bot")).not.toBeNull();
    expect(exchanges[1]!.querySelector(".agent-subagent-exchange-tag")!.textContent).toBe("交付");
    expect(exchanges[1]!.querySelector("h2")?.textContent).toBe("已完成");
    // 状态行仍是 step 卡，不与气泡混
    expect(host!.querySelectorAll(".agent-msg.step").length).toBe(2);
  });

  it("上报正文渲染成气泡并带「上报」标签", async () => {
    await render(
      group({
        segments: [
          {
            segment: 1,
            status: "reported",
            items: [item("i1", "report", "上集停在小巷口，这一集开头用续接还是重新起镜？")],
          },
        ],
      })
    );
    const exchange = host!.querySelector(".agent-subagent-exchange")!;
    expect(exchange.querySelector(".agent-subagent-exchange-tag")!.textContent).toBe("上报");
    expect(exchange.querySelector(".agent-msg.bot")!.textContent).toContain("续接还是重新起镜");
  });
});
