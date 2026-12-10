import { describe, expect, it } from "vitest";
import { LAYER_EDITOR } from "../../config/settings";
import { draftToPx } from "../../image/imageSize";

/**
 * 尺寸对话框的草稿校验（画布大小 / 图像大小共用 draftToPx）。
 * 回归点：旧顶栏输入框逐键夹取到下限 16，敲 "1024" 时第一个字符 "1" 就被顶回 16，无法输入。
 * 草稿文本允许中间态（比如 "1" 不合法但不会被改写），只在确定时校验。
 */
const MIN = LAYER_EDITOR.minCanvasSidePx;
const MAX = LAYER_EDITOR.maxCanvasSidePx;

describe("draftToPx（像素模式）", () => {
  it("合法整数在界面范围内 → 原值", () => {
    expect(draftToPx("1024", "px", 100, MIN, MAX)).toBe(1024);
    expect(draftToPx(" 64 ", "px", 100, MIN, MAX)).toBe(64);
  });

  it("中间态（低于下限）判为不合法，但不改写草稿——用户还能继续敲", () => {
    expect(draftToPx("1", "px", 100, MIN, MAX)).toBeNull();
    expect(draftToPx(String(MIN - 1), "px", 100, MIN, MAX)).toBeNull();
    expect(draftToPx(String(MIN), "px", 100, MIN, MAX)).toBe(MIN);
  });

  it("超过上限、小数、空串、非数字都不合法", () => {
    expect(draftToPx(String(MAX + 1), "px", 100, MIN, MAX)).toBeNull();
    expect(draftToPx("12.5", "px", 100, MIN, MAX)).toBeNull();
    expect(draftToPx("", "px", 100, MIN, MAX)).toBeNull();
    expect(draftToPx("abc", "px", 100, MIN, MAX)).toBeNull();
  });
});

describe("draftToPx（百分比模式）", () => {
  it("100% = 不变，200% = 两倍（相对当前画布尺寸）", () => {
    expect(draftToPx("100", "percent", 512, MIN, MAX)).toBe(512);
    expect(draftToPx("200", "percent", 512, MIN, MAX)).toBe(1024);
  });

  it("结果取整到整数像素（奇数尺寸 50% = 四舍五入）", () => {
    expect(draftToPx("50", "percent", 1025, MIN, MAX)).toBe(513);
    expect(draftToPx("33.3", "percent", 100, MIN, MAX)).toBe(33);
  });

  it("换算后仍受下限/上限约束（小数百分比也可以）", () => {
    expect(draftToPx("10", "percent", 100, MIN, MAX)).toBeNull(); // 10px < 下限
    expect(draftToPx("0", "percent", 100, MIN, MAX)).toBeNull();
    expect(draftToPx("-5", "percent", 100, MIN, MAX)).toBeNull();
    expect(draftToPx("1000", "percent", 100, MIN, MAX)).toBe(1000); // 1000% of 100 = 1000，仍在上限内
    expect(draftToPx("100000", "percent", 100, MIN, MAX)).toBeNull(); // 超上限
  });
});
