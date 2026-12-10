import { beforeEach, describe, expect, it, vi } from "vitest";

/**
 * 增量快照 / 恢复的决定：
 * 1) 变动只拉小件（元数据、文档、缺的资产），不整包拉工程 zip；会话原文只在会话事件到达时重存；
 * 2) 本地已有的资产不再取；
 * 3) 恢复是增量的：check 只读报缺件；全齐就什么也不发；缺哪块只上传哪块；缺元数据件才 commit；
 * 4) 会话原文是不透明 Blob：存的就是那份 Blob、恢复上传的也是它（不解析）；
 * 5) 旧每会话一条的行一次性迁成界面 Blob，看图附图换成占位文本。
 */

const api = vi.hoisted(() => ({
  clientLog: vi.fn(),
  deleteScreen: vi.fn(),
  fetchLayerDraft: vi.fn(),
  fetchScreen: vi.fn(),
  fetchAgentSessionsExport: vi.fn(),
  fetchScreens: vi.fn(),
  getSessionId: vi.fn(() => "sid"),
  openLayerDraft: vi.fn(),
  fetchUiSplitJobExport: vi.fn(),
  restoreCheck: vi.fn(),
  restoreCommit: vi.fn(),
  restoreUploadAsset: vi.fn(),
  restoreUploadComposite: vi.fn(),
  restoreUploadSessions: vi.fn(),
}));

/** 内存版 IndexedDB 替身：只保留 localBackup 用到的读写语义。 */
const mem = vi.hoisted(() => {
  const assets = new Map<string, Blob>();
  const docs = new Map<string, { doc: unknown; hasChanges: boolean; session: unknown; jobs?: unknown[]; width: number; height: number }>();
  const screens = new Map<string, Record<string, unknown>>();
  const sessions = new Map<string, { screenId: string; ids: string[]; blob: Blob }>();
  const legacy: Array<Record<string, unknown>> = [];
  return {
    assets,
    docs,
    screens,
    sessions,
    legacy,
    idb: {
      deleteScreen: vi.fn(async () => {}),
      getAsset: vi.fn(async (id: string) => assets.get(id) ?? null),
      putAsset: vi.fn(async (id: string, blob: Blob) => {
        assets.set(id, blob);
      }),
      getDoc: vi.fn(async (screenId: string, versionKey: string) => {
        const d = docs.get(`${screenId}|${versionKey}`);
        return d ? { screenId, versionKey, ...d } : null;
      }),
      putDoc: vi.fn(async (screenId: string, versionKey: string, doc: unknown, extra?: { session?: unknown; hasChanges?: boolean; jobs?: unknown[] }) => {
        docs.set(`${screenId}|${versionKey}`, {
          doc,
          hasChanges: extra?.hasChanges ?? false,
          session: extra?.session ?? null,
          jobs: extra?.jobs ?? [],
          width: 4,
          height: 4,
        });
      }),
      putScreenMeta: vi.fn(async (meta: { screenId: string }) => {
        screens.set(meta.screenId, { ...(screens.get(meta.screenId) ?? {}), ...meta, width: 4, height: 4, updatedAt: 1 });
      }),
      listScreens: vi.fn(async () => [...screens.values()]),
      putScreenSessions: vi.fn(async (screenId: string, ids: string[], blob: Blob) => {
        sessions.set(screenId, { screenId, ids, blob });
      }),
      getScreenSessions: vi.fn(async (screenId: string) => sessions.get(screenId) ?? null),
      readLegacyAgentSessions: vi.fn(async () => [...legacy]),
      clearLegacyAgentSessions: vi.fn(async () => {
        legacy.length = 0;
      }),
    },
  };
});

vi.mock("../api", () => api);
vi.mock("./idb", () => mem.idb);
// Worker 在 happy-dom 里不存在：替身用同一个纯函数，迁移的内容断言照常成立
vi.mock("./sessionsWorker", async () => {
  const { sessionsJsonWithoutImages } = await import("./sessionImages");
  return { buildSessionsBlobInWorker: async (rows: ReadonlyArray<object>) => new Blob([sessionsJsonWithoutImages(rows)]) };
});

import { localScreenMetas, refillScreenFromLocal, restoreScreenInBackground, snapshotScreen } from "./localBackup";
import { IMAGE_OMITTED_TEXT } from "./sessionImages";

