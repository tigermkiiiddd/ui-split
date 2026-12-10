import { describe, expect, it } from "vitest";
import type { AgentChatMessage } from "../../api";
import { activeAgentAskMessageId, buildAgentAskAnswer } from "./AgentAskPanel";

const msg = (id: string, role: string, ask = false): AgentChatMessage => ({
  id,
  role,
  text: id,
  createdAt: 1,
  ...(ask
    ? {
        ask: {
          questions: [
            { question: "内容任务是什么？", options: [{ label: "展示体验" }, { label: "因果故事" }] },
            { question: "主要推进引擎？", options: [{ label: "规则揭示" }, { label: "因果升级" }] },
          ],
        },
      }
    : {}),
});

describe("AgentAskPanel helpers", () => {
  it("keeps only the latest unanswered ask active", () => {
    expect(activeAgentAskMessageId([msg("u1", "user"), msg("a1", "assistant", true)])).toBe("a1");
    expect(activeAgentAskMessageId([msg("u1", "user"), msg("a1", "assistant", true), msg("u2", "user")])).toBeNull();
    expect(
      activeAgentAskMessageId([
        msg("u1", "user"),
        msg("a1", "assistant", true),
        msg("u2", "user"),
        msg("a2", "assistant", true),
      ])
    ).toBe("a2");
  });

  it("serializes every answer into one explicit user turn", () => {
    const ask = msg("a1", "assistant", true).ask!;
    expect(buildAgentAskAnswer(ask, ["展示体验", "自定义：边界逐步推进"])).toBe(
      "我对这组问题的回答：\n1. 内容任务是什么？\n答：展示体验\n2. 主要推进引擎？\n答：自定义：边界逐步推进"
    );
  });
});
