// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ScreenTaskRecord } from "../../api";
import { GenerationStageOverlay, GenerationStatus, downloadProgressPct } from "./GenerationStatus";
import { agentCanvasSizeOf } from "./agentCanvasSize";
import { deriveGenerationState, isScreenGenerateTask, useScreenGeneration, type ScreenGenerationState } from "./useScreenGeneration";

/**
 * 无版本界面的生成状态条回归：
 * - 有在跑任务 → 「正在生成界面图…」+ 短 taskId；
 * - 没有在跑、最新记录失败/取消 → 「生成失败：<error>」；
 * - 本界面的 tasks / screens 事件触发重取，别的界面的事件不触发（不轮询）。
 */

const store = vi.hoisted(() => ({
  active: [] as ScreenTaskRecord[],
  list: [] as ScreenTaskRecord[],
}));
const apiMocks = vi.hoisted(() => ({
  fetchActiveScreenTasks: vi.fn(async () => store.active),
  fetchScreenTaskList: vi.fn(async () => store.list),
  clientLog: vi.fn(),
}));
vi.mock("../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api")>();
  return { ...actual, ...apiMocks };
});
// SSE 单通道在测试里不建连；只记下订阅回调，由用例手动推事件。
const sse = vi.hoisted(() => ({ handler: null as null | ((ev: Record<string, unknown>) => void) }));
vi.mock("../../hooks/useServerEvents", () => ({
  useServerEvents: (h: (ev: Record<string, unknown>) => void) => {
    sse.handler = h;
  },
}));

function rec(taskId: string, status: string, extra: Partial<ScreenTaskRecord> = {}): ScreenTaskRecord {
  return { taskId, screenId: "s1", status, error: null, mediaKind: "image", ...extra };
}

let container: HTMLDivElement;
let root: Root;

beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
});

afterEach(async () => {
  await act(async () => root.unmount());
  container.remove();
  vi.clearAllMocks();
  store.active = [];
  store.list = [];
  sse.handler = null;
});

async function mount(screenId: string): Promise<void> {
  await act(async () => {
    root.render(createElement(GenerationStatus, { screenId }));
  });
}

async function flush(): Promise<void> {
  await act(async () => {});
}

describe("GenerationStatus", () => {
  it("有在跑的任务时显示「正在生成界面图…」与短 taskId", async () => {
    store.active = [rec("task_abcdef123", "running")];
    store.list = [rec("task_abcdef123", "running")];
    await mount("s1");
    await flush();
    expect(container.textContent).toContain("正在生成界面图…");
    expect(container.textContent).toContain("task_abc");
  });

  it("没有在跑、最新记录失败时显示失败原因", async () => {
    store.list = [rec("task_x", "failed", { error: "模型超时" })];
    await mount("s1");
    await flush();
    expect(container.textContent).toBe("生成失败：模型超时");
  });

  it("取消且无 error 时只显示「生成失败」，不挂冒号", async () => {
    store.list = [rec("task_y", "cancelled", { error: null })];
    await mount("s1");
    await flush();
    expect(container.textContent).toBe("生成失败");
  });

  it("没有在跑且最新记录完成时什么都不显示", async () => {
    store.list = [rec("task_z", "done")];
    await mount("s1");
    await flush();
    expect(container.textContent).toBe("");
  });

  it("本界面的 tasks / screens 事件触发重取；别的界面的事件不触发", async () => {
    await mount("s1");
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(1);

    store.active = [rec("task_new", "running")];
    await act(async () => sse.handler?.({ scope: "tasks", screenId: "s2", seq: 1, taskId: "task_new" }));
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(1);

    await act(async () => sse.handler?.({ scope: "tasks", screenId: "s1", seq: 2, taskId: "task_new" }));
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(2);
    expect(container.textContent).toContain("正在生成界面图…");

    store.active = [];
    store.list = [rec("task_new", "done")];
    await act(async () => sse.handler?.({ scope: "screens", screenId: "s1", seq: 3, taskId: null }));
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(3);
    expect(container.textContent).toBe("");
  });
});

describe("GenerationStatus 事件合并", () => {
  it("在途重取期间到达的多条事件合并为一次尾随重取，不叠加请求", async () => {
    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    apiMocks.fetchActiveScreenTasks.mockImplementationOnce(async () => {
      await gate;
      return store.active;
    });
    await mount("s1");
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(1);

    await act(async () => {
      for (let i = 0; i < 3; i++) sse.handler?.({ scope: "tasks", screenId: "s1", seq: i + 1, taskId: "t" });
    });
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(1);

    await act(async () => release());
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(2);
  });
});