const SCREEN = "scr_A";
const VARIANT = "vid_composite";
const LAYER_URL = "/api/gen?id=layer_1";
/** 资产规范形（后端 check / assetRefs 回的、本地缓存键）：裸 id，与 `/api/gen?id=` 直链同一份资产。 */
const LAYER_ID = "layer_1";
const docWithLayer = {
  canvas: { w: 4, h: 4 },
  layers: [{ id: "L1", url: LAYER_URL }],
};

/** fetch 替身：按 URL 返回固定字节，并记录请求以便断言。 */
function stubFetch(): string[] {
  const requested: string[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(async (url: string) => {
      requested.push(url);
      const body = url.includes("layer_1") ? "PNGX" : "COMP";
      return new Response(new Blob([body], { type: "image/png" }), { status: 200 });
    })
  );
  return requested;
}

/** 后端导出的 sessions.json 原文（不透明 Blob；前端只存取，不读内容）。 */
const SESSIONS_TEXT = JSON.stringify({ sessions: [{ sessionId: "sess_1", llm: [] }] });
function sessionsBlob(): Blob {
  return new Blob([SESSIONS_TEXT], { type: "application/json" });
}

function primeBackend(): void {
  api.fetchScreen.mockResolvedValue({
    // 后端 layoutJson 是原样 JSON 文本（与 /api/screen 同形）
    screen: { screenId: SCREEN, name: "A", currentVersionId: "v1", layoutJson: '{"n":1}' },
    versions: [{ versionKey: "v1", screenId: SCREEN, variantId: VARIANT, createdAt: "2026-01-01T00:00:00Z" }],
  });
  api.openLayerDraft.mockResolvedValue({ doc: docWithLayer, hasChanges: false });
  api.fetchLayerDraft.mockResolvedValue({ draft: { doc: docWithLayer, hasChanges: false }, session: null });
  api.fetchAgentSessionsExport.mockResolvedValue({ blob: sessionsBlob(), ids: ["sess_1"] });
  api.fetchUiSplitJobExport.mockResolvedValue({ jobs: [], assetRefs: [] });
}

/** 拆 UI 作业原文（后端 ui_split_jobs 的 JSON，camelCase）：有框（bbox）与阶段（stagesDeclared）。 */
const JOB = {
  jobId: "job_1",
  screenId: SCREEN,
  sourceVersionKey: "v1",
  status: "running",
  stagesDeclared: ["align"],
  elements: [{ id: "e01", name: "按钮", category: "ui", bbox: { x: 0, y: 0, w: 2, h: 2 } }],
};
const JOB_ASSET = "vid_job_extract";

const SESSION_ID = "sess_1";

const NOTHING_MISSING = {
  screenMissing: false,
  layoutMissing: false,
  versionMissing: false,
  draftMissing: false,
  missingAssets: [],
  missingSessionIds: [],
  missingJobIds: [],
};

/** 本地有一个带版本、带一块图层像素与代表图的界面快照。 */
function seedVersionedLocal(): void {
  mem.screens.set(SCREEN, {
    screenId: SCREEN,
    name: "A",
    layoutJson: { n: 1 },
    versionKey: "v1",
    variantId: VARIANT,
    versionCreatedAt: "2026-01-01T00:00:00Z",
    width: 4,
    height: 4,
    updatedAt: 1,
  });
  mem.docs.set(`${SCREEN}|v1`, { doc: docWithLayer, hasChanges: false, session: null, width: 4, height: 4 });
  mem.assets.set(LAYER_ID, new Blob(["PNGX"], { type: "image/png" }));
  mem.assets.set(VARIANT, new Blob(["COMP"], { type: "image/png" }));
}

/** 本地存过一份会话 Blob（会话号索引 = ids）。 */
function seedSessions(ids: string[] = [SESSION_ID]): Blob {
  const blob = sessionsBlob();
  mem.sessions.set(SCREEN, { screenId: SCREEN, ids, blob });
  return blob;
}

function resetMem(): void {
  vi.clearAllMocks();
  mem.assets.clear();
  mem.docs.clear();
  mem.screens.clear();
  mem.sessions.clear();
  mem.legacy.length = 0;
}

