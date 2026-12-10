/**
 * 界面的本地增量快照与恢复（ui-split 前端）。
 *
 * 决策口径：IndexedDB 是用户数据的真身（兜底），后端是工作缓存（部署清空、离线 10 分钟回收）。
 *
 * - 快照（写侧，`snapshotScreen`）：只拉小而变的部分——界面元数据/版面、有版本时再加图层文档 + 草稿会话态、
 *   拆 UI 作业与新资产（按引用存一次）。agent 会话（sessions.json 原文）只在会话事件到达时重存（或界面从未存过时存一次）。
 * - 会话原文是**不透明 Blob**：快照时 `fetch` 拿 Blob 原样存进 `screenSessions`；恢复时 Blob 原样作上传 body。
 *   前端从不 JSON.parse 它（大会话 JSON 会冻住页面）。会话号索引来自快照响应头 X-Session-Ids。
 * - 恢复（读侧，`syncScreenFromLocal`）：增量：
 *   1) `POST /api/restore/check` 只读报缺件；全部不缺 = 什么也不发；
 *   2) 只上传缺的资产字节（逐块，后端按 sha256 校验）；
 *   3) 界面/版本/草稿缺才 `POST /api/restore/commit`；
 *   4) 会话缺才 `POST /api/restore/sessions` 整份上传（后端按会话号幂等，已在的跳过）。
 *   落库仍由后端 `ProjectFileService` 一处实现（§18）；这里只决定「缺什么、补什么」。
 * - 恢复按需在后台跑（启动不自动全量同步、不阻塞渲染）：同一界面单飞，仅用户选中的本地界面才调用 `restoreScreenInBackground` 恢复。
 * - 一次性迁移（v6）：旧的每会话一条行（agentSessions）在后台转成每界面一份 Blob，并在 Worker 里剥离看图附图。
 *
 * 失败不静默：恢复失败以 outcome 返回，由页面给出可见提示；快照失败由调用方记日志。
 */

import {
  clientLog,
  deleteScreen as deleteScreenRemote,
  fetchAgentSessionsExport,
  fetchLayerDraft,
  fetchScreen,
  fetchUiSplitJobExport,
  openLayerDraft,
  restoreCheck,
  restoreCommit,
  restoreUploadAsset,
  restoreUploadComposite,
  restoreUploadSessions,
  type RestoreCheckResult,
} from "../api";
import {
  clearLegacyAgentSessions,
  deleteScreen as deleteLocalScreen,
  getAsset,
  getDoc,
  getScreenSessions,
  listScreens,
  putAsset,
  putDoc,
  putScreenMeta,
  putScreenSessions,
  readLegacyAgentSessions,
  type LocalAgentSession,
  type LocalScreenMeta,
} from "./idb";
import { buildSessionsBlobInWorker } from "./sessionsWorker";

const DRAFT_BLOB_PREFIX = "draft-blob:";
/** 图层文档里承载像素引用的字段（与 ProjectFileService.PixelFields 同口径）。 */
const PIXEL_FIELDS = ["url", "sourceUrl", "maskUrl"] as const;

/** 删界面：后端删 + 本地快照/文档/资产/会话一并删（删了的界面不能被启动恢复再拉回来）。 */
export async function deleteScreenEverywhere(screenId: string): Promise<void> {
  await deleteScreenRemote(screenId);
  await deleteLocalScreen(screenId);
}

/** 可持久化的引用（draft-blob 像素块 / 资源直链）；blob:、data: 等会话内临时图没有可搬的字节。 */
function isPersistedRef(ref: string): boolean {
  return ref.startsWith(DRAFT_BLOB_PREFIX) || ref.startsWith("/api/gen?");
}

/**
 * 资产引用的规范形（与后端 `ProjectFileService.CanonicalRef` 同口径）：`/api/gen?id=…` 直链解码一次得到的 id 即规范 id，
 * 变体 = 裸 variantId（scr_…/…/…/v0.png）；草稿像素块 draft-blob:<hash> 原样。快照键、check 报缺、工程资产索引只用这一种形态。
 */
function canonicalRefOf(ref: string): string {
  if (ref.startsWith("/api/gen?")) return new URLSearchParams(ref.slice("/api/gen?".length)).get("id") ?? ref;
  return ref;
}

/** 图层文档 + 会话里的资产引用（规范化后去重、保持出现顺序）。 */
function persistedRefsOf(doc: unknown, session: unknown): string[] {
  const refs = new Set<string>();
  const add = (v: unknown) => {
    if (typeof v === "string" && isPersistedRef(v)) refs.add(canonicalRefOf(v));
  };
  const layers = (doc as { layers?: unknown } | null)?.layers;
  if (Array.isArray(layers)) {
    for (const layer of layers) {
      for (const field of PIXEL_FIELDS) add((layer as Record<string, unknown> | null)?.[field]);
    }
  }
  add((session as { reference?: { url?: unknown } } | null)?.reference?.url);
  return [...refs];
}

