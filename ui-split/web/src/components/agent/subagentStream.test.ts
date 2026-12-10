import { beforeEach, describe, expect, it, vi } from "vitest";
import { subagentItemsStatus, type SubagentGroup } from "./subagentProgress";
import {
  applySubagentToken,
  clearSubagentStream,
  subagentLiveTail,
  subagentStreamOf,
  subagentStreamSnapshot,
} from "./subagentStream";

/**
 * 子代理流式仓的行为锁：增量累加、按 (agentId, 段落) 分槽、步号前进换槽、reset 清空、段落结束清槽。
 * flush 是 100ms 定时器——用假定时器推进后读快照。
 */
const payload = (o: object) => JSON.stringify(o);
const read = (agentId: string, segment: number) => subagentStreamOf(subagentStreamSnapshot(), agentId, segment);
const tick = () => vi.advanceTimersByTime(150);

describe("subagentStream", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    // 每个用例前清掉可能残留的槽（模块级单例）
    clearSubagentStream("sub_a");
    clearSubagentStream("sub_b");
    vi.advanceTimersByTime(150);
  });

  it("同一 (专家,段落,步) 内累加增量（正文与思考分路）", () => {
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 2, contentDelta: "先看" }));
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 2, reasoningDelta: "核对中" }));
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 2, contentDelta: "画布。" }));
    tick();

    expect(read("sub_a", 1)).toMatchObject({ step: 2, text: "先看画布。", thinking: "核对中" });
  });

  it("不同专家 / 不同段落各占一槽，互不串写", () => {
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 1, contentDelta: "A1" }));
    applySubagentToken(payload({ agentId: "sub_a", segment: 2, step: 1, contentDelta: "A2" }));
    applySubagentToken(payload({ agentId: "sub_b", segment: 1, step: 1, contentDelta: "B1" }));
    tick();

    expect(read("sub_a", 1)?.text).toBe("A1");
    expect(read("sub_a", 2)?.text).toBe("A2");
    expect(read("sub_b", 1)?.text).toBe("B1");
  });

  it("步号前进 = 换槽（上一轮的流式内容已由落盘条目接替，不再累积）", () => {
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 1, contentDelta: "第一步说明" }));
    tick();
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 2, contentDelta: "第二步" }));
    tick();

    expect(read("sub_a", 1)).toMatchObject({ step: 2, text: "第二步" });
  });

  it("resetStream 清空该槽重计", () => {
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 3, contentDelta: "半截内容" }));
    tick();
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 3, resetStream: true, notice: "重试中" }));
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 3, contentDelta: "重发后的完整内容" }));
    tick();

    expect(read("sub_a", 1)).toMatchObject({ step: 3, text: "重发后的完整内容", notice: "重试中" });
  });

  it("段落结束清槽；只清指定专家", () => {
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 1, contentDelta: "A" }));
    applySubagentToken(payload({ agentId: "sub_b", segment: 1, step: 1, contentDelta: "B" }));
    tick();
    clearSubagentStream("sub_a");
    tick();

    expect(read("sub_a", 1)).toBeNull();
    expect(read("sub_b", 1)?.text).toBe("B");
  });

  it("每次变更快照换引用（useSyncExternalStore 按引用比较，不换=流式卡不重渲染）", () => {
    const before = subagentStreamSnapshot();
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 1, contentDelta: "A" }));
    tick();
    const streamed = subagentStreamSnapshot();
    expect(streamed).not.toBe(before);

    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 1, contentDelta: "B" }));
    tick();
    const grown = subagentStreamSnapshot();
    expect(grown).not.toBe(streamed);

    clearSubagentStream("sub_a");
    expect(subagentStreamSnapshot()).not.toBe(grown);
  });

  it("段尾流式卡：最新段进行中且该步未落盘才挂；落盘接替或段落终结即让位", () => {
    const group = (items: { kind: string; step: number | null }[]): SubagentGroup => {
      const mapped = items.map((item, i) => ({ id: `m${i}`, text: "", ...item }));
      const status = subagentItemsStatus(mapped);
      return {
        agentId: "sub_a",
        title: "",
        status,
        segments: [{ segment: 1, status, items: mapped }],
        itemCount: mapped.length,
        toolCount: 0,
        lastReturn: null,
        lastAt: 0,
      };
    };
    applySubagentToken(payload({ agentId: "sub_a", segment: 1, step: 2, reasoningDelta: "想第二步" }));
    tick();
    const stream = subagentStreamSnapshot();

    // 第 1 步已落盘、第 2 步在流：挂流式卡
    expect(subagentLiveTail(stream, group([{ kind: "in", step: null }, { kind: "tool", step: 1 }]))?.thinking).toBe("想第二步");
    // 第 2 步的工具条目落盘：流式内容作废
    expect(subagentLiveTail(stream, group([{ kind: "in", step: null }, { kind: "tool", step: 2 }]))).toBeNull();
    // 段落已终结（交付）：不挂
    expect(subagentLiveTail(stream, group([{ kind: "in", step: null }, { kind: "done", step: null }]))).toBeNull();
  });

  it("无 agentId / 坏 JSON 的负载被丢弃，不炸不改槽", () => {
    applySubagentToken("not json");
    applySubagentToken(payload({ segment: 1, step: 1, contentDelta: "无主" }));
    applySubagentToken(null);
    tick();

    expect(read("sub_a", 1)).toBeNull();
  });
});