describe("deriveGenerationState", () => {
  it("在跑任务优先于失败记录", () => {
    const s = deriveGenerationState(
      [rec("task_run", "running", { role: "ui_generate" })],
      [rec("task_run", "running", { role: "ui_generate" }), rec("task_old", "failed", { role: "ui_generate" })]
    );
    expect(s).toEqual({
      kind: "generating",
      taskId: "task_run",
      status: "running",
      downloadReceivedBytes: null,
      downloadTotalBytes: null,
    });
  });

  it("忽略拆层/局部编辑/扩图任务，只认 MOSS 整屏生图（ui_generate）与无角色生图", () => {
    expect(isScreenGenerateTask(rec("t1", "running", { role: "ui_generate" }))).toBe(true);
    expect(isScreenGenerateTask(rec("t2", "running"))).toBe(true);
    expect(isScreenGenerateTask(rec("t3", "running", { role: "remove_split" }))).toBe(false);
    expect(isScreenGenerateTask(rec("t4", "running", { role: "editor_inpaint" }))).toBe(false);
    expect(isScreenGenerateTask(rec("t5", "running", { role: "editor_outpaint" }))).toBe(false);

    // 只有拆层任务在跑、且最近的整屏生图已成功 → 不触发整屏生图遮罩
    const s = deriveGenerationState(
      [rec("task_cutout", "running", { role: "remove_split" })],
      [
        rec("task_cutout", "running", { role: "remove_split" }),
        rec("task_inpaint_err", "failed", { role: "editor_inpaint", error: "局部编辑失败" }),
        rec("task_moss", "done", { role: "ui_generate" }),
      ]
    );
    expect(s).toEqual({ kind: "none" });
  });

  it("下载阶段携带下载进度字节并换算百分比", () => {
    const s = deriveGenerationState(
      [rec("task_dl", "downloading", { role: "ui_generate", downloadReceivedBytes: 250, downloadTotalBytes: 1000 })],
      []
    );
    expect(s).toEqual({
      kind: "generating",
      taskId: "task_dl",
      status: "downloading",
      downloadReceivedBytes: 250,
      downloadTotalBytes: 1000,
    });
    expect(s.kind === "generating" ? downloadProgressPct(s) : null).toBe(25);
  });

  it("没有任务记录时为 none", () => {
    expect(deriveGenerationState([], [])).toEqual({ kind: "none" });
  });
});

describe("GenerationStageOverlay（MOSS 生图舞台顶部轻量 loading 条）", () => {
  async function renderOverlay(state: ScreenGenerationState, rulerVisible = false): Promise<void> {
    await act(async () => {
      root.render(createElement(GenerationStageOverlay, { state, rulerVisible }));
    });
  }

  it("排队中显示轻量悬浮条（不铺全屏遮罩）、不定长进度条与任务号", async () => {
    await renderOverlay({
      kind: "generating",
      taskId: "task_42",
      status: "pending",
      downloadReceivedBytes: null,
      downloadTotalBytes: null,
    });
    expect(container.querySelector(".le-stage-loading")).toBeNull();
    expect(container.querySelector(".le-gen-float")).not.toBeNull();
    expect(container.querySelector(".gen-status__spinner")).not.toBeNull();
    expect(container.querySelector(".le-gen-float__fill--indeterminate")).not.toBeNull();
    expect(container.textContent).toContain("正在排队生成界面图…");
    expect(container.textContent).toContain("task_42");
  });

  it("生成中显示生成文案，标尺开启时附带 with-ruler 让出顶部标尺", async () => {
    await renderOverlay(
      {
        kind: "generating",
        taskId: "task_abcdef123",
        status: "running",
        downloadReceivedBytes: null,
        downloadTotalBytes: null,
      },
      true
    );
    const floatEl = container.querySelector(".le-gen-float");
    expect(floatEl).not.toBeNull();
    expect(floatEl?.classList.contains("with-ruler")).toBe(true);
    expect(container.textContent).toContain("正在生成界面图…");
    expect(container.textContent).toContain("task_abc");
  });

  it("下载中已知总字节时显示百分比与定长进度条", async () => {
    await renderOverlay({
      kind: "generating",
      taskId: "task_9",
      status: "downloading",
      downloadReceivedBytes: 600,
      downloadTotalBytes: 1000,
    });
    expect(container.textContent).toContain("正在下载生成图 60%…");
    const fill = container.querySelector(".le-gen-float__fill") as HTMLElement | null;
    expect(fill).not.toBeNull();
    expect(fill?.classList.contains("le-gen-float__fill--indeterminate")).toBe(false);
    expect(fill?.style.width).toBe("60%");
  });

  it("失败或空闲时不显示悬浮条", async () => {
    await renderOverlay({ kind: "failed", error: "超时" });
    expect(container.querySelector(".le-gen-float")).toBeNull();
    await renderOverlay({ kind: "none" });
    expect(container.querySelector(".le-gen-float")).toBeNull();
  });
});

describe("useScreenGeneration 门禁与 reset", () => {
  function Probe({ screenId }: { screenId: string | null }) {
    const s = useScreenGeneration(screenId);
    return createElement("div", null, s.kind);
  }

  it("screenId 为 null 时不发任何请求", async () => {
    await act(async () => {
      root.render(createElement(Probe, { screenId: null }));
    });
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).not.toHaveBeenCalled();
    expect(container.textContent).toBe("none");
  });

  it("收到 SSE reset 事件触发重拉", async () => {
    await act(async () => {
      root.render(createElement(Probe, { screenId: "s1" }));
    });
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(1);

    store.active = [rec("task_after_reset", "running", { role: "ui_generate" })];
    await act(async () => sse.handler?.({ scope: "reset", screenId: null, seq: 10, taskId: null }));
    await flush();
    expect(apiMocks.fetchActiveScreenTasks).toHaveBeenCalledTimes(2);
    expect(container.textContent).toBe("generating");
  });
});

describe("agentCanvasSizeOf", () => {
  it("对象与 JSON 字符串都能取出宽高", () => {
    expect(agentCanvasSizeOf({ width: 1280, height: 720 })).toEqual({ w: 1280, h: 720 });
    expect(agentCanvasSizeOf('{"width":390,"height":844,"items":[]}')).toEqual({ w: 390, h: 844 });
  });

  it("宽或高为 0 / 缺失 / 非法 JSON / null 都视为没定尺寸", () => {
    expect(agentCanvasSizeOf({ width: 0, height: 720 })).toBeNull();
    expect(agentCanvasSizeOf({ width: 1280 })).toBeNull();
    expect(agentCanvasSizeOf("{not json")).toBeNull();
    expect(agentCanvasSizeOf(null)).toBeNull();
  });
});