describe("snapshotScreen 增量快照", () => {
  beforeEach(() => {
    resetMem();
    primeBackend();
  });

  it("一次变动只存文档/版面/元数据，不整包拉工程 zip", async () => {
    seedSessions();
    const requested = stubFetch();

    await snapshotScreen(SCREEN);

    expect(requested.some((u) => u.includes("/api/project-file"))).toBe(false);
    expect(mem.screens.get(SCREEN)).toMatchObject({ name: "A", layoutJson: { n: 1 }, versionKey: "v1", variantId: VARIANT });
    expect(mem.docs.get(`${SCREEN}|v1`)).toMatchObject({ doc: docWithLayer, hasChanges: false });
  });

  it("从未存过会话的界面：快照时存一次会话 Blob（原样，不解析）", async () => {
    const blob = sessionsBlob();
    api.fetchAgentSessionsExport.mockResolvedValue({ blob, ids: ["sess_1"] });
    stubFetch();

    await snapshotScreen(SCREEN);

    const stored = mem.sessions.get(SCREEN);
    expect(stored?.ids).toEqual(["sess_1"]);
    expect(stored?.blob).toBe(blob);
  });

  it("会话没有变动的快照不重拉会话原文；会话事件到达才重存", async () => {
    seedSessions();
    stubFetch();

    await snapshotScreen(SCREEN);
    expect(api.fetchAgentSessionsExport).not.toHaveBeenCalled();

    await snapshotScreen(SCREEN, { sessionsChanged: true });
    expect(api.fetchAgentSessionsExport).toHaveBeenCalledTimes(1);
  });

  it("无版本界面快照也存 agent 会话（不拉草稿、不拉资产）", async () => {
    api.fetchScreen.mockResolvedValue({
      screen: { screenId: SCREEN, name: "A", currentVersionId: null, layoutJson: '{"n":1}' },
      versions: [],
    });
    const requested = stubFetch();

    await snapshotScreen(SCREEN);

    expect(mem.sessions.get(SCREEN)?.ids).toEqual(["sess_1"]);
    expect(mem.screens.get(SCREEN)).toMatchObject({ layoutJson: { n: 1 }, versionKey: null });
    expect(api.fetchLayerDraft).not.toHaveBeenCalled();
    expect(requested).toEqual([]);
  });

  it("草稿已存在时快照只读不写：不调 openLayerDraft（open 会播 drafts 事件，否则快照自激循环）", async () => {
    stubFetch();

    await snapshotScreen(SCREEN);

    expect(api.fetchLayerDraft).toHaveBeenCalled();
    expect(api.openLayerDraft).not.toHaveBeenCalled();
  });

  it("没有草稿时才 openLayerDraft 按种子建，再存文档", async () => {
    api.fetchLayerDraft.mockResolvedValue({ draft: null, session: null });
    stubFetch();

    await snapshotScreen(SCREEN);

    expect(api.openLayerDraft).toHaveBeenCalledTimes(1);
    expect(mem.docs.get(`${SCREEN}|v1`)).toMatchObject({ doc: docWithLayer, hasChanges: false });
  });

  it("已在 IndexedDB 的资产不再拉取", async () => {
    mem.assets.set(LAYER_ID, new Blob(["old"]));
    mem.assets.set(VARIANT, new Blob(["old"]));
    const requested = stubFetch();

    await snapshotScreen(SCREEN);

    expect(requested).toEqual([]);
  });

  it("快照：拆 UI 作业原文随文档存下，作业引用的资产一并缓存", async () => {
    api.fetchUiSplitJobExport.mockResolvedValue({ jobs: [JOB], assetRefs: [JOB_ASSET] });
    stubFetch();

    await snapshotScreen(SCREEN);

    expect(api.fetchUiSplitJobExport).toHaveBeenCalledWith(SCREEN, "v1");
    expect(mem.docs.get(`${SCREEN}|v1`)).toMatchObject({ jobs: [JOB] });
    expect(mem.assets.has(JOB_ASSET)).toBe(true);
  });

  it("快照：作业源（代表图 versioncomp 变体）同时被图层直链与作业引用时，只取一次、只存一份", async () => {
    const COMP = "scr_A/versioncomp-scr_A/ref_0370aa/v0.png";
    const docWithCompLayer = { canvas: { w: 4, h: 4 }, layers: [{ id: "L1", url: `/api/gen?id=${encodeURIComponent(COMP)}` }] };
    api.fetchLayerDraft.mockResolvedValue({ draft: { doc: docWithCompLayer, hasChanges: false }, session: null });
    api.fetchUiSplitJobExport.mockResolvedValue({ jobs: [JOB], assetRefs: [COMP] });
    const requested = stubFetch();

    await snapshotScreen(SCREEN);

    expect(requested.filter((u) => u.includes(encodeURIComponent(COMP)))).toHaveLength(1);
    expect(mem.assets.has(COMP)).toBe(true);
    expect([...mem.assets.keys()].filter((k) => k.includes("versioncomp"))).toEqual([COMP]);
  });
});

