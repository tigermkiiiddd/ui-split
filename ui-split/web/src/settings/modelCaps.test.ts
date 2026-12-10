import { describe, expect, it } from "vitest";
import { capsForPayload, defaultCaps, defaultKeyEnvVar } from "./modelCaps";

describe("defaultCaps", () => {
  it("returns type-specific defaults", () => {
    expect(defaultCaps("image").textToImage).toBe(true);
    expect(defaultCaps("video").aspects).toEqual(["16:9"]);
    expect(defaultCaps("text").vision).toBe(false);
    expect(defaultCaps("audio").tts).toBe(true);
  });
});

describe("capsForPayload", () => {
  it("keeps only image-relevant fields", () => {
    const out = capsForPayload({
      id: "m",
      displayName: "M",
      type: "image",
      adapter: "mock",
      capabilities: {
        textToImage: true,
        singleRef: true,
        multiRef: true,
        maxRefs: 4,
        aspects: ["1:1"],
        maxCandidates: 2,
        sizeOptions: ["1k"],
        vision: true,
        tts: true,
      },
    });
    // 只断言「该保留的都在、该丢的都没了」：capsForPayload 还负责一批设置页无控件、
    // 但保存时不得丢的字段原样往返（尺寸意图约束、传输声明等），严格全等会被这些合法往返字段打红。
    expect(out).toMatchObject({
      textToImage: true,
      singleRef: true,
      multiRef: true,
      maxRefs: 4,
      aspects: ["1:1"],
      maxCandidates: 2,
      sizeOptions: ["1k"],
      supportsExplicitSize: false,
      qualityOptions: [],
      variantOptions: [],
    });
    // 非 image 字段不得混进 image 能力（vision/tts 属 text/audio）。
    expect(out).not.toHaveProperty("vision");
    expect(out).not.toHaveProperty("tts");
  });

  it("keeps only audio-relevant fields", () => {
    const out = capsForPayload({
      id: "a",
      displayName: "A",
      type: "audio",
      adapter: "mock",
      capabilities: { tts: true, music: false, voices: ["child"], durationsSec: [5], textToImage: true },
    });
    expect(out).toEqual({ tts: true, music: false, voices: ["child"], durationsSec: [5] });
  });
});

describe("defaultKeyEnvVar", () => {
  it("uppercases and sanitizes provider id", () => {
    expect(defaultKeyEnvVar("my-prov!")).toBe("SPRITE_PIPELINE_KEY_MY_PROV_");
  });
});
