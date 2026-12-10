import { describe, expect, it } from "vitest";
import type { AgentChatMessage } from "../../api";
import { collectSubagents, subagentItemsStatus, type SubagentProgressItem } from "./subagentProgress";

const sub = (
  id: string,
  agentId: string,
  segment: number,
  kind: string,
  text = id,
  title = "叙事专家·草图",
  createdAt = 1
): AgentChatMessage => ({
  id,
  role: "subagent",
  text,
  createdAt,
  subagent: { agentId, title, segment, kind },
});

const plain = (id: string, role: string, text = id): AgentChatMessage => ({ id, role, text, createdAt: 1 });

describe("subagentProgress grouping", () => {
  it("groups one agent's progress by segment, segments ascending", () => {
    const messages = [
      plain("u1", "user"),
      sub("s1", "sub_a", 1, "start"),
      sub("s2", "sub_a", 1, "tool", "list_canvases {}"),
      sub("s3", "sub_a", 1, "done", "完成（第 1 段）"),
      plain("t1", "thought"),
      sub("s4", "sub_a", 2, "start"),
      sub("s5", "sub_a", 2, "tool", "read_node"),
    ];

    const groups = collectSubagents(messages);

    expect(groups.length).toBe(1);
    const agent = groups[0]!;
    expect(agent.agentId).toBe("sub_a");
    expect(agent.title).toBe("叙事专家·草图");
    expect(agent.segments.map((s) => s.segment)).toEqual([1, 2]);
    expect(agent.segments[0]!.items.map((i) => i.id)).toEqual(["s1", "s2", "s3"]);
    expect(agent.segments[0]!.status).toBe("done");
    expect(agent.segments[1]!.status).toBe("running");
    expect(agent.status).toBe("running"); // 最新段落的状态
    expect(agent.itemCount).toBe(5);
    expect(agent.toolCount).toBe(2); // 只有 tool 条目计数（含第 2 段的 read_node）
  });

  it("keeps concurrent same-type experts as separate rows, most recent first", () => {
    const messages = [
      sub("a1", "sub_x", 1, "start", "已派出", "叙事专家·第3集", 100),
      sub("a2", "sub_x", 1, "done", "完成（第 1 段）", "叙事专家·第3集", 110),
      sub("b1", "sub_y", 1, "start", "已派出", "叙事专家·第4集", 120),
    ];

    const groups = collectSubagents(messages);

    expect(groups.map((g) => g.agentId)).toEqual(["sub_y", "sub_x"]);
    expect(groups[1]!.title).toBe("叙事专家·第3集");
    expect(groups[1]!.status).toBe("done");
    expect(groups[0]!.status).toBe("running");
  });

  it("ignores non-subagent messages", () => {
    const groups = collectSubagents([
      plain("u1", "user"),
      plain("s1", "step", "⚙ 主 agent 工具行"),
      plain("t1", "thought"),
    ]);
    expect(groups.length).toBe(0);
  });

  it("tracks the latest return text (reply/report) for the row preview", () => {
    const groups = collectSubagents([
      sub("i1", "sub_a", 1, "in", "任务书：做镜头表"),
      sub("i2", "sub_a", 1, "reply", "第一段交付正文"),
      sub("i3", "sub_a", 1, "done", "完成（第 1 段）"),
      sub("i4", "sub_a", 2, "report", "第二段的上报正文"),
    ]);
    expect(groups[0]!.lastReturn).toBe("第二段的上报正文");

    // 还没有任何返回 → null（列表行不占位）
    expect(collectSubagents([sub("x", "sub_b", 1, "start", "已派出")])[0]!.lastReturn).toBeNull();
  });

  it("falls back to segment 1 for legacy entries without a segment number", () => {
    const messages = [
      { id: "x1", role: "subagent", text: "已派出", createdAt: 1, subagent: { agentId: "sub_z", title: "通用专家", segment: 0, kind: "start" } },
    ];
    const groups = collectSubagents(messages);
    expect(groups[0]!.segments.map((s) => s.segment)).toEqual([1]);
  });

  it("derives status from the last terminal item", () => {
    const item = (kind: string): SubagentProgressItem => ({ id: kind, kind, text: kind, step: null });
    expect(subagentItemsStatus([])).toBe("running");
    expect(subagentItemsStatus([item("start"), item("tool")])).toBe("running");
    expect(subagentItemsStatus([item("start"), item("queue")])).toBe("queued");
    expect(subagentItemsStatus([item("tool"), item("report")])).toBe("reported");
    expect(subagentItemsStatus([item("report"), item("tool")])).toBe("reported");
    expect(subagentItemsStatus([item("interrupted")])).toBe("interrupted");
    expect(subagentItemsStatus([item("error")])).toBe("error");
    expect(subagentItemsStatus([item("cancelled")])).toBe("cancelled");
    expect(subagentItemsStatus([item("done")])).toBe("done");
  });
});
