import { describe, expect, it } from "vitest";
import type { AgentChatMessage } from "../../api";
import { lastThinkingMessageId } from "./agentThinking";

/**
 * 思考卡默认展开规则：只有最新一条带思考的消息默认展开，更早的在挂载时收起。
 * 这是长会话 DOM 体量的主要闸门（1035 条会话实测 147 万字符思考正文）。
 */

const msg = (id: string, role: string, thinking?: string | null): AgentChatMessage =>
  ({ id, role, text: "", thinking: thinking ?? null, createdAt: 0 }) as AgentChatMessage;

describe("思考卡默认展开规则", () => {
  it("取最后一条带思考的消息（assistant / thought 都算）", () => {
    const list = [
      msg("u1", "user"),
      msg("t1", "thought", "第一段思考"),
      msg("a1", "assistant", "第二段思考"),
      msg("u2", "user"),
    ];
    expect(lastThinkingMessageId(list)).toBe("a1");
  });

  it("末尾的 step / user 卡不算（它们没有思考正文）", () => {
    const list = [msg("t1", "thought", "思考"), msg("s1", "step"), msg("u9", "user")];
    expect(lastThinkingMessageId(list)).toBe("t1");
  });

  it("thinking 为空串的不算（空思考不占位也不该被当成最新）", () => {
    const list = [msg("t1", "thought", "有内容"), msg("t2", "thought", ""), msg("t3", "thought", null)];
    expect(lastThinkingMessageId(list)).toBe("t1");
  });

  it("没有任何思考 → null（面板据此不显示「隐藏思考」开关）", () => {
    expect(lastThinkingMessageId([msg("u1", "user"), msg("s1", "step")])).toBeNull();
    expect(lastThinkingMessageId([])).toBeNull();
  });

  it("最新一条是压缩卡/ask 卡也不影响：仍取最后一条带思考的", () => {
    const compaction = { id: "c1", role: "compaction", text: "摘要", createdAt: 0 } as AgentChatMessage;
    const list = [msg("t1", "thought", "早思考"), msg("t2", "thought", "晚思考"), compaction];
    expect(lastThinkingMessageId(list)).toBe("t2");
  });
});