function fetchUrlOf(screenId: string, ref: string): string {
  if (ref.startsWith(DRAFT_BLOB_PREFIX)) {
    const q = new URLSearchParams({ screenId, hash: ref.slice(DRAFT_BLOB_PREFIX.length) });
    return `/api/layer-draft/blob?${q.toString()}`;
  }
  return `/api/gen?id=${encodeURIComponent(ref)}`;
}

async function getBlob(url: string): Promise<Blob> {
  const res = await fetch(url);
  if (!res.ok) throw new Error(`GET ${url} failed: ${res.status}`);
  return res.blob();
}

/** 资产只在本地没有时才取（按引用存一次）。 */
async function cacheAsset(screenId: string, key: string, url: string): Promise<void> {
  if (await getAsset(key)) return;
  await putAsset(key, await getBlob(url), screenId);
}

/* ===== 一次性迁移：旧每会话一条行 → 每界面一份会话 Blob（剥离看图附图，Worker 里拼） ===== */

/**
 * 旧行为空即无事（每次入口读一次旧 store，空表开销可忽略，不留模块级状态）。
 * 所有读写入口先等它，避免新快照与旧行迁移互相覆盖；失败则抛出，调用方给出可见提示。
 */
async function migrateLegacySessions(): Promise<void> {
  const rows = await readLegacyAgentSessions();
  if (rows.length === 0) return;
  const byScreen = new Map<string, LocalAgentSession[]>();
  for (const row of rows) {
    const list = byScreen.get(row.screenId);
    if (list) list.push(row);
    else byScreen.set(row.screenId, [row]);
  }
  for (const [screenId, list] of byScreen) {
    await putScreenSessions(screenId, list.map((s) => s.sessionId), await buildSessionsBlobInWorker(list));
  }
  await clearLegacyAgentSessions();
  clientLog("app.localBackup", "legacy sessions migrated", { screens: byScreen.size, sessions: rows.length }); // i18n-exempt
}

/* ===== 快照（写侧） ===== */

/**
 * 恢复未完成的界面（失败或还没恢复成功）。这些界面的后端状态是残缺的，快照会把残缺态覆盖掉本地真身，
 * 所以在它们恢复成功（或后端本就齐全）之前一律不快照。失败本身已由调用方给出可见提示。
 */
const restoreIncomplete = new Set<string>();

function markRestore(screenId: string, ok: boolean): void {
  if (ok) restoreIncomplete.delete(screenId);
  else restoreIncomplete.add(screenId);
}

/**
 * 把界面快照进 IndexedDB：元数据/版面 → （会话变动或从未存过时）会话 Blob → 有版本时再存文档+会话态 → 新资产。
 * 恢复未完成的界面直接拒绝快照（抛出，调用方记日志），保留本地真身。
 */
export async function snapshotScreen(screenId: string, opts: { sessionsChanged?: boolean } = {}): Promise<void> {
  await migrateLegacySessions();
  if (restoreIncomplete.has(screenId)) {
    // 门按后端态放行：只读 check，后端已报齐才清门；仍缺件则拒绝（快照不替恢复补传）
    const meta = (await listScreens()).find((s) => s.screenId === screenId);
    if (!meta || !nothingMissing((await checkLocal(meta)).check)) throw new Error(`restore incomplete, snapshot skipped: ${screenId}`);
    markRestore(screenId, true);
  }
  const { screen, versions } = await fetchScreen(screenId);
  const versionKey = screen.currentVersionId;
  const version = versionKey ? (versions.find((v) => v.versionKey === versionKey) ?? null) : null;
  await putScreenMeta({
    screenId,
    name: screen.name,
    // 后端 layoutJson 是原样的 JSON 文本；本地存对象（manifest.layout 的形状），解析失败直接抛出，不存残缺版面
    layoutJson: screen.layoutJson == null ? null : JSON.parse(screen.layoutJson as string),
    versionKey: version ? versionKey : null,
    variantId: version?.variantId ?? null,
    versionCreatedAt: version?.createdAt ?? null,
  });

  // agent 会话不依赖版本：无版本界面也必须存，否则重部署后会话丢。只在会话事件到达时重存（或从未存过）。
  if (opts.sessionsChanged || !(await getScreenSessions(screenId))) {
    const { blob, ids } = await fetchAgentSessionsExport(screenId);
    await putScreenSessions(screenId, ids, blob);
  }
  if (!version || !versionKey) {
    clientLog("app.localBackup", "screen snapshotted (no version)", { screenId }); // i18n-exempt
    return;
  }

  // 编辑态：备份只读草稿（有就读）；没有草稿才按版本种子打开。open 会播 drafts 事件，
  // 若每次快照都 open，会与 useLocalBackup 的 drafts 监听形成「快照→open→事件→快照」死循环。
  const scope = { screenId, versionKey };
  const got = await fetchLayerDraft(scope);
  const draft = got.draft ?? (await openLayerDraft(scope));
  // 拆 UI 作业（当前版本）：原文随文档快照；作业引用的资产（extracted 结果等）与图层资产一并缓存
  const jobs = await fetchUiSplitJobExport(screenId, versionKey);
  await putDoc(screenId, versionKey, draft.doc, {
    session: got.session ?? null,
    hasChanges: draft.hasChanges,
    jobs: jobs.jobs,
    tasks: jobs.tasks,
  });

  // 同一资产只缓存一次：文档/会话与作业引用经规范形汇合（后端 assetRefs 也已是规范形）
  for (const ref of new Set([...persistedRefsOf(draft.doc, got.session), ...jobs.assetRefs])) {
    await cacheAsset(screenId, ref, fetchUrlOf(screenId, ref));
  }
  // 代表图（恢复时新建版本需要）：按 variantId 存一次
  await cacheAsset(screenId, version.variantId, `/api/gen?id=${encodeURIComponent(version.variantId)}`);
  clientLog("app.localBackup", "screen snapshotted", { screenId, versionKey }); // i18n-exempt
}

