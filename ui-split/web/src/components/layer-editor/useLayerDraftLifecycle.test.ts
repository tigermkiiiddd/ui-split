// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { LayerDoc } from "../../image/layerDoc";
import type { LayerDraftDto, LayerDraftGet, LayerDraftScope, LayerDraftSession } from "../../image/layerDraft";
import {
  deleteLayerDraft,
  fetchLayerDraft,
  LayerDraftConflictError,
  openLayerDraft,
  putLayerDraftBlob,
  saveScreenVersion,
  setLayerDraftSession,
  setLayerDraftView,
  stepLayerDraft,
} from "../../api";
import { useLayerDraftLifecycle, type LayerDraftLifecycle, type LayerDraftSessionLive } from "./useLayerDraftLifecycle";
import type { DraftHistorySink, EditorLoop } from "./useEditorLoop";

vi.mock("../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api")>();
  return {
    ...actual,
    clientLog: vi.fn(),
    openLayerDraft: vi.fn(),
    fetchLayerDraft: vi.fn(),
    stepLayerDraft: vi.fn(),
    undoLayerDraft: vi.fn(),
    redoLayerDraft: vi.fn(),
    saveScreenVersion: vi.fn(),
    putLayerDraftBlob: vi.fn(),
    deleteLayerDraft: vi.fn(),
    setLayerDraftSession: vi.fn(),
    setLayerDraftView: vi.fn(),
  };
});
/** 捕获编辑器挂的 SSE 回调，好在测试里模拟「其它端 / agent 写入草稿」的推送。 */
const sse = vi.hoisted(() => ({ cb: null as null | ((ev: unknown) => void) }));
vi.mock("../../hooks/useServerEvents", () => ({
  useServerEvents: (cb: (ev: unknown) => void) => {
    sse.cb = cb;
  },
}));

function layer(id: string, name: string, opacity = 1) {
  return { id, name, visible: true, opacity, x: 0, y: 0, w: 10, h: 10, url: `/u/${id}`, srcW: 10, srcH: 10 };
}
function doc(layers: ReturnType<typeof layer>[]): LayerDoc {
  return { canvas: { w: 100, h: 100, bg: null }, layers, selectedId: layers[0]?.id } as unknown as LayerDoc;
}
function dtoOf(d: LayerDoc, revision = 1, cursor = 0, hasChanges = false): LayerDraftDto {
  return { screenId: "scr_1", versionKey: "v", revision, cursor, updatedAt: 0, doc: d, stepCount: 0, hasChanges } as LayerDraftDto;
}
/** GET 的完整返回：草稿与会话态平级。 */
function getOf(d: LayerDoc | null, session: LayerDraftSession | null = null, revision = 1): LayerDraftGet {
  return { draft: d ? dtoOf(d, revision) : null, session };
}
const SCOPE: LayerDraftScope = { screenId: "scr_1", versionKey: "v-old" };
const ids = (d: LayerDoc) => d.layers.map((l) => l.id);

type Props = Parameters<typeof useLayerDraftLifecycle>[0];

let container: HTMLDivElement;
let root: Root | null = null;
let out: { api?: LayerDraftLifecycle };

function fakeLoop(initial: LayerDoc) {
  const state = { doc: initial };
  const loop = {
    docNow: () => state.doc,
    buffers: new Map(),
    masks: new Map(),
    attachDraftHistory: vi.fn(),
    replaceDoc: vi.fn((d: LayerDoc) => {
      state.doc = d;
    }),
    setDraftDepth: vi.fn(),
  } as unknown as EditorLoop;
  return { loop, state };
}

function Harness({ p }: { p: Props }) {
  out.api = useLayerDraftLifecycle(p);
  return null;
}

async function settle() {
  for (let i = 0; i < 20; i += 1) {
    await act(async () => {
      await new Promise((r) => setTimeout(r, 0));
    });
  }
}

function mount(p: Props) {
  act(() => {
    root!.render(createElement(Harness, { p }));
  });
}

function sinkOf(loop: EditorLoop): DraftHistorySink {
  const calls = vi.mocked(loop.attachDraftHistory).mock.calls;
  const last = [...calls].reverse().find((c) => c[0] !== null);
  if (!last || !last[0]) throw new Error("草稿历史接收端未挂上");
  return last[0];
}