describe("refillScreenFromLocal 打开界面时的增量检查", () => {
  beforeEach(() => {
    resetMem();
    api.fetchScreens.mockResolvedValue([]);
    api.restoreUploadComposite.mockResolvedValue("vid_restored");
  });

  it("后端已齐全：只发一次 check，不上传、不 commit、不读资产字节", async () => {
    seedVersionedLocal();
    api.restoreCheck.mockResolvedValue(NOTHING_MISSING);
    const requested = stubFetch();

    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("none");

    expect(api.restoreCheck).toHaveBeenCalledTimes(1);
    expect(api.restoreUploadAsset).not.toHaveBeenCalled();
    expect(api.restoreUploadComposite).not.toHaveBeenCalled();
    expect(api.restoreCommit).not.toHaveBeenCalled();
    expect(requested).toEqual([]);
  });

  it("check 的清单只带元数据与资产引用（不带字节、不带会话原文）", async () => {
    seedVersionedLocal();
    seedSessions();
    api.restoreCheck.mockResolvedValue(NOTHING_MISSING);

    await refillScreenFromLocal(SCREEN);

    const body = api.restoreCheck.mock.calls[0][0] as {
      manifest: { screenId: string; versionKey: string; assets: Array<{ ref: string; kind: string }> };
      layerdoc: unknown;
      sessionIds: string[];
    };
    expect(body.manifest).toMatchObject({ screenId: SCREEN, name: "A", versionKey: "v1", width: 4, height: 4 });
    expect(body.manifest.assets).toEqual([{ ref: LAYER_ID, kind: "output" }]);
    expect(body.layerdoc).toEqual(docWithLayer);
    expect(body.sessionIds).toEqual([SESSION_ID]);
  });

  it("只缺一块资产：只上传那一块，不补代表图、不 commit", async () => {
    seedVersionedLocal();
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, missingAssets: [LAYER_ID] });
    stubFetch();

    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("restored");

    expect(api.restoreUploadAsset).toHaveBeenCalledTimes(1);
    const [screenId, ref, sha256, kind, blob] = api.restoreUploadAsset.mock.calls[0] as unknown as [string, string, string, string, Blob];
    expect([screenId, ref, kind]).toEqual([SCREEN, LAYER_ID, "output"]);
    expect(sha256).toBe("d095d4da6be49306ecd12e5ae7c7cfca81afc4578212d6a255860a549f6f7933"); // sha256("PNGX")
    expect(await blob.text()).toBe("PNGX");
    expect(api.restoreUploadComposite).not.toHaveBeenCalled();
    expect(api.restoreCommit).not.toHaveBeenCalled();
  });

  it("界面与版本都缺：补传代表图，commit 只带文档与代表图的新 variantId", async () => {
    seedVersionedLocal();
    api.restoreCheck.mockResolvedValue({
      screenMissing: true,
      versionMissing: true,
      draftMissing: true,
      missingAssets: [LAYER_ID],
      missingSessionIds: [],
    });
    stubFetch();

    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("restored");

    expect(api.restoreUploadAsset).toHaveBeenCalledTimes(1);
    expect(api.restoreUploadComposite).toHaveBeenCalledTimes(1);
    expect(api.restoreUploadComposite.mock.calls[0][0]).toBe(SCREEN);
    expect(api.restoreCommit).toHaveBeenCalledTimes(1);
    expect(api.restoreCommit.mock.calls[0][0]).toMatchObject({
      manifest: { screenId: SCREEN, versionKey: "v1" },
      layerdoc: docWithLayer,
      session: null,
      compositeVariantId: "vid_restored",
    });
  });

  it("只缺会话：整份会话 Blob 原样上传（不解析、不走 commit），不带文档、不补资产", async () => {
    seedVersionedLocal();
    const blob = seedSessions();
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, missingSessionIds: [SESSION_ID] });
    const requested = stubFetch();

    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("restored");

    expect(api.restoreUploadAsset).not.toHaveBeenCalled();
    expect(api.restoreUploadComposite).not.toHaveBeenCalled();
    expect(requested).toEqual([]);
    expect(api.restoreCommit).not.toHaveBeenCalled();
    expect(api.restoreUploadSessions).toHaveBeenCalledTimes(1);
    const [screenId, uploaded] = api.restoreUploadSessions.mock.calls[0] as unknown as [string, Blob];
    expect(screenId).toBe(SCREEN);
    expect(uploaded).toBe(blob); // 存的那份 Blob 原样上传
  });

  it("版面往返：后端版面文本快照成对象，恢复时以 manifest.layout 对象带回（只补空缺）", async () => {
    primeBackend();
    api.fetchScreen.mockResolvedValue({
      screen: { screenId: SCREEN, name: "A", currentVersionId: null, layoutJson: '{"items":[{"id":"a"}]}' },
      versions: [],
    });
    await snapshotScreen(SCREEN);
    expect(mem.screens.get(SCREEN)).toMatchObject({ layoutJson: { items: [{ id: "a" }] } });

    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, screenMissing: true, layoutMissing: true });
    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("restored");

    expect(api.restoreCommit.mock.calls[0][0]).toMatchObject({
      manifest: { screenId: SCREEN, layout: { items: [{ id: "a" }] } },
    });
  });

  it("只缺版面（界面在、版面空）：commit 只带版面所在的清单，不带文档", async () => {
    seedVersionedLocal();
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, layoutMissing: true });

    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("restored");

    expect(api.restoreCommit.mock.calls[0][0]).toMatchObject({
      manifest: { layout: { n: 1 } },
      layerdoc: null,
    });
  });

  it("会话上传失败：refill 抛出，该界面不再快照，直到恢复成功", async () => {
    seedVersionedLocal();
    seedSessions();
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, missingSessionIds: [SESSION_ID] });
    api.restoreUploadSessions.mockRejectedValueOnce(new Error("会话上传被拒"));

    await expect(refillScreenFromLocal(SCREEN)).rejects.toThrow("会话上传被拒");
    vi.clearAllMocks();
    await expect(snapshotScreen(SCREEN)).rejects.toThrow("restore incomplete");
    expect(api.fetchScreen).not.toHaveBeenCalled();
    expect(mem.screens.get(SCREEN)).toMatchObject({ versionKey: "v1" }); // 本地真身未被覆盖

    // 之后恢复成功（后端已齐全）：快照恢复放行
    api.restoreCheck.mockResolvedValue(NOTHING_MISSING);
    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("none");
    primeBackend();
    await expect(snapshotScreen(SCREEN)).resolves.toBeUndefined();
    expect(api.fetchScreen).toHaveBeenCalledTimes(1);
  });

  it("恢复：只缺作业时，check 带本地作业原文，commit 原样带回缺的作业", async () => {
    seedVersionedLocal();
    mem.docs.set(`${SCREEN}|v1`, { doc: docWithLayer, hasChanges: false, session: null, jobs: [JOB], width: 4, height: 4 });
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, missingJobIds: [JOB.jobId] });

    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("restored");

    expect(api.restoreCheck.mock.calls[0][0]).toMatchObject({ jobs: [JOB] });
    expect(api.restoreCommit.mock.calls[0][0]).toMatchObject({ jobs: [JOB], layerdoc: null });
  });

  it("本地没有这个界面的快照：不发任何请求", async () => {
    await expect(refillScreenFromLocal(SCREEN)).resolves.toBe("none");
    expect(api.restoreCheck).not.toHaveBeenCalled();
  });
});

