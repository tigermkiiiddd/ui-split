// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UiSplitElementView, UiSplitJobView } from "../useUiSplitJob";
import { mountPlugin, type MountedPlugin } from "./pluginTestKit";
import { shouldRevealSplitBoxes, uiSplitExpandPreviewOf, useUiSplitPlugin } from "./uiSplit";

function makeElement(id = "e01", name = "开始按钮"): UiSplitElementView {
  return {
    id,
    name,
    category: "button",
    bbox: { x: 100, y: 80, w: 200, h: 60 },
    z: 10,
    state: "todo",
    extractable: true,
    liveState: "todo",
    blockedBy: [],
    attempts: [],
    erasedBy: [],
    refVariantId: null,
  };
}

function makeJob(overrides: Partial<UiSplitJobView> = {}): UiSplitJobView {
  const elements = overrides.elements ?? [makeElement()];
  return {
    jobId: "uis_1",
    screenId: "scr_1",
    status: "running",
    stage: "list",
    stagesDone: [],
    route: { start: "existing" },
    source: { variantId: "v0", width: 1280, height: 720 },
    backgroundVariantId: null,
    counts: { total: elements.length, done: 0, abandoned: 0, todo: elements.length, inFlight: 0 },
    elements,
    log: [],
    workingBaseRestoredAt: null,
    ...overrides,
  };
}

type UiSplitPluginKeys = Parameters<typeof useUiSplitPlugin>[0];

function pluginKeys(overrides: Partial<UiSplitPluginKeys> = {}): UiSplitPluginKeys {
  return {
    screenId: "scr_1",
    job: makeJob(),
    running: true,
    showBoxes: true,
    stop: vi.fn(),
    selectedElementId: null,
    onPickElement: vi.fn(),
    candidates: [],
    showCandidates: true,
    moveBox: vi.fn(() => Promise.resolve()),
    record: vi.fn(),
    ...overrides,
  };
}

describe("useUiSplitPlugin（拆层框第一时间显示 + 可手动隐藏）", () => {
  let mounted: MountedPlugin<UiSplitPluginKeys> | null = null;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  });

  afterEach(() => {
    mounted?.unmount();
    mounted = null;
  });

  it("只要作业里写进了 split 框，默认立刻登记并渲染 uiSplitBoxes 叠加层（不依赖阶段或运行态）", () => {
    mounted = mountPlugin(useUiSplitPlugin, pluginKeys({ job: makeJob({ stage: "list", status: "running" }), showBoxes: true }));
    const overlay = mounted.overlays().find((o) => o.id === "uiSplitBoxes");
    expect(overlay).toBeDefined();

    const host = document.createElement("div");
    document.body.appendChild(host);
    const root = createRoot(host);
    act(() => {
      root.render(createElement("div", null, overlay!.render({ toScreen: (x, y) => ({ x, y }), zoom: 1 })));
    });
    expect(host.querySelectorAll('div[role="button"]')).toHaveLength(1);
    expect(host.textContent).toContain("e01 开始按钮");
    act(() => root.unmount());
    host.remove();
  });

  it("用户主动关掉显隐开关（showBoxes=false）时隐藏 uiSplitBoxes 叠加层", () => {
    mounted = mountPlugin(useUiSplitPlugin, pluginKeys({ showBoxes: false }));
    expect(mounted.overlays().find((o) => o.id === "uiSplitBoxes")).toBeUndefined();
  });
});

describe("shouldRevealSplitBoxes（首次写入 split 框自动显出，不抢回用户后续手动隐藏）", () => {
  it("同作业从 0 个框变成 >0 个框（如 Agent 刚调 ui_split_plan）→ 立刻显出", () => {
    expect(shouldRevealSplitBoxes({ jobId: "uis_1", count: 0 }, { jobId: "uis_1", count: 3 })).toBe(true);
  });

  it("新作业带着框进来（切换/重开作业）→ 立刻显出", () => {
    expect(shouldRevealSplitBoxes({ jobId: null, count: 0 }, { jobId: "uis_1", count: 5 })).toBe(true);
    expect(shouldRevealSplitBoxes({ jobId: "uis_1", count: 5 }, { jobId: "uis_2", count: 2 })).toBe(true);
  });

  it("同作业已有框后的增量更新（用户可能已手动关掉显隐）→ 不强行弹回显示", () => {
    expect(shouldRevealSplitBoxes({ jobId: "uis_1", count: 3 }, { jobId: "uis_1", count: 4 })).toBe(false);
    expect(shouldRevealSplitBoxes({ jobId: "uis_1", count: 3 }, { jobId: "uis_1", count: 3 })).toBe(false);
  });

  it("没有框（count=0）时不触发", () => {
    expect(shouldRevealSplitBoxes({ jobId: null, count: 0 }, { jobId: "uis_1", count: 0 })).toBe(false);
  });
});

describe("uiSplitExpandPreviewOf（扩图/外扩虚线预览框与拆层框显隐联动）", () => {
  const job = makeJob({ elements: [makeElement("e01", "按钮")] });
  const expand = { elementId: "e01", removeExpand: 1.2, cutoutExpand: 1.4 };

  it("showBoxes=true 时返回移除与抠图两条外扩虚线预览框", () => {
    const items = uiSplitExpandPreviewOf(job, expand, true);
    expect(items).not.toBeNull();
    expect(items).toHaveLength(2);
    expect(items![0].rect.w).toBeGreaterThan(200);
    expect(items![1].rect.w).toBeGreaterThan(items![0].rect.w);
  });

  it("用户关掉 bbox 框显隐按钮（showBoxes=false）时，扩图预览区必须一并隐藏（返回 null）", () => {
    expect(uiSplitExpandPreviewOf(job, expand, false)).toBeNull();
  });

  it("无作业或无外扩上报时返回 null", () => {
    expect(uiSplitExpandPreviewOf(null, expand, true)).toBeNull();
    expect(uiSplitExpandPreviewOf(job, null, true)).toBeNull();
  });
});