beforeEach(() => {
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
  out = {};
  vi.mocked(putLayerDraftBlob).mockReset();
  vi.mocked(setLayerDraftSession).mockReset().mockResolvedValue(undefined);
  vi.mocked(deleteLayerDraft).mockReset().mockResolvedValue(true);
});

afterEach(() => {
  act(() => root?.unmount());
  container.remove();
  root = null;
  vi.clearAllMocks();
});

describe("保存版本后自己切到新版本（种子由后端生成）", () => {
  it("保存为新版本成功 → 以新 versionId 为草稿键重开；open 不带种子", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d));
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(d));
    vi.mocked(saveScreenVersion).mockResolvedValue({ noChange: false, versionKey: "ver-new" } as never);
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();
    expect(openLayerDraft).toHaveBeenCalledTimes(1);
    expect(vi.mocked(openLayerDraft).mock.calls[0]).toEqual([SCOPE]);

    await act(async () => {
      await out.api!.saveVersion(new ArrayBuffer(4));
    });
    await settle();

    expect(saveScreenVersion).toHaveBeenCalledWith(SCOPE, expect.objectContaining({ compositePngBase64: expect.any(String) }));
    const last = vi.mocked(openLayerDraft).mock.calls.at(-1)!;
    expect(last).toHaveLength(1);
    // 草稿键是版本身份 versionKey，不是那一版的图哈希（同图两版要能分别挂草稿）。
    expect(last[0].versionKey).toBe("ver-new");
  });

  it("再次保存成功 → 同样切到后端返回的新身份", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d));
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(d));
    vi.mocked(saveScreenVersion).mockResolvedValue({ noChange: false, versionKey: "ver-same-slot" } as never);
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();
    await act(async () => {
      await out.api!.saveVersion(new ArrayBuffer(4));
    });
    await settle();
    expect(vi.mocked(openLayerDraft).mock.calls.at(-1)![0].versionKey).toBe("ver-same-slot");
  });

  it("没有改动的保存（noChange）不切版本", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d));
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(d));
    vi.mocked(saveScreenVersion).mockResolvedValue({ noChange: true } as never);
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();
    await act(async () => {
      await out.api!.saveVersion(new ArrayBuffer(4));
    });
    await settle();
    expect(openLayerDraft).toHaveBeenCalledTimes(1);
  });
});

describe("CAS 冲突：合并而不是丢人的这一步", () => {
  it("agent 在别的图层上推过步：本步的改动保留，agent 新增的图层也保留，并以最新 revision 重推", async () => {
    const base = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(base, 1));
    vi.mocked(stepLayerDraft)
      .mockRejectedValueOnce(new LayerDraftConflictError("冲突", 5))
      .mockResolvedValueOnce({ changed: true, draft: dtoOf(doc([]), 6, 1) } as never);
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(doc([layer("A", "底图"), layer("B", "agent 加的")]), null, 5));
    const setNotice = vi.fn();
    const { loop, state } = fakeLoop(base);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice });
    await settle();

    state.doc = doc([layer("A", "底图", 0.5)]);
    act(() => sinkOf(loop).record({ kind: "doc", before: base, after: state.doc } as never));
    await settle();

    expect(stepLayerDraft).toHaveBeenCalledTimes(2);
    const retry = vi.mocked(stepLayerDraft).mock.calls[1];
    expect(retry[1].expectedRevision).toBe(5);
    expect(ids(retry[1].docAfter as LayerDoc)).toEqual(["A", "B"]);
    expect((retry[1].docAfter as LayerDoc).layers[0].opacity).toBe(0.5);
    expect(setNotice).toHaveBeenCalledWith(expect.stringContaining("已合并"));
  });

  it("同一图层两边都改了：以本地为准，并提示冲突", async () => {
    const base = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(base, 1));
    vi.mocked(stepLayerDraft)
      .mockRejectedValueOnce(new LayerDraftConflictError("冲突", 5))
      .mockResolvedValueOnce({ changed: true, draft: dtoOf(doc([]), 6, 1) } as never);
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(doc([layer("A", "底图", 0.2)]), null, 5));
    const setNotice = vi.fn();
    const { loop, state } = fakeLoop(base);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice });
    await settle();

    state.doc = doc([layer("A", "底图", 0.5)]);
    act(() => sinkOf(loop).record({ kind: "doc", before: base, after: state.doc } as never));
    await settle();

    const retry = vi.mocked(stepLayerDraft).mock.calls[1];
    expect((retry[1].docAfter as LayerDoc).layers[0].opacity).toBe(0.5);
    expect(setNotice).toHaveBeenCalledWith(expect.stringContaining("以你的本地改动为准"));
  });
});

