import { describe, expect, it } from "vitest";
import { splitStreamBlocks } from "./streamBlocks";

describe("splitStreamBlocks", () => {
  it("短文本不切，整段留在尾块", () => {
    expect(splitStreamBlocks("abc\ndef", 10)).toEqual({ frozen: [], tail: "abc\ndef" });
  });

  it("封块 + 尾块拼回原文，封块以换行结尾", () => {
    const text = Array.from({ length: 40 }, (_, i) => `第 ${i} 行的内容`).join("\n");
    const { frozen, tail } = splitStreamBlocks(text, 50);
    expect(frozen.length).toBeGreaterThan(1);
    expect(frozen.join("") + tail).toBe(text);
    for (const block of frozen) expect(block.endsWith("\n")).toBe(true);
  });

  it("超过阈值但后面没有换行时不硬切", () => {
    const text = "x".repeat(500);
    expect(splitStreamBlocks(text, 50)).toEqual({ frozen: [], tail: text });
  });

  it("文本追加后先前的封块逐字不变（流式刷新不触碰已封块）", () => {
    let text = "";
    let prior: string[] = [];
    for (let i = 0; i < 200; i += 1) {
      text += `思考片段 ${i}${i % 3 === 0 ? "\n" : "，"}`;
      const { frozen } = splitStreamBlocks(text, 60);
      expect(frozen.slice(0, prior.length)).toEqual(prior);
      prior = frozen;
    }
    expect(prior.length).toBeGreaterThan(3);
  });
});
