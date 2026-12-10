import { describe, expect, it } from "vitest";
import type { UiSplitAttemptView, UiSplitElementView } from "../../useUiSplitJob";
import {
  ATTEMPT_STATE,
  attemptTone,
  countVisuals,
  cropBackgroundStyle,
  elementVisual,
  erasedNote,
  filterElements,
  isTextElement,
  jobStatusInfo,
  latestCutoutAttempt,
  paddedCropRect,
  refCropVariantId,
  ringArcs,
  routeInfo,
  sortTopFirst,
  stageStatus,
  staleNote,
  variantImageUrl,
  visualTone,
} from "./uiSplitViewModel";

function attempt(over: Partial<UiSplitAttemptView> = {}): UiSplitAttemptView {
  return {
    seq: 1,
    op: "extract",
    taskId: "t1",
    variantId: null,
    removalVariantId: null,
    sourceVariantId: null,
    state: ATTEMPT_STATE.waiting,
    cutoutPrompt: null,
    removePrompt: null,
    placeRect: null,
    ...over,
  };
}

function element(over: Partial<UiSplitElementView> = {}): UiSplitElementView {
  return {
    id: "e01",
    name: "双剑",
    category: "icon",
    bbox: { x: 0, y: 0, w: 10, h: 10 },
    z: 1,
    state: "todo",
    extractable: true,
    liveState: "todo",
    accepted: null,
    abandonReason: null,
    blockedBy: [],
    attempts: [],
    erasedBy: [],
    refVariantId: null,
    ...over,
  };
}

describe("elementVisual 元素图形态", () => {
  it("后端 liveState 决定完成/放弃/在抠", () => {
    expect(elementVisual(element({ state: "done", liveState: "done" }))).toBe("done");
    expect(elementVisual(element({ state: "abandoned", liveState: "abandoned" }))).toBe("abandoned");
    expect(elementVisual(element({ liveState: "running" }))).toBe("running");
  });

  it("未做且最近尝试是待判断 = 等判断（优先于被压着）", () => {
    const e = element({ attempts: [attempt({ state: ATTEMPT_STATE.waiting })], blockedBy: ["e09"] });
    expect(elementVisual(e)).toBe("wait");
  });

  it("未做、blockedBy 非空 = 被压着；没有任何尝试 = 未做", () => {
    expect(elementVisual(element({ blockedBy: ["e09"] }))).toBe("locked");
    expect(elementVisual(element())).toBe("todo");
  });

  it("最近尝试已被替换/失败时不算待判断", () => {
    const e = element({ attempts: [attempt({ state: ATTEMPT_STATE.replaced })] });
    expect(elementVisual(e)).toBe("todo");
  });

  it("每个图形态对应一档色调，countVisuals 逐个计数", () => {
    expect(visualTone("done")).toBe("ok");
    expect(visualTone("wait")).toBe("wait");
    expect(visualTone("running")).toBe("run");
    expect(visualTone("abandoned")).toBe("bad");
    expect(visualTone("stale")).toBe("bad");
    expect(visualTone("locked")).toBe("lock");
    expect(visualTone("todo")).toBe("idle");
    const counts = countVisuals([
      element({ state: "done", liveState: "done" }),
      element({ attempts: [attempt()] }),
      element({ liveState: "running" }),
      element(),
    ]);
    expect(counts).toEqual({ done: 1, wait: 1, running: 1, abandoned: 0, locked: 0, todo: 1, stale: 0 });
  });

  it("改框作废：已采用的落层作废优先于完成，最近尝试「已失效」也算（后端 StaleReason 现算）", () => {
    const doneButStale = element({ state: "done", liveState: "done", staleAcceptedReason: "框 1,2,3x4 → 5,6,7x8" });
    expect(elementVisual(doneButStale)).toBe("stale");
    expect(staleNote(doneButStale)).toContain("框 1,2,3x4");
    const pendingStale = element({ attempts: [attempt({ state: ATTEMPT_STATE.stale, staleReason: "旧框" })] });
    expect(elementVisual(pendingStale)).toBe("stale");
    // 放弃的元素不再要求重抠；没作废的完成态照旧
    expect(elementVisual(element({ state: "abandoned", liveState: "abandoned", staleAcceptedReason: "旧框" }))).toBe(
      "abandoned"
    );
    expect(elementVisual(element({ state: "done", liveState: "done" }))).toBe("done");
    expect(staleNote(element())).toBeNull();
  });
});

