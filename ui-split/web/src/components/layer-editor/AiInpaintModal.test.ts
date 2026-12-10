import { describe, expect, it } from "vitest";
import { canSubmitInpaint } from "./AiInpaintModal";

describe("canSubmitInpaint", () => {
  it("提示词必填的模型：空提示词禁止提交", () => {
    expect(canSubmitInpaint({ prompt: "", promptOptional: false, loading: false })).toBe(false);
    expect(canSubmitInpaint({ prompt: "   ", promptOptional: false, loading: false })).toBe(false);
  });

  it("提示词必填的模型：有内容才能提交", () => {
    expect(canSubmitInpaint({ prompt: "红色屋顶", promptOptional: false, loading: false })).toBe(true);
  });

  it("提示词可留空的模型：空提示词也能提交", () => {
    expect(canSubmitInpaint({ prompt: "", promptOptional: true, loading: false })).toBe(true);
  });

  it("处理中一律禁止提交", () => {
    expect(canSubmitInpaint({ prompt: "红色屋顶", promptOptional: true, loading: true })).toBe(false);
  });
});