/* ===== 恢复（读侧） ===== */

function reasonOf(err: unknown): string {
  return String((err as { message?: unknown })?.message ?? err);
}

async function sha256Hex(bytes: Uint8Array<ArrayBuffer>): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

async function sha256Of(blob: Blob): Promise<string> {
  return sha256Hex(new Uint8Array(await blob.arrayBuffer()));
}

/** 资产大类（后端恢复时放回同一子目录）：草稿像素块 = layer，其余 = output。 */
function kindOfRef(ref: string): string {
  return ref.startsWith(DRAFT_BLOB_PREFIX) ? "layer" : "output";
}

/**
 * 本地快照拼成 check / commit 的请求件（工程清单同形状，只含元数据，不读资产字节）。
 * 有版本的界面缺图层文档 = 快照残缺，直接报错（快照一定写全这些件，不静默补）。
 */
async function localPieces(p: LocalScreenMeta) {
  const sessions = await getScreenSessions(p.screenId);
  const doc = p.versionKey ? await getDoc(p.screenId, p.versionKey) : null;
  if (p.versionKey && !doc) throw new Error(`local snapshot has no layer doc: ${p.screenId}`);
  const assets = doc ? persistedRefsOf(doc.doc, doc.session).map((ref) => ({ ref, kind: kindOfRef(ref) })) : [];
  const jobs = doc?.jobs ?? [];
  const tasks = doc?.tasks ?? [];
  return {
    manifest: {
      format: "ui-split-project",
      schemaVersion: 1,
      screenId: p.screenId,
      name: p.name,
      layout: p.layoutJson,
      versionKey: p.versionKey ?? "",
      width: doc?.width ?? 0,
      height: doc?.height ?? 0,
      createdAt: p.versionCreatedAt,
      sessionCount: sessions?.ids.length ?? 0,
      assets,
    },
    layerdoc: doc?.doc ?? null,
    session: doc?.session ?? null,
    sessionsBlob: sessions?.blob ?? null,
    sessionIds: sessions?.ids ?? [],
    jobs,
    tasks,
  };
}

/** 本地快照对照后端的缺件清单（只读 check，不发任何写请求）。 */
async function checkLocal(p: LocalScreenMeta) {
  const pieces = await localPieces(p);
  const check: RestoreCheckResult = await restoreCheck({
    manifest: pieces.manifest,
    layerdoc: pieces.layerdoc,
    session: pieces.session,
    sessionIds: pieces.sessionIds,
    jobs: pieces.jobs,
    tasks: pieces.tasks,
  });
  return { ...pieces, check };
}

/** 后端一件不缺（界面/版面/版本/草稿/会话/作业/资产全齐）。 */
function nothingMissing(check: RestoreCheckResult): boolean {
  return (
    !check.screenMissing &&
    !check.layoutMissing &&
    !check.versionMissing &&
    !check.draftMissing &&
    check.missingSessionIds.length === 0 &&
    check.missingJobIds.length === 0 &&
    check.missingAssets.length === 0
  );
}

/** 同一界面的恢复同一时刻只跑一份（后台恢复与「切到该界面」优先恢复共享同一个 in-flight promise）。 */
const syncing = new Map<string, Promise<boolean>>();

