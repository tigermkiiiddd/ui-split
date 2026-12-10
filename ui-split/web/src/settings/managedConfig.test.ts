import { afterEach, describe, expect, it, vi } from "vitest";
import {
  defaultTextValueOf,
  settingsGate,
  settingsSaveTargets,
  userPrefsBodyOfDefaultText,
} from "./managedConfig";

describe("设置页托管门控（A9）", () => {
  it("托管时官方配置收起，但 BYOK 恒可用（用户定案：只能关他们自己的 byok）", () => {
    const gate = settingsGate(true);
    expect(gate.providerEditable).toBe(false);
    // 官方配置焊死不等于访客不能用自己钥匙——这是访客出算力的唯一通道。
    expect(gate.keyEditable).toBe(true);
  });

  it("未托管时保持可编辑（本地版行为不变）", () => {
    const gate = settingsGate(false);
    expect(gate.providerEditable).toBe(true);
    expect(gate.keyEditable).toBe(true);
  });

  it("keyEditable 与 configManaged 无关（恒 true）", () => {
    expect(settingsGate(true).keyEditable).toBe(settingsGate(false).keyEditable);
  });

  it("托管保存只写用户偏好，不碰 providers.json", () => {
    expect(settingsSaveTargets(settingsGate(true))).toEqual(["userPrefs"]);
    expect(settingsSaveTargets(settingsGate(false))).toEqual(["providers", "userPrefs"]);
  });
});

describe("默认文本模型 ↔ 偏好报文（A10）", () => {
  it("选中的模型转成 defaults.text", () => {
    expect(userPrefsBodyOfDefaultText("opencode-zen::deepseek-v4.1-flash")).toEqual({
      defaults: { text: { providerId: "opencode-zen", modelId: "deepseek-v4.1-flash" } },
    });
  });

  it("未指定转成 text:null", () => {
    expect(userPrefsBodyOfDefaultText("")).toEqual({ defaults: { text: null } });
  });

  it("模型 id 里带 :: 也只按第一个分隔符切", () => {
    expect(userPrefsBodyOfDefaultText("p1::a::b").defaults.text).toEqual({ providerId: "p1", modelId: "a::b" });
  });

  it("格式不对直接报错，不静默吞", () => {
    expect(() => userPrefsBodyOfDefaultText("没有分隔符")).toThrow();
    expect(() => userPrefsBodyOfDefaultText("::m")).toThrow();
    expect(() => userPrefsBodyOfDefaultText("p::")).toThrow();
  });

  it("后端回来的 defaults 能还原成下拉值", () => {
    expect(defaultTextValueOf({ text: { providerId: "p1", modelId: "m1" } })).toBe("p1::m1");
    expect(defaultTextValueOf({ text: null })).toBe("");
    expect(defaultTextValueOf(null)).toBe("");
    expect(defaultTextValueOf(undefined)).toBe("");
  });
});

describe("GET /api/providers 声明托管状态", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.resetModules();
  });

  it("configManaged 原样进入缓存；缺省视为 false", async () => {
    const body = (managed: unknown) =>
      vi.fn(async () =>
        new Response(JSON.stringify({ providers: [], adapters: { image: [], imageTask: [], video: [], text: [] }, configManaged: managed }), {
          status: 200,
          headers: { "content-type": "application/json" },
        })
      );

    vi.stubGlobal("fetch", body(true));
    const { fetchProviders } = await import("../api");
    expect((await fetchProviders()).configManaged).toBe(true);

    vi.resetModules();
    vi.stubGlobal("fetch", body(undefined));
    const again = await import("../api");
    expect((await again.fetchProviders()).configManaged).toBe(false);
  });
});
