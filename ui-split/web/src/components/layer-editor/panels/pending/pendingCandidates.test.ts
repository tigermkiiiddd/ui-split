import { describe, expect, it } from "vitest";
import type { UiSplitAttemptView, UiSplitElementView, UiSplitJobView } from "../../useUiSplitJob";
import { ATTEMPT_STATE } from "../ui-split/uiSplitViewModel";
import { pendingCandidatesOf } from "./pendingCandidates";

const RECT = { x: 20, y: 30, w: 60, h: 40 };

function attempt(over: Partial<UiSplitAttemptView> = {}): UiSplitAttemptView {
  return {
    seq: 1,
    op: "extract",
    taskId: "t1",
    variantId: "v-cut-1",
    removalVariantId: null,
    sourceVariantId: null,
    state: ATTEMPT_STATE.waiting,
    cutoutPrompt: null,
    removePrompt: null,
    placeRect: RECT,
    ...over,
  };
}

function element(id: string, attempts: UiSplitAttemptView[], over: Partial<UiSplitElementView> = {}): UiSplitElementView {
  return {
    id,
    name: `元素${id}`,
    category: "icon",
    bbox: RECT,
    z: 10,
    state: "todo",
    extractable: true,
    liveState: "todo",
    blockedBy: [],
    attempts,
    erasedBy: [],
    refVariantId: null,
    ...over,
  };
}

function job(elements: UiSplitElementView[]): UiSplitJobView {
  return {
    jobId: "uis_x",
    screenId: "scr_1",
    status: "running",
    stage: "cutout",
    stagesDone: [],
    route: { start: "existing" },
    workingBaseRestoredAt: null,
    source: { variantId: "src", width: 100, height: 100 },
    backgroundVariantId: "bg",
    counts: { total: elements.length, done: 0, abandoned: 0, todo: elements.length, inFlight: 0 },
    elements,
    log: [],
  };
}

describe("pendingCandidatesOf", () => {
  it("无作业 = 空", () => {
    expect(pendingCandidatesOf(null)).toEqual([]);
  });

  it("待判断的尝试进入待审，带抠图产物与候选落点", () => {
    const list = pendingCandidatesOf(job([element("e01", [attempt()])]));
    expect(list).toEqual([
      { elementId: "e01", name: "元素e01", seq: 1, variantId: "v-cut-1", placeRect: RECT },
    ]);
  });

  it("在抠 / 失败 / 已采用 / 未采用 / 被新尝试替换 都不进待审", () => {
    const states = [ATTEMPT_STATE.running, ATTEMPT_STATE.failed, ATTEMPT_STATE.adopted, ATTEMPT_STATE.rejected, ATTEMPT_STATE.replaced];
    const els = states.map((s, i) => element(`e0${i + 1}`, [attempt({ state: s })]));
    expect(pendingCandidatesOf(job(els))).toEqual([]);
  });

  it("没有抠图产物或没有候选落点的待判断尝试不进待审（落点要等回执，不猜）", () => {
    const noVariant = element("e01", [attempt({ variantId: null })]);
    const noRect = element("e02", [attempt({ placeRect: null })]);
    expect(pendingCandidatesOf(job([noVariant, noRect]))).toEqual([]);
  });

  it("采用后（状态已采用）从待审消失", () => {
    const before = pendingCandidatesOf(job([element("e01", [attempt()])]));
    const after = pendingCandidatesOf(job([element("e01", [attempt({ state: ATTEMPT_STATE.adopted })], { state: "done", liveState: "done" })]));
    expect(before).toHaveLength(1);
    expect(after).toEqual([]);
  });

  it("重抠：旧尝试被新尝试替换后，只剩新的待判断候选", () => {
    const old = attempt({ seq: 1, variantId: "v-old", state: ATTEMPT_STATE.replaced });
    const fresh = attempt({ seq: 2, taskId: "t2", variantId: "v-new", placeRect: { x: 1, y: 2, w: 3, h: 4 } });
    const list = pendingCandidatesOf(job([element("e01", [old, fresh], { state: "done", liveState: "done" })]));
    expect(list).toEqual([
      { elementId: "e01", name: "元素e01", seq: 2, variantId: "v-new", placeRect: { x: 1, y: 2, w: 3, h: 4 } },
    ]);
  });

  it("已采用的那次（seq1）不进待审；同元素更新的一次（seq2）待判断则进待审", () => {
    const adopted = attempt({ seq: 1, taskId: "t1", variantId: "v-1", state: ATTEMPT_STATE.adopted });
    const newer = attempt({ seq: 2, taskId: "t2", variantId: "v-2", placeRect: { x: 5, y: 6, w: 7, h: 8 } });
    const doneOnly = pendingCandidatesOf(job([element("e01", [adopted], { state: "done", liveState: "done" })]));
    expect(doneOnly).toEqual([]);
    const withNewer = pendingCandidatesOf(job([element("e01", [adopted, newer], { state: "done", liveState: "done" })]));
    expect(withNewer).toEqual([
      { elementId: "e01", name: "元素e01", seq: 2, variantId: "v-2", placeRect: { x: 5, y: 6, w: 7, h: 8 } },
    ]);
  });

  it("放弃的元素（尝试状态为未采用）不进待审", () => {
    const list = pendingCandidatesOf(job([element("e01", [attempt({ state: ATTEMPT_STATE.rejected })], { state: "abandoned", liveState: "abandoned" })]));
    expect(list).toEqual([]);
  });

  it("多个元素各取各的最近一次待判断", () => {
    const list = pendingCandidatesOf(
      job([element("e01", [attempt()]), element("e02", [attempt({ state: ATTEMPT_STATE.failed })]), element("e03", [attempt({ seq: 1, variantId: "v-3" })])]),
    );
    expect(list.map((c) => c.elementId)).toEqual(["e01", "e03"]);
  });
});