describe("attemptTone 尝试小圆点颜色", () => {
  it("按后端派生枚举映射，未知枚举落灰", () => {
    expect(attemptTone(ATTEMPT_STATE.running)).toBe("run");
    expect(attemptTone(ATTEMPT_STATE.adopted)).toBe("ok");
    expect(attemptTone(ATTEMPT_STATE.waiting)).toBe("wait");
    expect(attemptTone(ATTEMPT_STATE.failed)).toBe("bad");
    expect(attemptTone(ATTEMPT_STATE.stale)).toBe("bad");
    expect(attemptTone(ATTEMPT_STATE.replaced)).toBe("idle");
    expect(attemptTone(ATTEMPT_STATE.rejected)).toBe("idle");
    expect(attemptTone("乱码")).toBe("idle");
  });

  it("latestCutoutAttempt 取最近一次有抠图产物的尝试", () => {
    const a1 = attempt({ seq: 1, variantId: "v1" });
    const a2 = attempt({ seq: 2, variantId: null, state: ATTEMPT_STATE.failed });
    expect(latestCutoutAttempt([a1, a2])?.seq).toBe(1);
    expect(latestCutoutAttempt([a2])).toBeNull();
  });
});

describe("阶段条", () => {
  it("已完成 / 当前 / 未到 三态按 stagesDone 与 stage 推导", () => {
    const done = ["list", "omission_check", "align", "layering"];
    expect(stageStatus("cutout", done, "list")).toBe("done");
    expect(stageStatus("cutout", done, "cutout")).toBe("current");
    expect(stageStatus("cutout", done, "text")).toBe("pending");
  });
});

describe("筛选与排序", () => {
  const list = [
    element({ id: "a", z: 1, state: "done", liveState: "done" }),
    element({ id: "b", z: 3, liveState: "running" }),
    element({ id: "c", z: 2, state: "abandoned", liveState: "abandoned" }),
    element({ id: "d", z: 4 }),
  ];

  it("上层在上，不改入参", () => {
    expect(sortTopFirst(list).map((e) => e.id)).toEqual(["d", "b", "c", "a"]);
    expect(list[0]!.id).toBe("a");
  });

  it("各筛选项取值", () => {
    expect(filterElements(list, "all")).toHaveLength(4);
    expect(filterElements(list, "todo").map((e) => e.id)).toEqual(["b", "d"]);
    expect(filterElements(list, "inflight").map((e) => e.id)).toEqual(["b"]);
    expect(filterElements(list, "done").map((e) => e.id)).toEqual(["a"]);
    expect(filterElements(list, "abandoned").map((e) => e.id)).toEqual(["c"]);
  });
});

describe("ringArcs 顶栏圆环", () => {
  const C = 2 * Math.PI * 14;

  it("按 parts 顺序接续排布，分母为 total", () => {
    const arcs = ringArcs(10, [
      { tone: "ok", count: 2 },
      { tone: "wait", count: 1 },
      { tone: "run", count: 0 },
    ], C);
    expect(arcs).toHaveLength(2);
    expect(arcs[0]!.tone).toBe("ok");
    expect(arcs[0]!.offset).toBeCloseTo(0);
    expect(arcs[1]!.tone).toBe("wait");
    expect(arcs[1]!.offset).toBeCloseTo(-C * 0.2);
    expect(parseFloat(arcs[1]!.dash.split(" ")[0]!)).toBeCloseTo(C * 0.1);
  });

  it("total 为 0 时没有弧段", () => {
    expect(ringArcs(0, [{ tone: "ok", count: 0 }], C)).toEqual([]);
  });
});