/**
 * 把一个本地界面增量恢复回后端。结果以**后端态**定门：check 报齐（含只读 check 即齐）= 清门放行快照；
 * 报缺且恢复失败 = 上锁。返回 false 表示后端本就齐全、什么也没发。
 */
function syncScreenFromLocal(p: LocalScreenMeta): Promise<boolean> {
  const running = syncing.get(p.screenId);
  if (running) return running;
  const run = syncOnce(p)
    .then((restored) => {
      markRestore(p.screenId, true);
      return restored;
    }, (err: unknown) => {
      markRestore(p.screenId, false);
      throw err;
    })
    .finally(() => syncing.delete(p.screenId));
  syncing.set(p.screenId, run);
  return run;
}

async function syncOnce(p: LocalScreenMeta): Promise<boolean> {
  const { manifest, layerdoc, session, jobs, tasks, check, sessionsBlob } = await checkLocal(p);
  const docMissing = check.versionMissing || check.draftMissing;
  const metaMissing = check.screenMissing || check.layoutMissing || docMissing || check.missingJobIds.length > 0;
  const sessionsMissing = check.missingSessionIds.length > 0;
  if (!metaMissing && !sessionsMissing && check.missingAssets.length === 0) return false;

  for (const ref of check.missingAssets) {
    const blob = await getAsset(ref);
    if (!blob) throw new Error(`local asset bytes missing: ${ref}`);
    await restoreUploadAsset(p.screenId, ref, await sha256Of(blob), kindOfRef(ref), blob);
  }

  // 界面/版本/草稿/作业先于会话：会话要挂在界面名下，界面得先建好
  if (metaMissing) {
    let compositeVariantId: string | null = null;
    if (check.versionMissing) {
      const composite = p.variantId ? await getAsset(p.variantId) : null;
      if (!composite) throw new Error(`local composite missing: ${p.screenId}`);
      compositeVariantId = await restoreUploadComposite(p.screenId, await sha256Of(composite), composite);
    }
    const missingJobIds = new Set(check.missingJobIds);
    const missingJobs = jobs.filter((j) => missingJobIds.has(String((j as { jobId?: unknown }).jobId)));
    await restoreCommit({
      manifest,
      layerdoc: docMissing ? layerdoc : null,
      session: docMissing ? session : null,
      jobs: missingJobs,
      tasks, // 任务记录整份带上：后端按任务号幂等（已在的跳过），与作业一起恢复尝试的提示词
      compositeVariantId,
    });
  }

  // 会话原文整份上传（Blob 原样，不解析）；后端按会话号幂等，已在的跳过
  if (sessionsMissing) {
    if (!sessionsBlob) throw new Error(`local sessions missing: ${p.screenId}`);
    await restoreUploadSessions(p.screenId, sessionsBlob);
  }
  return true;
}

/* ===== 后台恢复入口 ===== */

/** 本地有快照的界面（供页面列出本地独有界面）。 */
export async function localScreenMetas(): Promise<LocalScreenMeta[]> {
  await migrateLegacySessions();
  return listScreens();
}

export type RestoreOutcome = { ok: true } | { ok: false; reason: string };

/**
 * 后台恢复一个界面（单飞）：失败不抛出，以 outcome 返回，由页面给出可见提示。
 * 本地没有这个界面的快照 = 无可恢复，视为成功。
 */
export async function restoreScreenInBackground(screenId: string): Promise<RestoreOutcome> {
  await migrateLegacySessions();
  const meta = (await listScreens()).find((s) => s.screenId === screenId);
  if (!meta) return { ok: true };
  try {
    await syncScreenFromLocal(meta);
    clientLog("app.localBackup", "screen restored from local", { screenId, hasVersion: meta.versionKey !== null }); // i18n-exempt
    return { ok: true };
  } catch (err) {
    const reason = reasonOf(err);
    clientLog("app.localBackup", "screen restore failed", { screenId, error: reason }); // i18n-exempt
    return { ok: false, reason };
  }
}

/**
 * 打开界面时的回灌检查（每个页面会话一次，由调用方保证）：与后端对照，缺什么补什么；齐全则什么也不发。
 * 返回 "restored" 表示补过东西；"none" 表示后端已齐全或本地没有这个界面的快照。
 * 失败抛出，调用方据此给出可见提示。
 */
export async function refillScreenFromLocal(screenId: string): Promise<"none" | "restored"> {
  await migrateLegacySessions();
  const meta = (await listScreens()).find((s) => s.screenId === screenId);
  if (!meta) return "none";
  if (!(await syncScreenFromLocal(meta))) return "none";
  clientLog("app.localBackup", "screen refilled from local", { screenId }); // i18n-exempt
  return "restored";
}