describe("选中层是工作状态：回源重载不抢走用户刚点的层", () => {
  it("用户选中第二层后，别处写入触发的回源重载不把选中拉回后端存的旧选中层", async () => {
    const stored = doc([layer("A", "智能主体"), layer("B", "底图")]); // 后端存的 selectedId = A（上次落步时的）
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(stored, 1));
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(stored, null, 2));
    const setNotice = vi.fn();
    const { loop, state } = fakeLoop(stored);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice });
    await settle();

    // 用户在右栏点了第二层（选中态只在编辑器里，不进草稿步）
    state.doc = { ...state.doc, selectedId: "B" };

    // agent / 其它端写入 → SSE drafts → 回源
    act(() => {
      sse.cb?.({ scope: "drafts", screenId: SCOPE.screenId, taskId: null });
    });
    await settle();

    expect(loop.replaceDoc).toHaveBeenCalled();
    expect(state.doc.selectedId).toBe("B");
    expect(ids(state.doc)).toEqual(["A", "B"]);
  });
});

describe("会话态（参考图 / 参考线）：GET 平级的 session", () => {
  it("打开草稿后再 GET，把平级的 session 交回编辑器恢复", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d));
    vi.mocked(fetchLayerDraft).mockResolvedValue(
      getOf(d, { reference: { label: "上一版", opacity: 0.4, visible: true, url: "/api/gen?id=x" }, guides: [{ kind: "h", at: 3 }] } as never)
    );
    const onRestoreSession = vi.fn();
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn(), session: { guides: [] }, onRestoreSession });
    await settle();
    expect(fetchLayerDraft).toHaveBeenCalled();
    expect(onRestoreSession).toHaveBeenCalledWith(
      expect.objectContaining({ reference: expect.objectContaining({ url: "/api/gen?id=x", opacity: 0.4 }) })
    );
  });

  it("恢复出来的同一份会话态不回写；编辑器会话态真的变了才防抖写入", async () => {
    vi.useFakeTimers();
    try {
      const d = doc([layer("A", "底图")]);
      const saved = { guides: [{ kind: "h", at: 3 }] } as never;
      vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d));
      vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(d, saved));
      const { loop } = fakeLoop(d);
      const restored: LayerDraftSessionLive = { guides: [{ kind: "h", at: 3 }] } as never;
      mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn(), session: restored, onRestoreSession: vi.fn() });
      await act(async () => {
        for (let i = 0; i < 20; i += 1) await Promise.resolve();
      });
      await act(async () => {
        vi.advanceTimersByTime(2000);
      });
      expect(setLayerDraftSession).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it("会话写入不推进 revision：下一步仍以打开时的 revision 为 CAS 基准", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 3));
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(d, null, 3));
    vi.mocked(stepLayerDraft).mockResolvedValue({ changed: true, draft: dtoOf(d, 4, 1) } as never);
    const { loop, state } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();
    state.doc = doc([layer("A", "底图", 0.5)]);
    act(() => sinkOf(loop).record({ kind: "doc", before: d, after: state.doc } as never));
    await settle();
    expect(vi.mocked(stepLayerDraft).mock.calls[0][1].expectedRevision).toBe(3);
  });
});

