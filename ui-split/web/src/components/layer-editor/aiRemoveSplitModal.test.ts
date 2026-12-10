import { describe, it, expect } from "vitest";
import {
  composeCutoutPrompt,
  cutoutCatalog,
  cutoutCatalogError,
  cutoutCatalogReady,
  cutoutNearRemoveOf,
  cutoutPlaceholderRange,
  defaultCutoutPrompt,
  isCutoutComplete,
  isCutoutKeepShadow,
  recomposeCutoutPrompt,
  toggleCutoutComplete,
  toggleCutoutKeepShadow,
  unfilledCutoutPlaceholder,
  type CutoutPromptCatalog,
} from "../../image/cutoutPrompts";
import { resolveLayerUrl } from "./useEditorLoop";

// 词库数据单源在后端 config/cutout_prompt_presets.json（前端经 /api/cutout-prompts 装载）。
// 这里用同内容夹具测「拼装/解析」纯函数；数据正确性在 config 文件本身。
const CAT: CutoutPromptCatalog = {
  targets: [
    { id: "subject", label: "主体", hint: "", word: "主体", placeholder: false },
    { id: "character", label: "角色", hint: "", word: "XX角色", placeholder: true },
    { id: "icon", label: "图标", hint: "", word: "图标", placeholder: false },
    { id: "uiText", label: "UI 文字", hint: "", word: "UI文字", placeholder: false },
    { id: "exactText", label: "指定文字", hint: "", word: "xxxxxxx", placeholder: true },
  ],
  keepTail: "保持原有位置、比例、视角、颜色、材质和未遮挡细节不变，输出透明背景PNG。",
  completeBody: "移除背景和所有外部遮挡物，补全其被遮挡的部分并显示完整主体；",
  nearRemoveTemplate: "，移除{item}",
  keepShadowBody: "保留主体周围的投影、接触阴影和光影；",
};

const KEEP = CAT.keepTail;
const COMPLETE = CAT.completeBody;
const NEAR = (item: string) => CAT.nearRemoveTemplate.replace("{item}", item);
const SHADOW = CAT.keepShadowBody;

