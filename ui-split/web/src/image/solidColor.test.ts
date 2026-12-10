import { describe, expect, it } from "vitest";
import { normalizeSolidColor, solidPixelSize } from "./solidColor";

describe("solidPixelSize", () => {
  it("16:9 → 长边 1920 的横版", () => {
    expect(solidPixelSize("16:9", 1920)).toEqual({ width: 1920, height: 1080 });
  });

  it("9:16 → 长边 1920 的竖版", () => {
    expect(solidPixelSize("9:16", 1920)).toEqual({ width: 1080, height: 1920 });
  });

  it("1:1 → 正方形", () => {
    expect(solidPixelSize("1:1", 1920)).toEqual({ width: 1920, height: 1920 });
  });

  it("缺省比例按 1:1", () => {
    expect(solidPixelSize(undefined, 1024)).toEqual({ width: 1024, height: 1024 });
  });
});

describe("normalizeSolidColor", () => {
  it("接受六位 hex 并小写化", () => {
    expect(normalizeSolidColor("#A1B2C3")).toBe("#a1b2c3");
  });

  it("三位 hex 展开", () => {
    expect(normalizeSolidColor("#abc")).toBe("#aabbcc");
  });

  it("非法回落默认", () => {
    expect(normalizeSolidColor("red", "#ffffff")).toBe("#ffffff");
    expect(normalizeSolidColor("", "#000000")).toBe("#000000");
  });
});
