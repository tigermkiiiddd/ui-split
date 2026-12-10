import { describe, expect, it } from "vitest";
import { pickPanelJob } from "./useUiSplitJob";

const row = (jobId: string, status: string, versionKey = "v") => ({
  jobId,
  versionKey,
  status,
  stage: "layering",
  revision: 1,
  updatedAt: "2026-11-12T00:00:00Z",
});

describe("pickPanelJob（面板只显示活着的作业）", () => {
  it("进行中优先", () => {
    expect(pickPanelJob([row("a", "stopped"), row("b", "running")])?.jobId).toBe("b");
  });

  it("没有进行中时显示已停止（可继续）", () => {
    expect(pickPanelJob([row("a", "discarded"), row("b", "stopped")])?.jobId).toBe("b");
  });

  it("只剩已丢弃 / 已完成时不显示（丢弃草稿后面板收起，不再展示作废的采用状态）", () => {
    expect(pickPanelJob([row("a", "discarded")])).toBeUndefined();
    expect(pickPanelJob([row("a", "done"), row("b", "discarded")])).toBeUndefined();
    expect(pickPanelJob([])).toBeUndefined();
  });

  it("给当前版本时优先取该版本上的活作业（换版本后旧版本的作业不进面板）", () => {
    expect(pickPanelJob([row("a", "running", "v-old"), row("b", "stopped", "v-new")], "v-new")?.jobId).toBe("b");
    // 当前版本上没有活作业 = 回落不猜（面板收起由调用方处理）
    expect(pickPanelJob([row("a", "running", "v-old")], "v-new")).toBeUndefined();
  });
});