describe("抠图预制提示词（拼装/解析纯函数）", () => {
  it("默认提示词 = 主体 + 补全", () => {
    const def = defaultCutoutPrompt(CAT);
    expect(def).toBe(`抠出【主体】，${COMPLETE}${KEEP}`);
    expect(isCutoutComplete(def, CAT)).toBe(true);
  });

  it("未装载词库时 cutoutCatalog 明确抛错（不再返回内置镜像兜底）", () => {
    // 单源在后端 config（§13）：没装载就是这条链断了，绝不能用第二份词库让弹窗照常工作。
    // 本用例依赖「没有跑过 loadCutoutPrompts」——vitest 每个用例文件独立模块实例，这里天然满足。
    expect(() => cutoutCatalog()).toThrow();
    expect(cutoutCatalogReady()).toBe(false);
    expect(cutoutCatalogError()).toBeNull(); // 还没尝试过装载，不是"失败"
  });

  it("组合结果与用户原文五条逐字相等", () => {
    expect(composeCutoutPrompt("XX角色", { complete: false }, CAT)).toBe(`抠出【XX角色】；${KEEP}`);
    expect(composeCutoutPrompt("XX角色", { complete: true }, CAT)).toBe(`抠出【XX角色】，${COMPLETE}${KEEP}`);
    expect(composeCutoutPrompt("图标", { complete: true }, CAT)).toBe(`抠出【图标】，${COMPLETE}${KEEP}`);
    expect(composeCutoutPrompt("UI文字", { complete: true }, CAT)).toBe(`抠出【UI文字】，${COMPLETE}${KEEP}`);
    expect(composeCutoutPrompt("xxxxxxx", { complete: true }, CAT)).toBe(`抠出【xxxxxxx】，${COMPLETE}${KEEP}`);
  });

  it("②③连写与教程原文逐字相等（示例：吉他主体 + 黑色架子）", () => {
    const text = composeCutoutPrompt("吉他主体", { nearRemove: "黑色架子", complete: true }, CAT);
    expect(text).toBe(`抠出【吉他主体】，移除黑色架子，${COMPLETE}${KEEP}`);
  });

  it("四个槽位全开时按①②③④顺序串接，分号只在子句尾与固定后缀前", () => {
    expect(composeCutoutPrompt("主体", { nearRemove: "支架", complete: true, keepShadow: true }, CAT)).toBe(
      `抠出【主体】${NEAR("支架")}，${COMPLETE}${SHADOW}${KEEP}`,
    );
    expect(composeCutoutPrompt("主体", { complete: false, keepShadow: true }, CAT)).toBe(`抠出【主体】，${SHADOW}${KEEP}`);
    expect(composeCutoutPrompt("主体", { complete: false }, CAT)).toBe(`抠出【主体】；${KEEP}`);
  });

  it("对象表 id 不重复", () => {
    const ids = CAT.targets.map((t) => t.id);
    expect(new Set(ids).size).toBe(ids.length);
  });

  it("占位词没换掉时拦下，换掉后放行", () => {
    const text = composeCutoutPrompt("XX角色", { complete: true }, CAT);
    expect(unfilledCutoutPlaceholder(text, CAT)).toBe("XX角色");
    expect(unfilledCutoutPlaceholder(text.replace("XX角色", "红发女剑士"), CAT)).toBeNull();
    expect(unfilledCutoutPlaceholder(defaultCutoutPrompt(CAT), CAT)).toBeNull();
    expect(unfilledCutoutPlaceholder("", CAT)).toBeNull();
  });

  it("占位范围正好框住【】里的字，非占位词返回 null", () => {
    const text = composeCutoutPrompt("xxxxxxx", { complete: true }, CAT);
    const range = cutoutPlaceholderRange(text, CAT)!;
    expect(text.slice(range.start, range.end)).toBe("xxxxxxx");
    expect(cutoutPlaceholderRange(composeCutoutPrompt("图标", { complete: true }, CAT), CAT)).toBeNull();
  });

  it("切换补全复选框保留【】里用户换过的内容", () => {
    const edited = composeCutoutPrompt("红发女剑士", { complete: true }, CAT);
    const unchecked = toggleCutoutComplete(edited, false, "主体", CAT);
    expect(unchecked).toBe(`抠出【红发女剑士】；${KEEP}`);
    expect(toggleCutoutComplete(unchecked, true, "主体", CAT)).toBe(edited);
  });

  it("【】取不到时切换补全回落到给定的默认词", () => {
    expect(toggleCutoutComplete("随便写的一段", true, "主体", CAT)).toBe(defaultCutoutPrompt(CAT));
  });

  it("②贴身移除词解析：有②取到词，无②不把补全话术开头误当②", () => {
    expect(cutoutNearRemoveOf(composeCutoutPrompt("主体", { nearRemove: "黑色架子", complete: true }, CAT), CAT)).toBe("黑色架子");
    expect(cutoutNearRemoveOf(composeCutoutPrompt("主体", { nearRemove: "黑色架子", complete: false }, CAT), CAT)).toBe("黑色架子");
    expect(cutoutNearRemoveOf(defaultCutoutPrompt(CAT), CAT)).toBeNull();
    expect(cutoutNearRemoveOf(composeCutoutPrompt("主体", { complete: false }, CAT), CAT)).toBeNull();
  });

  it("②输入重拼：填词进子句、清空退回无②形态，其余槽位不丢", () => {
    const base = defaultCutoutPrompt(CAT);
    const withNear = recomposeCutoutPrompt(base, { nearRemove: "黑色架子" }, "主体", CAT);
    expect(withNear).toBe(`抠出【主体】${NEAR("黑色架子")}，${COMPLETE}${KEEP}`);
    expect(recomposeCutoutPrompt(withNear, { nearRemove: "" }, "主体", CAT)).toBe(base);
  });

  it("④保留阴影开关：勾上追加话术，取消后回到原形，与补全互不影响", () => {
    const base = composeCutoutPrompt("主体", { complete: true }, CAT);
    expect(isCutoutKeepShadow(base, CAT)).toBe(false);
    const on = toggleCutoutKeepShadow(base, true, "主体", CAT);
    expect(on).toBe(`抠出【主体】，${COMPLETE}${SHADOW}${KEEP}`);
    expect(isCutoutKeepShadow(on, CAT)).toBe(true);
    expect(toggleCutoutKeepShadow(on, false, "主体", CAT)).toBe(base);
    expect(isCutoutComplete(on, CAT)).toBe(true);
  });
});

describe("resolveLayerUrl", () => {
  it("leaves already resolvable URLs intact", () => {
    expect(resolveLayerUrl("blob:http://localhost/abc")).toBe("blob:http://localhost/abc");
    expect(resolveLayerUrl("data:image/png;base64,123")).toBe("data:image/png;base64,123");
    expect(resolveLayerUrl("/api/gen?id=foo")).toBe("/api/gen?id=foo");
    expect(resolveLayerUrl("https://example.com/test.png")).toBe("https://example.com/test.png");
  });

  it("resolves raw variantId into /api/gen URL", () => {
    const rawVariant = "奴可梦/img_N046_v2_gen-layer-1794324906933/ref_75f08c46db372568/v0.png";
    expect(resolveLayerUrl(rawVariant)).toBe(
      `/api/gen?id=${encodeURIComponent(rawVariant)}`
    );
  });

  it("resolves variantId with leading slash as-is (no project prefix in ui-split)", () => {
    const rawVariantWithoutProj = "/img_N046_v2_.gen-layer-1794324900933/ref_750dfc46db372565/v0";
    expect(resolveLayerUrl(rawVariantWithoutProj)).toBe(
      `/api/gen?id=${encodeURIComponent("img_N046_v2_.gen-layer-1794324900933/ref_750dfc46db372565/v0")}`
    );
  });
});
