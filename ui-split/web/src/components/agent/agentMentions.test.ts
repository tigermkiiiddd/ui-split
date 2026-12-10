import { describe, expect, it } from "vitest";
import { activeAgentMentions, agentMentionMarkdown } from "./agentMentions";

describe("agent 节点引用", () => {
  const mentions = [
    { nodeId: "short", label: "角色" },
    { nodeId: "long", label: "角色设定" },
  ];

  it("按所选节点身份保留引用，不把长标题误认成短标题", () => {
    expect(activeAgentMentions("看看 @角色设定", mentions)).toEqual([
      { nodeId: "long", label: "角色设定" },
    ]);
  });

  it("把消息里的节点引用转成专用链接，供消息气泡渲染胶囊", () => {
    expect(agentMentionMarkdown("看看 @角色设定，再对比 @角色。", mentions)).toBe(
      "看看 [@角色设定](#agent-node-long)，再对比 [@角色](#agent-node-short)。"
    );
  });
});