describe("视图标记（无损操作）：眼睛 / 锁 / 蒙版开关落草稿，但不进操作栈", () => {
  it("view() 调 setLayerDraftView 带上补丁，不调 stepLayerDraft（不产生撤销步）", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 1));
    vi.mocked(setLayerDraftView).mockResolvedValue({ changed: true, draft: dtoOf(d, 2) } as never);
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();

    act(() => sinkOf(loop).view({ A: { visible: false } }));
    await settle();

    expect(setLayerDraftView).toHaveBeenCalledTimes(1);
    expect(vi.mocked(setLayerDraftView).mock.calls[0][1]).toEqual({ A: { visible: false } });
    expect(stepLayerDraft).not.toHaveBeenCalled();
  });

  it("hasChanges 跟随后端 DTO：只关眼睛（cursor 仍为 0）后，视图响应带 hasChanges=true → 保存可用", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 1, 0, false));
    vi.mocked(setLayerDraftView).mockResolvedValue({ changed: true, draft: dtoOf(d, 2, 0, true) } as never);
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();
    expect(out.api!.hasChanges).toBe(false);

    act(() => sinkOf(loop).view({ A: { visible: false } }));
    await settle();

    expect(out.api!.hasChanges).toBe(true);
  });

  it("hasChanges 不看 cursor：打开时后端说有改动（即使游标为 0）即为 true；说没有则为 false", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 1, 0, true));
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();
    expect(out.api!.hasChanges).toBe(true);
  });

  it("视图标记只让 revision 跳了一格（期间无人写）：CAS 基准随之前进，下一步以新 revision 推送", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 1));
    vi.mocked(setLayerDraftView).mockResolvedValue({ changed: true, draft: dtoOf(d, 2) } as never);
    vi.mocked(stepLayerDraft).mockResolvedValue({ changed: true, draft: dtoOf(doc([]), 3, 1) } as never);
    const { loop, state } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();

    act(() => sinkOf(loop).view({ A: { visible: false } }));
    await settle();
    state.doc = doc([layer("A", "底图", 0.5)]);
    act(() => sinkOf(loop).record({ kind: "doc", before: d, after: state.doc } as never));
    await settle();

    expect(vi.mocked(stepLayerDraft).mock.calls[0][1].expectedRevision).toBe(2);
  });

  it("视图标记期间别处也写过（revision 跳了两格）：基准保持旧值，下一步 409 后走三方合并把对方的图层并进来", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 1));
    vi.mocked(setLayerDraftView).mockResolvedValue({ changed: true, draft: dtoOf(d, 3) } as never);
    vi.mocked(stepLayerDraft)
      .mockRejectedValueOnce(new LayerDraftConflictError("冲突", 3))
      .mockResolvedValueOnce({ changed: true, draft: dtoOf(doc([]), 4, 1) } as never);
    vi.mocked(fetchLayerDraft).mockResolvedValue(getOf(doc([layer("A", "底图"), layer("B", "agent 加的")]), null, 3));
    const { loop, state } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();

    act(() => sinkOf(loop).view({ A: { visible: false } }));
    await settle();
    state.doc = doc([layer("A", "底图", 0.5)]);
    act(() => sinkOf(loop).record({ kind: "doc", before: d, after: state.doc } as never));
    await settle();

    const first = vi.mocked(stepLayerDraft).mock.calls[0][1];
    expect(first.expectedRevision).toBe(1);
    const retry = vi.mocked(stepLayerDraft).mock.calls[1][1];
    expect(retry.expectedRevision).toBe(3);
    expect(ids(retry.docAfter as LayerDoc)).toEqual(["A", "B"]);
  });

  it("自己的视图回声（SSE 的 rev 不高于已确认的 revision）不回源", async () => {
    const d = doc([layer("A", "底图")]);
    vi.mocked(openLayerDraft).mockResolvedValue(dtoOf(d, 1));
    vi.mocked(setLayerDraftView).mockResolvedValue({ changed: true, draft: dtoOf(d, 2) } as never);
    const { loop } = fakeLoop(d);
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice: vi.fn() });
    await settle();

    act(() => sinkOf(loop).view({ A: { visible: false } }));
    await settle();
    act(() => sse.cb?.({ scope: "drafts", screenId: "scr_1", taskId: null, rev: 2 }));
    await settle();

    expect(fetchLayerDraft).not.toHaveBeenCalled();
  });
});

describe("打开失败：宿主收到 onOpenFailed，编辑器保留本地文档", () => {
  it("open 拒绝（后端不可达 / 404）→ onOpenFailed 触发一次、提示条给出原因、replaceDoc 不被调用", async () => {
    vi.mocked(openLayerDraft).mockRejectedValue(new Error("backend down"));
    const d = doc([layer("A", "本地")]);
    const { loop } = fakeLoop(d);
    const onOpenFailed = vi.fn();
    const setNotice = vi.fn();
    mount({ draftScope: SCOPE, loop, resetSession: vi.fn(), setNotice, onOpenFailed });
    await settle();

    expect(onOpenFailed).toHaveBeenCalledTimes(1);
    expect(setNotice).toHaveBeenCalledWith(expect.stringContaining("backend down"));
    expect(vi.mocked(loop.replaceDoc)).not.toHaveBeenCalled();
  });
});