describe("后台恢复（启动不阻塞、单飞）", () => {
  beforeEach(() => {
    resetMem();
    api.fetchScreens.mockResolvedValue([]);
    api.restoreUploadComposite.mockResolvedValue("vid_restored");
  });

  it("并发触发两次：每个界面只 check 一次、只 commit 一次、只上传一次会话，结果相同", async () => {
    seedVersionedLocal();
    seedSessions();
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, screenMissing: true, missingSessionIds: [SESSION_ID] });
    api.restoreCommit.mockResolvedValue(undefined);
    api.restoreUploadSessions.mockResolvedValue({});

    const [a, b] = await Promise.all([restoreScreenInBackground(SCREEN), restoreScreenInBackground(SCREEN)]);

    expect(api.restoreCheck).toHaveBeenCalledTimes(1);
    expect(api.restoreCommit).toHaveBeenCalledTimes(1);
    expect(api.restoreUploadSessions).toHaveBeenCalledTimes(1);
    expect(a).toEqual({ ok: true });
    expect(b).toEqual({ ok: true });
  });

  it("后端缺整个界面：check → 逐块上传 → commit 一次，返回 ok", async () => {
    seedVersionedLocal();
    api.restoreCheck.mockResolvedValue({
      screenMissing: true,
      versionMissing: true,
      draftMissing: true,
      missingAssets: [LAYER_ID],
      missingSessionIds: [],
      missingJobIds: [],
    });
    stubFetch();

    await expect(restoreScreenInBackground(SCREEN)).resolves.toEqual({ ok: true });

    expect(api.restoreUploadAsset).toHaveBeenCalledTimes(1);
    expect(api.restoreCommit).toHaveBeenCalledTimes(1);
  });

  it("本地独有的无版本界面：先 commit 建界面，再整份上传会话，不写文档", async () => {
    mem.screens.set(SCREEN, {
      screenId: SCREEN,
      name: "A",
      layoutJson: { n: 1 },
      versionKey: null,
      variantId: null,
      versionCreatedAt: null,
      width: 4,
      height: 4,
      updatedAt: 1,
    });
    seedSessions();
    api.restoreCheck.mockResolvedValue({
      screenMissing: true,
      versionMissing: false,
      draftMissing: false,
      missingAssets: [],
      missingSessionIds: [SESSION_ID],
      missingJobIds: [],
    });

    await expect(restoreScreenInBackground(SCREEN)).resolves.toEqual({ ok: true });

    expect(api.restoreCommit.mock.calls[0][0]).toMatchObject({
      manifest: { screenId: SCREEN, versionKey: "", sessionCount: 1 },
      layerdoc: null,
    });
    expect(api.restoreUploadSessions).toHaveBeenCalledTimes(1);
    expect(api.restoreCommit.mock.invocationCallOrder[0]).toBeLessThan(api.restoreUploadSessions.mock.invocationCallOrder[0]);
  });

  it("单个界面恢复失败以 outcome 返回（不抛出），不触发 commit", async () => {
    seedVersionedLocal();
    api.restoreCheck.mockRejectedValue(new Error("后端拒收"));

    await expect(restoreScreenInBackground(SCREEN)).resolves.toEqual({ ok: false, reason: "后端拒收" });

    expect(api.restoreCommit).not.toHaveBeenCalled();
  });

  it("恢复失败上锁后，后端报齐的一次 check 即放行快照（门按后端态，不按尝试结果）", async () => {
    seedVersionedLocal();
    seedSessions();
    api.restoreCheck.mockResolvedValue({ ...NOTHING_MISSING, missingSessionIds: [SESSION_ID] });
    api.restoreUploadSessions.mockRejectedValueOnce(new Error("会话上传被拒"));
    await expect(restoreScreenInBackground(SCREEN)).resolves.toMatchObject({ ok: false }); // 失败 → 上锁

    // 后端现在已齐全（另一路恢复已把会话补上）：快照前的只读 check 报齐 → 放行
    api.restoreCheck.mockResolvedValue(NOTHING_MISSING);
    primeBackend();
    stubFetch();
    await expect(snapshotScreen(SCREEN)).resolves.toBeUndefined();
    expect(api.fetchScreen).toHaveBeenCalledTimes(1);
  });
});

describe("旧会话行一次性迁移（v6）", () => {
  beforeEach(() => {
    resetMem();
    primeBackend();
  });

  it("旧每会话一条的行：按界面合成会话 Blob，看图附图换成占位文本，旧行清空", async () => {
    mem.legacy.push(
      {
        screenId: SCREEN,
        sessionId: "sess_img",
        title: "看图",
        status: "closed",
        createdAt: 1,
        updatedAt: 2,
        messages: [],
        llm: [
          { role: "user", content: [{ type: "text", text: "看图" }, { type: "image_url", image_url: { url: "data:image/png;base64,AAAA" } }] },
          { role: "assistant", content: "好" },
        ],
      }
    );

    await localScreenMetas();

    const stored = mem.sessions.get(SCREEN);
    expect(stored?.ids).toEqual(["sess_img"]);
    const text = await stored!.blob.text();
    expect(text).toContain(IMAGE_OMITTED_TEXT);
    expect(text).not.toContain("base64");
    expect(JSON.parse(text).sessions[0]).not.toHaveProperty("screenId");
    expect(mem.legacy).toEqual([]);
  });
});