describe("作业状态与线路", () => {
  it("丢弃与停止分开，丢弃不再给「跟 agent 说继续」之类的提示", () => {
    expect(jobStatusInfo("discarded").key).toBe("discarded");
    expect(jobStatusInfo("discarded").tone).toBe("discard");
    expect(jobStatusInfo("stopped").tone).toBe("stop");
    expect(jobStatusInfo("done").label).toBe("已完成");
    expect(jobStatusInfo("???").key).toBe("unknown");
  });

  it("线路悬停文字 = 起点 · 本地引擎（只剩逐个抠这一条线路）", () => {
    const local = routeInfo({ start: "generated" });
    expect(local.title).toContain("无图生成");
    expect(local.title).toContain("本地");
  });
});

describe("裁切与文案", () => {
  it("bbox 按长边铺满容器，偏移把 bbox 左上角移到容器内", () => {
    const style = cropBackgroundStyle({ x: 100, y: 50, w: 200, h: 100 }, { width: 1000, height: 500 }, 40);
    // scale = 40 / 200 = 0.2；整图 200x100 px；bbox 占满宽、高 20px 居中（上下各 10）
    expect(style.backgroundSize).toBe("200px 100px");
    expect(style.backgroundPosition).toBe(`${-100 * 0.2}px ${10 - 50 * 0.2}px`);
    expect(style.backgroundRepeat).toBe("no-repeat");
  });

  it("文字类元素判定与被抹提示", () => {
    expect(isTextElement("dynamic_number")).toBe(true);
    expect(isTextElement("icon")).toBe(false);
    expect(erasedNote(element())).toBeNull();
    const note = erasedNote(
      element({ erasedBy: [{ elementId: "e02", name: "齿轮", rect: { x: 0, y: 0, w: 1, h: 1 } }] })
    );
    expect(note).toContain("e02（齿轮）");
  });

  it("变体图片地址走 /api/gen，id 编码、缩略档位带 w", () => {
    const url = variantImageUrl("a b", 256);
    expect(url).toContain("/api/gen?id=a%20b");
    expect(url).toContain("w=256");
  });

  it("paddedCropRect 按同比例留 15% 余量并夹在整图边界内", () => {
    expect(paddedCropRect({ x: 100, y: 100, w: 200, h: 100 }, { width: 1000, height: 500 }, 0.15)).toEqual({
      x: 70,
      y: 85,
      w: 260,
      h: 130,
    });
    // 贴边元素不越出整图边界
    expect(paddedCropRect({ x: 0, y: 0, w: 100, h: 100 }, { width: 1000, height: 500 }, 0.15)).toEqual({
      x: 0,
      y: 0,
      w: 115,
      h: 115,
    });
  });
});

describe("refCropVariantId 参照裁片的底图变体", () => {
  it("没选尝试（行缩略图 / 默认展开）= 元素的 refVariantId（后端单源）", () => {
    expect(refCropVariantId(element({ refVariantId: "cur-bg" }), null)).toBe("cur-bg");
  });

  it("选中的尝试有输入记录 = 那次送进工作流的输入图，不是元素的 refVariantId", () => {
    const e = element({ refVariantId: "cur-bg", attempts: [attempt({ sourceVariantId: "input-1" })] });
    expect(refCropVariantId(e, e.attempts[0]!)).toBe("input-1");
  });

  it("选中的尝试没有输入记录（组件切片）= 退回元素的 refVariantId", () => {
    const e = element({ refVariantId: "cur-bg", attempts: [attempt({ sourceVariantId: null })] });
    expect(refCropVariantId(e, e.attempts[0]!)).toBe("cur-bg");
  });

  it("没有任何可用底图（草稿已收工且无尝试）= null，由 BboxCrop 显示空槽", () => {
    expect(refCropVariantId(element({ refVariantId: null }), null)).toBeNull();
  });
});
